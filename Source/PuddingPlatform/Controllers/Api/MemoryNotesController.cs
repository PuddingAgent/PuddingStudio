using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Read notes across an agent's libraries, never across agent or workspace boundaries.</summary>
[ApiController]
[Authorize(Roles = "admin")]
[Route("api/admin/memory-notes/{workspaceId}")]
public sealed class MemoryNotesController(IDbContextFactory<MemoryLibraryDbContext> factory) : ControllerBase
{
    private static IQueryable<ChapterEntity> Notes(MemoryLibraryDbContext db, string workspaceId, string agentId) =>
        from c in MemoryLibrary.Knowledge(db.Chapters)
        join b in db.Books on c.BookId equals b.BookId
        join l in db.Libraries on b.LibraryId equals l.LibraryId
        where l.WorkspaceId == workspaceId && l.AgentId == agentId && b.Status == "active" && c.Status == "active"
            && (c.AgentInstanceId == null || c.AgentInstanceId == agentId)
        select c;

    public sealed record NotebookPage(string Id, string Kind, string? ParentId, string Title,
        long UpdatedAt, double? Importance = null, string? Content = null);
    public sealed record NotebookEdit(string Title, string Content, long? UpdatedAt = null);

    public sealed record NoteSearch(string Query, int Limit = 30);
    public sealed record NoteHit(string ChapterId, string Title, string Snippet, long UpdatedAt, bool Important);

    [HttpPost("{agentId}/search")]
    [WorkspaceEvidenceAccess(readOnly: true)]
    public async Task<ActionResult<IReadOnlyList<NoteHit>>> Search(
        string workspaceId, string agentId, [FromBody] NoteSearch request, CancellationToken ct)
    {
        var term = request.Query?.Trim();
        if (string.IsNullOrEmpty(term) || term.Length > 256 || request.Limit is < 1 or > 50)
            return BadRequest();

        await using var db = await factory.CreateDbContextAsync(ct);
        var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var notes = Notes(db, workspaceId, agentId).AsNoTracking()
            .Where(c => EF.Functions.Like(c.Title, pattern, "\\") || EF.Functions.Like(c.Content, pattern, "\\"));
        var hits = new List<NoteHit>();
        // Bound each group independently so recent ordinary notes cannot displace important ones.
        foreach (var important in new[] { true, false })
        {
            var page = await notes.Where(c => (c.Importance >= .7) == important)
                .OrderByDescending(c => EF.Functions.Like(c.Title, pattern, "\\"))
                .ThenByDescending(c => c.UpdatedAt).ThenBy(c => c.ChapterId)
                .Select(c => new { c.ChapterId, c.Title, c.Content, c.UpdatedAt })
                .Take(request.Limit).ToListAsync(ct);
            foreach (var chapter in page)
            {
                var start = Math.Max(0, chapter.Content.IndexOf(term, StringComparison.OrdinalIgnoreCase) - 55);
                var end = Math.Min(chapter.Content.Length, start + term.Length + 160);
                var snippet = (start > 0 ? "…" : "") + chapter.Content[start..end] + (end < chapter.Content.Length ? "…" : "");
                hits.Add(new(chapter.ChapterId, chapter.Title, snippet, chapter.UpdatedAt, important));
            }
        }
        return hits;
    }

    [HttpGet("{agentId}/outline")]
    public async Task<IActionResult> Outline(string workspaceId, string agentId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var libraries = db.Libraries.AsNoTracking().Where(l => l.WorkspaceId == workspaceId && l.AgentId == agentId);
        var roots = await libraries.OrderBy(l => l.CreatedAt)
            .Select(l => new NotebookPage(l.LibraryId, "library", null, l.Name, l.UpdatedAt, null, null)).ToListAsync(ct);
        var ids = libraries.Select(l => l.LibraryId);
        var nodes = db.MemoryTreeNodes.AsNoTracking().Where(n => n.Status == "active" &&
            n.WorkspaceId == workspaceId && ids.Contains(n.LibraryId));
        roots.AddRange(await nodes.OrderBy(n => n.SortOrder).ThenBy(n => n.Name)
            .Select(n => new NotebookPage(n.NodeId, "node", n.ParentNodeId ?? n.LibraryId, n.Name, n.UpdatedAt, null, null)).ToListAsync(ct));
        var books = db.Books.AsNoTracking().Where(b => b.Status == "active" && ids.Contains(b.LibraryId));
        // Pages directly under a library/directory share an indexed backing book. The
        // container remains searchable by the agent but never becomes an extra UI level.
        var containers = await (from marker in db.BookIndexes
            join book in books on marker.BookId equals book.BookId
            where marker.TagPath.StartsWith(PageContainer)
            select new { marker.BookId, marker.TagPath }).ToListAsync(ct);
        var parents = containers.GroupBy(x => x.BookId).ToDictionary(g => g.Key, g => g.First().TagPath[PageContainer.Length..]);
        var hidden = parents.Keys.ToArray();
        roots.AddRange(await books.Where(b => !hidden.Contains(b.BookId)).OrderBy(b => b.Title).Select(b => new NotebookPage(b.BookId, "book",
            db.BookTreeMounts.Where(m => m.BookId == b.BookId && nodes.Any(n => n.NodeId == m.NodeId && n.LibraryId == b.LibraryId))
                .OrderByDescending(m => m.Weight).ThenBy(m => m.Id).Select(m => m.NodeId).FirstOrDefault() ?? b.LibraryId,
            b.Title, b.UpdatedAt, null, null)).ToListAsync(ct));
        // The outline never reads bodies or embeddings. Load one Markdown document only on selection.
        var notes = Notes(db, workspaceId, agentId).AsNoTracking();
        roots.AddRange(await notes.OrderBy(c => c.ChapterOrder).ThenBy(c => c.CreatedAt)
            .Select(c => new NotebookPage(c.ChapterId, "note",
                db.ChapterRelations.Where(r => r.RelationType == "subpage" && r.TargetChapterId == c.ChapterId &&
                    notes.Any(n => n.ChapterId == r.SourceChapterId && n.BookId == c.BookId))
                    .Select(r => r.SourceChapterId).FirstOrDefault() ?? c.BookId,
                c.Title, c.UpdatedAt, c.Importance, null)).ToListAsync(ct));
        return Ok(roots.Select(page => page.ParentId != null && parents.TryGetValue(page.ParentId, out var parent)
            ? page with { ParentId = parent } : page).ToList());
    }

    private static async Task<object?> FindAsync(MemoryLibraryDbContext db, string ws, string agent,
        string kind, string id, CancellationToken ct)
    {
        var libs = db.Libraries.Where(l => l.WorkspaceId == ws && l.AgentId == agent);
        var ids = libs.Select(l => l.LibraryId);
        return kind switch
        {
            "library" => await libs.SingleOrDefaultAsync(l => l.LibraryId == id, ct),
            "node" => await db.MemoryTreeNodes.SingleOrDefaultAsync(n => n.NodeId == id && n.Status == "active" &&
                n.WorkspaceId == ws && ids.Contains(n.LibraryId), ct),
            "book" => await db.Books.SingleOrDefaultAsync(b => b.BookId == id && b.Status == "active" && ids.Contains(b.LibraryId), ct),
            "note" => await Notes(db, ws, agent).SingleOrDefaultAsync(c => c.ChapterId == id, ct),
            _ => null
        };
    }

    private static NotebookPage Document(object entity) => entity switch
    {
        LibraryEntity l => new(l.LibraryId, "library", null, l.Name, l.UpdatedAt, Content: l.Description),
        MemoryTreeNodeEntity n => new(n.NodeId, "node", n.ParentNodeId ?? n.LibraryId, n.Name, n.UpdatedAt, Content: n.Summary),
        BookEntity b => new(b.BookId, "book", b.LibraryId, b.Title, b.UpdatedAt, Content: b.Summary),
        ChapterEntity c => new(c.ChapterId, "note", c.BookId, c.Title, c.UpdatedAt, c.Importance, c.Content),
        _ => throw new ArgumentException("Unknown notebook page.")
    };

    [HttpGet("{agentId}/document/{kind}/{id}")]
    public async Task<IActionResult> ReadPage(string workspaceId, string agentId, string kind, string id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var entity = await FindAsync(db, workspaceId, agentId, kind, id, ct);
        return entity == null ? NotFound() : Ok(Document(entity));
    }

    [HttpPut("{agentId}/document/{kind}/{id}")]
    public async Task<IActionResult> SavePage(string workspaceId, string agentId, string kind, string id,
        [FromBody] NotebookEdit edit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(edit.Title) || edit.Title.Length > 200 || edit.UpdatedAt == null) return BadRequest();
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var entity = await FindAsync(db, workspaceId, agentId, kind, id, ct);
        if (entity == null) return NotFound();
        if (Document(entity).UpdatedAt != edit.UpdatedAt) return Conflict();
        var now = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), edit.UpdatedAt.Value + 1);
        var title = edit.Title.Trim();
        switch (entity)
        {
            case LibraryEntity l:
                l.Name = title; l.Description = edit.Content; l.UpdatedAt = now;
                break;
            case MemoryTreeNodeEntity n:
                n.Name = title; n.Summary = edit.Content; n.UpdatedAt = now;
                break;
            case BookEntity b:
                b.Title = title; b.Summary = edit.Content; b.UpdatedAt = now; b.Version++; b.Embedding = null;
                break;
            case ChapterEntity c:
                c.Title = title; c.Content = edit.Content; c.UpdatedAt = now; c.WordCount = edit.Content.Length;
                c.TitleTokens = MemoryLibrary.SegmentForIndex(title);
                c.ContentTokens = MemoryLibrary.SegmentForIndex(edit.Content);
                c.Embedding = null;
                var owner = await db.Books.SingleAsync(b => b.BookId == c.BookId, ct);
                owner.UpdatedAt = now; owner.Version++;
                break;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(Document(entity));
    }

    private const string PageContainer = "notebook/pages/";

    [HttpPost("{agentId}/document/{kind}/{id}/children")]
    public async Task<IActionResult> AddPage(string workspaceId, string agentId, string kind, string id,
        [FromBody] NotebookEdit edit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(edit.Title) || edit.Title.Length > 200) return BadRequest();
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var parent = await FindAsync(db, workspaceId, agentId, kind, id, ct);
        if (parent == null) return NotFound();
        var title = edit.Title.Trim();
        BookEntity book;
        if (parent is LibraryEntity or MemoryTreeNodeEntity)
        {
            var libraryId = parent is LibraryEntity l ? l.LibraryId : ((MemoryTreeNodeEntity)parent).LibraryId;
            var marker = PageContainer + id;
            var existing = await db.Books.FirstOrDefaultAsync(b => b.Status == "active" && b.LibraryId == libraryId &&
                db.BookIndexes.Any(i => i.BookId == b.BookId && i.TagPath == marker), ct);
            book = existing ?? new BookEntity { LibraryId = libraryId, Title = parent is MemoryTreeNodeEntity n ? n.Name : "我的笔记" };
            if (existing == null)
            {
                db.Books.Add(book);
                db.BookIndexes.Add(new BookIndexEntity { BookId = book.BookId, TagPath = marker });
            }
        }
        else
        {
            book = parent as BookEntity ?? await db.Books.SingleAsync(b => b.BookId == ((ChapterEntity)parent).BookId, ct);
        }
        var note = new ChapterEntity { BookId = book.BookId, Title = title, Content = edit.Content,
            TitleTokens = MemoryLibrary.SegmentForIndex(title), ContentTokens = MemoryLibrary.SegmentForIndex(edit.Content),
            WordCount = edit.Content.Length, AgentInstanceId = agentId,
            ChapterOrder = (await db.Chapters.Where(c => c.BookId == book.BookId).MaxAsync(c => (int?)c.ChapterOrder, ct) ?? -1) + 1 };
        db.Chapters.Add(note);
        if (parent is ChapterEntity chapter)
            db.ChapterRelations.Add(new ChapterRelationEntity { SourceChapterId = chapter.ChapterId,
                TargetChapterId = note.ChapterId, RelationType = "subpage" });
        book.UpdatedAt = note.UpdatedAt; book.Version++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(Document(note) with { ParentId = id });
    }

    [HttpGet("counts")]
    public async Task<IActionResult> Counts(string workspaceId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var counts = await (from c in MemoryLibrary.Knowledge(db.Chapters).AsNoTracking()
            join b in db.Books on c.BookId equals b.BookId
            join l in db.Libraries on b.LibraryId equals l.LibraryId
            where l.WorkspaceId == workspaceId && l.AgentId != null && b.Status == "active" && c.Status == "active"
                && (c.AgentInstanceId == null || c.AgentInstanceId == l.AgentId)
            group c by new { l.AgentId, l.LibraryId } into g
            select new { g.Key.AgentId, g.Key.LibraryId, Total = g.Count(), Important = g.Count(c => c.Importance >= .7) })
            .ToListAsync(ct);
        return Ok(counts);
    }

    [HttpGet("{agentId}/receipts")]
    public async Task<IActionResult> Receipts(string workspaceId, string agentId, [FromQuery] int offset, CancellationToken ct)
    {
        if (offset < 0) return BadRequest();
        await using var db = await factory.CreateDbContextAsync(ct);
        var receipts = await (from c in db.Chapters.AsNoTracking()
            join b in db.Books on c.BookId equals b.BookId
            join l in db.Libraries on b.LibraryId equals l.LibraryId
            where l.WorkspaceId == workspaceId && l.AgentId == agentId && b.Status == "active" && c.Status == "active" &&
                (c.AgentInstanceId == null || c.AgentInstanceId == agentId) && c.Importance < .7 &&
                c.Title.StartsWith("终端执行: ") && c.Content.StartsWith("[终端执行记录]")
            orderby c.CreatedAt descending, c.ChapterId
            select new { c.ChapterId, c.Title, c.CreatedAt, c.Content }).Skip(offset).Take(30).ToListAsync(ct);
        return Ok(receipts);
    }

    [HttpGet("{agentId}/pages")]
    public async Task<IActionResult> Pages(string workspaceId, string agentId, [FromQuery] bool important,
        [FromQuery] int offset, CancellationToken ct)
    {
        if (offset < 0) return BadRequest();
        await using var db = await factory.CreateDbContextAsync(ct);
        var notes = Notes(db, workspaceId, agentId).AsNoTracking();
        if (important) notes = notes.Where(c => c.Importance >= .7);
        var items = await (from n in notes
            join b in db.Books on n.BookId equals b.BookId
            orderby n.UpdatedAt descending, n.ChapterId
            select new { n.ChapterId, n.Title, n.BookId, b.LibraryId, BookTitle = b.Title, n.Importance, n.UpdatedAt,
                Snippet = n.Content.Substring(0, 120) }).Skip(offset).Take(40).ToListAsync(ct);
        return Ok(items);
    }

    [HttpGet("{agentId}/pages/{id}/links")]
    public async Task<IActionResult> Links(string workspaceId, string agentId, string id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var notes = Notes(db, workspaceId, agentId).AsNoTracking();
        var source = await notes.Where(c => c.ChapterId == id)
            .Select(c => new { c.SourceSessionId, c.SourceMessageId }).SingleOrDefaultAsync(ct);
        if (source == null) return NotFound();
        var edges = await (from edge in db.ChapterRelations.AsNoTracking()
            where edge.RelationType != "subpage" && (edge.SourceChapterId == id || edge.TargetChapterId == id)
            join c in notes on (edge.SourceChapterId == id ? edge.TargetChapterId : edge.SourceChapterId) equals c.ChapterId
            join b in db.Books on c.BookId equals b.BookId
            orderby edge.CreatedAt descending
            select new { c.ChapterId, c.BookId, c.Title, b.LibraryId, BookTitle = b.Title, edge.Description, edge.RelationId,
                Incoming = edge.TargetChapterId == id, Editable = edge.RelationType == "manual" }).Take(100).ToListAsync(ct);
        return Ok(new { source, edges });
    }

    public sealed record ImportanceRequest(bool Important);

    [HttpPut("{agentId}/pages/{id}/important")]
    public async Task<IActionResult> Important(string workspaceId, string agentId, string id,
        [FromBody] ImportanceRequest request, CancellationToken ct)
    {
        var important = request.Important;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var chapter = await Notes(db, workspaceId, agentId).SingleOrDefaultAsync(c => c.ChapterId == id, ct);
        if (chapter == null) return NotFound();
        if (important != (chapter.Importance >= .7))
        {
            chapter.Importance = important ? .95 : .5;
            chapter.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var book = await db.Books.SingleAsync(x => x.BookId == chapter.BookId, ct);
            book.Version++;
            book.UpdatedAt = chapter.UpdatedAt;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new { chapter.Importance, chapter.UpdatedAt });
    }

    [HttpPost("{agentId}/pages/{id}/links/{target}")]
    public async Task<IActionResult> LinkPages(string workspaceId, string agentId, string id, string target, CancellationToken ct)
    {
        if (target == id) return BadRequest();
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await Notes(db, workspaceId, agentId).CountAsync(c => c.ChapterId == id || c.ChapterId == target, ct) != 2)
            return NotFound();
        if (!await db.ChapterRelations.AnyAsync(e => (e.SourceChapterId == id && e.TargetChapterId == target)
            || (e.TargetChapterId == id && e.SourceChapterId == target), ct))
        {
            db.ChapterRelations.Add(new ChapterRelationEntity { SourceChapterId = id, TargetChapterId = target,
                RelationType = "manual", Description = "手动关联" });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new { linked = true });
    }

    [HttpDelete("{agentId}/pages/{id}/links/{relationId}")]
    public async Task<IActionResult> Unlink(string workspaceId, string agentId, string id, string relationId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var notes = Notes(db, workspaceId, agentId);
        var count = await db.ChapterRelations.Where(e => e.RelationId == relationId && e.RelationType == "manual" &&
            (e.SourceChapterId == id || e.TargetChapterId == id) && notes.Any(n => n.ChapterId == e.SourceChapterId)
            && notes.Any(n => n.ChapterId == e.TargetChapterId)).ExecuteDeleteAsync(ct);
        return count == 1 ? Ok(new { linked = false }) : NotFound();
    }
}
