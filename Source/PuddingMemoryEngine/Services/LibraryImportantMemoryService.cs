using System.Text;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;

namespace PuddingMemoryEngine.Services;

/// <summary>One editable summary plus the user's other starred pages. Never overwrite the other stars.</summary>
public sealed class LibraryImportantMemoryService(IDbContextFactory<MemoryLibraryDbContext> factory) : IImportantMemoryService
{
    private const string SummaryKey = "pinned:summary";

    public async Task<string?> ReadAsync(string workspaceId, string agentInstanceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(agentInstanceId)) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        var pages = await (from c in MemoryLibrary.Knowledge(db.Chapters.AsNoTracking())
            join b in db.Books on c.BookId equals b.BookId
            join l in db.Libraries on b.LibraryId equals l.LibraryId
            where l.WorkspaceId == workspaceId && l.AgentId == agentInstanceId && b.Status == "active" &&
                c.Status == "active" && c.Importance >= .7 && (c.AgentInstanceId == null || c.AgentInstanceId == agentInstanceId)
            orderby c.Tags == SummaryKey descending, c.Importance descending, c.UpdatedAt descending, c.ChapterId
            select new { c.Title, Text = c.Content.Substring(0, 1001), c.Tags }).Take(21).ToListAsync(ct);
        if (pages.Count == 0) return null;
        var result = new StringBuilder();
        foreach (var page in pages)
        {
            var line = page.Tags == SummaryKey ? page.Text : $"- {page.Title} · {page.Text}";
            var remaining = IImportantMemoryService.MaxChars - result.Length;
            if (remaining <= 1) break;
            result.AppendLine(line.Length <= remaining ? line : line[..(remaining - 1)] + "…");
        }
        return result.ToString().Trim();
    }

    public async Task<ImportantMemoryWriteResult> WriteAsync(string workspaceId, string agentInstanceId,
        string content, CancellationToken ct = default)
    {
        var text = content.Trim();
        var lines = text.Count(ch => ch == '\n') + 1;
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(agentInstanceId) ||
            text.Length is 0 or > IImportantMemoryService.MaxChars || lines > IImportantMemoryService.MaxLines ||
            CatalogEntry.IsLog(text))
            return new() { Error = "请只保留长期约定，去掉命令、流水和敏感信息，最多 100 行、1000 字。" };

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var library = await MemoryCatalog.OwnerAsync(db, workspaceId, agentInstanceId, ct);
        var note = await (from c in db.Chapters join b in db.Books on c.BookId equals b.BookId
            where b.LibraryId == library.LibraryId && b.Status == "active" && c.Status == "active" &&
                c.AgentInstanceId == agentInstanceId && c.Tags == SummaryKey select c).FirstOrDefaultAsync(ct);
        if (note == null)
        {
            note = new ChapterEntity { Title = "重要记忆摘要", Content = text, AgentInstanceId = agentInstanceId };
            await MemoryCatalog.PlaceAsync(db, library, note, "09 通用知识", "02 长期约定", ct);
            note.Tags = SummaryKey;
            db.Chapters.Add(note);
        }
        else
        {
            var book = await db.Books.SingleAsync(b => b.BookId == note.BookId, ct);
            book.Version++;
            book.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        note.Content = text;
        note.ContentTokens = MemoryLibrary.SegmentForIndex(text);
        note.WordCount = text.Length;
        note.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        note.Importance = .95;
        note.Embedding = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new() { Success = true, ChapterId = note.ChapterId, LineCount = lines, CharCount = text.Length,
            ByteCount = Encoding.UTF8.GetByteCount(text) };
    }
}
