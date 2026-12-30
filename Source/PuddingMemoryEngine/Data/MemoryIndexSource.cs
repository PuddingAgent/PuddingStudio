using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;

namespace PuddingMemoryEngine.Data;

public sealed class MemoryIndexSource(IDbContextFactory<MemoryLibraryDbContext> factory) : IMemoryIndexSource
{
    public async Task<string> GetDatasetIdentityAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return db.Database.GetDbConnection().DataSource ?? string.Empty;
    }

    public async Task<List<string>> IndexedMessageIdsAsync(List<string> ids, CancellationToken ct)
    {
        await using var memoryDb = await factory.CreateDbContextAsync(ct);
        return await memoryDb.SessionChunkVectors
            .AsNoTracking()
            .Where(v => ids.Contains(v.MessageId))
            .Select(v => v.MessageId)
            .ToListAsync(ct);
    }

    public async Task<List<PendingChapter>> PendingChaptersAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Chapters
            .AsNoTracking()
            .Where(c => c.Embedding == null
                && c.Content != null
                && c.Content != ""
                && c.BookId != null)
            .OrderBy(c => c.CreatedAt)
            .Take(5)
            .Select(c => new PendingChapter(c.ChapterId, c.Content))
            .ToListAsync(ct);
    }
}
