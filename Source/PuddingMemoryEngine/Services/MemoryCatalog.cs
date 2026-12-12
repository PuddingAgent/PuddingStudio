using Microsoft.EntityFrameworkCore;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;

namespace PuddingMemoryEngine.Services;

/// <summary>Persist book placement and searchable call numbers in the same transaction as the note.</summary>
public static class MemoryCatalog
{
    public const int VolumeSize = 20;

    public static async Task<LibraryEntity> OwnerAsync(MemoryLibraryDbContext db, string ws, string agent, CancellationToken ct)
    {
        var library = await db.Libraries.Where(l => l.WorkspaceId == ws && l.AgentId == agent)
            .OrderBy(l => l.LibraryId).FirstOrDefaultAsync(ct);
        if (library != null) return library;
        library = new LibraryEntity { WorkspaceId = ws, AgentId = agent, Name = "智能体记忆" };
        db.Libraries.Add(library);
        return library;
    }

    public static async Task PlaceAsync(MemoryLibraryDbContext db, LibraryEntity library, ChapterEntity note,
        string topic, string kind, CancellationToken ct)
    {
        var route = "catalog/" + topic[..2];
        var node = db.MemoryTreeNodes.Local.FirstOrDefault(n => n.LibraryId == library.LibraryId && n.Path == route)
            ?? await db.MemoryTreeNodes.FirstOrDefaultAsync(n => n.LibraryId == library.LibraryId &&
                n.WorkspaceId == library.WorkspaceId && n.Path == route && n.Status == "active", ct);
        if (node == null)
        {
            node = new MemoryTreeNodeEntity { WorkspaceId = library.WorkspaceId, LibraryId = library.LibraryId,
                Path = route, Name = topic, NodeType = "topic", SortOrder = int.Parse(topic[..2]) };
            db.MemoryTreeNodes.Add(node);
        }

        var prefix = topic[..2] + "." + kind[..2];
        var index = route + "/" + kind[..2];
        var book = await (from b in db.Books join i in db.BookIndexes on b.BookId equals i.BookId
            where b.LibraryId == library.LibraryId && b.Status == "active" && i.TagPath == index
            join shelf in db.BookIndexes on b.BookId equals shelf.BookId
            where shelf.TagPath.StartsWith("shelf/")
            orderby shelf.TagPath descending select b).FirstOrDefaultAsync(ct);
        var serial = book == null ? 0 : (await db.Chapters.Where(c => c.BookId == book.BookId)
            .MaxAsync(c => (int?)c.ChapterOrder, ct) ?? 0);
        if (book == null || serial >= VolumeSize)
        {
            // Never recycle a volume number even after archival.
            var volume = 1 + await (from b in db.Books join i in db.BookIndexes on b.BookId equals i.BookId
                where b.LibraryId == library.LibraryId && i.TagPath == index select b.BookId).CountAsync(ct);
            string name;
            do { name = $"{prefix}.{volume++:D3} · {kind[3..]}"; }
            while (await db.Books.AnyAsync(b => b.LibraryId == library.LibraryId && b.Title == name, ct));
            book = new BookEntity { LibraryId = library.LibraryId, Title = name,
                Summary = $"{topic[3..]} / {kind[3..]}　·　按入藏顺序编号，每卷最多 {VolumeSize} 页。" };
            db.Books.Add(book);
            db.BookTreeMounts.Add(new BookTreeMountEntity { BookId = book.BookId, NodeId = node.NodeId });
            db.BookIndexes.Add(new BookIndexEntity { BookId = book.BookId, TagPath = index });
            serial = 0;
        }
        note.BookId = book.BookId;
        note.ChapterOrder = serial + 1;
        // Editable titles are independent from the stable shelf mark.
        var volumeKey = await db.BookIndexes.Where(i => i.BookId == book.BookId && i.TagPath.StartsWith("shelf/"))
            .Select(i => i.TagPath).FirstOrDefaultAsync(ct);
        if (volumeKey == null)
        {
            volumeKey = "shelf/" + book.Title.Split(' ')[0];
            db.BookIndexes.Add(new BookIndexEntity { BookId = book.BookId, TagPath = volumeKey });
        }
        var number = $"{volumeKey[6..]}.{note.ChapterOrder:D2}";
        note.Title = (number + " · " + note.Title.Trim());
        if (note.Title.Length > 200) note.Title = note.Title[..200];
        note.Tags = $"catalog:{number},{topic[3..]},{kind[3..]}";
        note.TitleTokens = MemoryLibrary.SegmentForIndex(note.Title + " " + note.Tags);
        note.ContentTokens = MemoryLibrary.SegmentForIndex(note.Content);
        book.Version++;
        book.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    // Process only records bearing the old save_memory signature. Never touch named pages,
    // manually starred notes, foreign agents, explicit subpages or records with manual links.
    public static async Task<int> OrganizeAsync(IDbContextFactory<MemoryLibraryDbContext> factory, CancellationToken ct,
        string? workspace = null, string? agent = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var candidates = from c in db.Chapters join b in db.Books on c.BookId equals b.BookId
            join l in db.Libraries on b.LibraryId equals l.LibraryId
            where c.Title == "fact" && c.Status == "active" && b.Status == "active" && c.Importance == .7 &&
                c.AgentInstanceId != null && l.AgentId == c.AgentInstanceId && c.SourceSessionId == null &&
                c.Tags == null && (workspace == null || l.WorkspaceId == workspace) && (agent == null || l.AgentId == agent)
                && !db.ChapterRelations.Any(e => (e.RelationType == "subpage" || e.RelationType == "manual") &&
                    (e.SourceChapterId == c.ChapterId || e.TargetChapterId == c.ChapterId))
            select new { l.LibraryId, c.ChapterId, c.BookId, c.CreatedAt };
        var libraryId = await candidates.Select(x => x.LibraryId).FirstOrDefaultAsync(ct);
        if (libraryId == null) return 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var lib = await db.Libraries.SingleAsync(l => l.LibraryId == libraryId, ct);
        var ids = await candidates.Where(x => x.LibraryId == libraryId).OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.ChapterId).Take(256).Select(x => x.ChapterId).ToListAsync(ct);
        if (ids.Count == 0) return 0;
        var originals = await db.Chapters.Where(c => ids.Contains(c.ChapterId))
            .OrderByDescending(c => c.CreatedAt).ThenBy(c => c.ChapterId)
            .Select(c => new { c.ChapterId, c.BookId, c.SourceTurnId, c.SourceMessageId, Body = c.Content.Substring(0, 12001) })
            .ToListAsync(ct);
        var run = new DreamRun { Mode = "catalog", Trigger = "library", WorkspaceId = lib.WorkspaceId,
            AgentId = lib.AgentId!, Total = ids.Count, Scanned = ids.Count };
        run.Steps.Add(new DreamStep { Sequence = 1, Stage = "辨别素材", Detail = $"发现 {ids.Count} 条旧版无标题记录，原文独立保存。" });
        foreach (var item in originals)
        {
            var entry = CatalogEntry.Extract(item.Body);
            if (entry == null) continue;
            if (await db.Chapters.AnyAsync(c => c.AgentInstanceId == lib.AgentId && c.Status == "active" &&
                c.Title != "fact" && c.Content == entry.Body && db.Books.Any(b => b.BookId == c.BookId && b.LibraryId == libraryId), ct))
            { run.DuplicateCount++; continue; }
            var note = new ChapterEntity { AgentInstanceId = lib.AgentId, Title = entry.Title, Content = entry.Body,
                WordCount = entry.Body.Length, SourceMessageId = item.SourceMessageId, SourceTurnId = item.SourceTurnId,
                SourceReference = item.ChapterId, ReferenceType = "material", Importance = entry.Important ? .85 : .6 };
            await PlaceAsync(db, lib, note, entry.Topic, entry.Kind, ct);
            db.Chapters.Add(note);
            await db.SaveChangesAsync(ct);
            run.Applied++;
        }
        // The complete raw text, ID, timestamps, source metadata and vector are retained.
        await db.Chapters.Where(c => ids.Contains(c.ChapterId)).ExecuteUpdateAsync(
            s => s.SetProperty(c => c.Status, "material"), ct);
        var affected = originals.Select(c => c.BookId).Distinct().ToArray();
        await db.Books.Where(b => affected.Contains(b.BookId)).ExecuteUpdateAsync(
            s => s.SetProperty(b => b.Version, b => b.Version + 1), ct);
        run.Skipped = run.Scanned - run.Applied;
        run.Steps.Add(new DreamStep { Sequence = 2, Stage = "提取结论",
            Detail = $"保留 {run.Applied} 条独立约定、偏好或成对的根因与解决方法。其余仅归档，含重复 {run.DuplicateCount} 条。" });
        run.Steps.Add(new DreamStep { Sequence = 3, Stage = "编目与索引",
            Detail = "按主题、类型和分卷组织内容，生成馆藏编号和全文索引。原始记录可在历史素材中查看。" });
        run.State = "completed";
        run.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.DreamRuns.Add(run);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ids.Count;
    }
}
