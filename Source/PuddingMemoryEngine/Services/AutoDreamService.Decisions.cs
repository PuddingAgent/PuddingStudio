using Microsoft.EntityFrameworkCore;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;

namespace PuddingMemoryEngine.Services;

public sealed partial class AutoDreamService
{
    public async Task<IReadOnlyList<DreamPlan>> HistoryAsync(string ws, string agent, int skip, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.DreamPlans.AsNoTracking().Where(x => x.WorkspaceId == ws && x.AgentId == agent)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip(skip).Take(20)
            .Include(x => x.Changes).ThenInclude(x => x.Decisions).AsSplitQuery().ToListAsync(ct);
    }

    // SQLite acquires the writer lock before reading the version. A replay never re-enters the model.
    public async Task<string> DecideAsync(string ws, string agent, string planId, string changeId,
        string action, string actor, CancellationToken ct)
    {
        if (action is not ("apply" or "reject" or "undo" or "useful" or "incorrect")) return "invalid";
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var plan = await db.DreamPlans.Where(x => x.WorkspaceId == ws && x.AgentId == agent && x.Id == planId)
            .Include(x => x.Changes.Where(c => c.Id == changeId)).ThenInclude(x => x.Decisions).SingleOrDefaultAsync(ct);
        var change = plan?.Changes.SingleOrDefault();
        if (change == null) return "missing";
        var applied = change.Decisions.SingleOrDefault(x => x.Action == "apply");
        if (change.Decisions.Any(x => x.Action == action)) return "unchanged";
        if (change.Decisions.Any(x => x.Action is "undo" or "reject") ||
            (applied == null) != (action is "apply" or "reject")) return "conflict";

        if (action is "reject" or "useful" or "incorrect")
        {
            if (action != "reject" && change.Decisions.Any(x => x.Action is "useful" or "incorrect")) return "conflict";
            change.Decisions.Add(new DreamDecision { Action = action, Actor = actor });
        }
        else
        {
            var visible = Visible(db, ws, agent);
            var row = change.ChapterId == null ? null : await visible.SingleOrDefaultAsync(x => x.ChapterId == change.ChapterId, ct);
            var other = change.OtherId == null ? null : await visible.SingleOrDefaultAsync(x => x.ChapterId == change.OtherId, ct);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ChapterEntity? added = null;
            string? result = null;
            var oldImportance = row?.Importance;
            if (applied == null)
            {
                if (Stamp(row, other) != change.Stamp || (row != null && (row.Status != "active" || Protected(row))) ||
                    (other != null && (other.Status != "active" || Protected(other)))) return "conflict";
                if (row != null && change.Kind is "merge" or "archive" or "update" or "supersede")
                {
                    var title = await db.Books.Where(x => x.BookId == row.BookId).Select(x => x.Title).SingleAsync(ct);
                    if (Protected(new ChapterEntity { Title = title })) return "protected";
                }
                switch (change.Kind)
                {
                    case "create":
                    case "update":
                    case "supersede":
                    case "skill":
                        if (await visible.AnyAsync(x => x.Status == "active" && x.Content == change.After, ct)) return "conflict";
                        var skill = change.Kind == "skill";
                        var bookId = skill ? await FindOrCreateBookAsync(db, ws, agent, "待评估的技能", ct)
                            : row?.BookId ?? "";
                        added = new ChapterEntity
                        {
                            BookId = bookId, Title = change.Title, Content = change.After, WordCount = change.After.Length,
                            ChapterOrder = row?.ChapterOrder ?? 0, Importance = row?.Importance ?? .5,
                            TitleTokens = MemoryLibrary.SegmentForIndex(change.Title),
                            ContentTokens = MemoryLibrary.SegmentForIndex(change.After),
                            AgentInstanceId = row == null || skill ? agent : row.AgentInstanceId,
                            Tags = skill ? "经验笔记,待晋级" : row?.Tags, Scene = row?.Scene, Constraints = row?.Constraints,
                            SourceSessionId = plan!.SessionId ?? row?.SourceSessionId,
                            SourceMessageId = change.SourceMessageId ?? row?.SourceMessageId,
                            SourceTurnId = change.SourceTurnId ?? row?.SourceTurnId,
                            SourceReference = row?.SourceReference, ReferenceType = row?.ReferenceType ?? "none",
                            Status = skill ? "candidate" : "active"
                        };
                        if (row == null && !skill)
                        {
                            var lib = await MemoryCatalog.OwnerAsync(db, ws, agent, ct);
                            if (added.Title.Trim().ToLowerInvariant() is "fact" or "summary" or "事实" or "记忆")
                                added.Title = CatalogEntry.Heading(added.Content);
                            var classification = CatalogEntry.Extract(added.Content);
                            await MemoryCatalog.PlaceAsync(db, lib, added, CatalogEntry.Subject(added.Title + added.Content),
                                classification?.Kind ?? "04 会话结论", ct);
                            if (classification?.Important == true) added.Importance = .85;
                        }
                        db.Chapters.Add(added);
                        result = added.ChapterId;
                        if (row != null && !skill) Supersede(row, result, now);
                        break;
                    case "merge":
                        Supersede(other!, row!.ChapterId, now);
                        break;
                    case "archive":
                        row!.Status = "archived";
                        break;
                    case "reinforce":
                        if (await db.DreamChanges.AnyAsync(x => x.ChapterId == change.ChapterId &&
                            x.SourceMessageId == change.SourceMessageId && x.Decisions.Any(d => d.Action == "apply"), ct))
                            return "conflict";
                        row!.Importance = Math.Min(.8, row.Importance + .05);
                        break;
                    case "relate":
                        if (await db.ChapterRelations.AnyAsync(x => x.RelationType == "related_to" &&
                            ((x.SourceChapterId == row!.ChapterId && x.TargetChapterId == other!.ChapterId) ||
                             (x.SourceChapterId == other!.ChapterId && x.TargetChapterId == row!.ChapterId)), ct)) return "conflict";
                        var edge = new ChapterRelationEntity { SourceChapterId = row!.ChapterId, TargetChapterId = other!.ChapterId,
                            RelationType = "related_to", Description = change.Reason };
                        db.ChapterRelations.Add(edge);
                        result = edge.RelationId;
                        break;
                    default: return "invalid";
                }
            }
            else
            {
                if (applied.ResultId != null && change.Kind != "relate")
                    added = await visible.SingleOrDefaultAsync(x => x.ChapterId == applied.ResultId, ct);
                if (Stamp(row, other, added) != applied.Stamp) return "conflict";
                if (added != null) added.Status = "reverted";
                switch (change.Kind)
                {
                    case "archive":
                    case "supersede":
                    case "update": Restore(row!); break;
                    case "merge": Restore(other!); break;
                    case "reinforce": row!.Importance = applied.OldImportance!.Value; break;
                    case "relate":
                        var edge = await db.ChapterRelations.SingleOrDefaultAsync(x => x.RelationId == applied.ResultId, ct);
                        if (edge == null || edge.Description != change.Reason || edge.SourceChapterId != row!.ChapterId ||
                            edge.TargetChapterId != other!.ChapterId || edge.RelationType != "related_to" || edge.Weight != 1)
                            return "conflict";
                        db.ChapterRelations.Remove(edge);
                        break;
                }
            }
            var affected = new[] { row, other, added }.OfType<ChapterEntity>()
                .Where(c => db.Entry(c).State is EntityState.Modified or EntityState.Added).ToList();
            foreach (var chapter in affected) chapter.UpdatedAt = now;
            foreach (var bookId in affected.Select(x => x.BookId).Distinct())
            {
                var book = await db.Books.FindAsync([bookId], ct);
                book!.Version++;
                book.UpdatedAt = now;
            }
            change.Decisions.Add(new DreamDecision { Action = action, Actor = actor, ResultId = result,
                Stamp = Stamp(row, other, added), OldImportance = oldImportance });
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (action is "apply" or "undo") Interlocked.Increment(ref _revision);
        return "ok";
    }

    private static void Restore(ChapterEntity row)
    {
        row.Status = "active";
        row.SupersededByChapterId = null;
        row.SupersededAt = null;
    }

    private static void Supersede(ChapterEntity row, string next, long now)
    {
        row.Status = "superseded";
        row.SupersededByChapterId = next;
        row.SupersededAt = now;
    }

    private static async Task<string> FindOrCreateBookAsync(MemoryLibraryDbContext db, string ws,
        string agent, string title, CancellationToken ct)
    {
        var library = await MemoryCatalog.OwnerAsync(db, ws, agent, ct);
        var existing = await db.Books.FirstOrDefaultAsync(b => b.LibraryId == library.LibraryId &&
            b.Status == "active" && b.Title == title, ct);
        if (existing != null) return existing.BookId;
        var book = new BookEntity { LibraryId = library.LibraryId, Title = title };
        db.Books.Add(book);
        return book.BookId;
    }
}
