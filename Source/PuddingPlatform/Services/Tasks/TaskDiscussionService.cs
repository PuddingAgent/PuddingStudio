using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

public sealed class TaskDiscussionService(IDbContextFactory<PlatformDbContext> factory) : ITaskDiscussion
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private const int PageSize = 50;

    private static async Task RequireTaskAsync(PlatformDbContext db, string ws, string id, CancellationToken ct)
    {
        if (!await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws && t.TaskId == id, ct))
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务，请返回任务列表刷新。", id);
    }

    private static IQueryable<TaskPost> Posts(PlatformDbContext db, string ws, string id, long? before) =>
        from c in db.TaskComments.AsNoTracking()
        where c.WorkspaceId == ws && c.TaskId == id && (before == null || c.Id < before)
        join detail in db.TaskPostDetails on c.CommentId equals detail.CommentId into details
        from d in details.DefaultIfEmpty()
        orderby c.Id descending
        select new TaskPost(c.Id, c.CommentId, TaskWireMaps.CommentAuthorKindToString(c.AuthorKind),
            c.AuthorId, c.Content, c.CreatedAtUtc, d.ReplyTo, d.Mention,
            d != null && d.Deliverable, d.FileName, d == null ? 0 : d.FileSize);

    public async Task<TaskPostPage> ReadAsync(string workspaceId, string taskId, long? before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await RequireTaskAsync(db, workspaceId, taskId, ct);
        var posts = await Posts(db, workspaceId, taskId, before).Take(PageSize + 1).ToListAsync(ct);
        var more = posts.Count > PageSize;
        if (more) posts.RemoveAt(PageSize);
        posts.Reverse();
        return new(posts, more ? posts[0].Sequence : null);
    }

    public Task<TaskPost> PostAsAgentAsync(string workspaceId, string taskId, string agentId,
        TaskPostDraft draft, CancellationToken ct) =>
        // Agent posts never trigger invitations, even when the text contains @.
        WriteAsync(workspaceId, taskId, TaskCommentAuthorKind.Agent, agentId, draft with { Mention = null }, ct);

    public async Task<TaskPost> WriteAsync(string ws, string id, TaskCommentAuthorKind kind,
        string? author, TaskPostDraft draft, CancellationToken ct)
    {
        var text = draft.Content.Trim();
        var size = draft.File?.Length ?? 0;
        var name = draft.FileName?.Trim();
        if ((text.Length == 0 && size == 0) || text.Length > 32000 || size > MaxBytes ||
            (kind == TaskCommentAuthorKind.Agent && string.IsNullOrWhiteSpace(author)) ||
            (draft.File != null && (size == 0 || string.IsNullOrEmpty(name) || name.Length > 180 ||
                name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', ':']) >= 0 || name is "." or "..")))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请检查留言内容、附件大小和文件名。", id);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await RequireTaskAsync(db, ws, id, ct);
        if (draft.ReplyTo != null && !await db.TaskComments.AnyAsync(c => c.WorkspaceId == ws &&
            c.TaskId == id && c.CommentId == draft.ReplyTo, ct))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "引用的留言不存在，请重新选择。", id);

        var post = new TaskCommentEntity
        {
            CommentId = Guid.NewGuid().ToString("N"), TaskId = id, WorkspaceId = ws,
            AuthorKind = kind, AuthorId = author, Content = text, CreatedAtUtc = DateTimeOffset.UtcNow,
        };
        db.TaskComments.Add(post);
        if (draft.ReplyTo != null || draft.Mention != null || draft.Deliverable || size > 0)
            db.TaskPostDetails.Add(new TaskPostDetailEntity
            {
                CommentId = post.CommentId, ReplyTo = draft.ReplyTo, Mention = draft.Mention,
                Deliverable = draft.Deliverable, FileName = size > 0 ? name : null,
                FileSize = size, FileData = draft.File,
            });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(post.Id, post.CommentId, TaskWireMaps.CommentAuthorKindToString(kind),
            author, text, post.CreatedAtUtc, draft.ReplyTo, draft.Mention, draft.Deliverable,
            size > 0 ? name : null, size);
    }

    public async Task<(string Name, byte[] Bytes)?> FileAsync(string ws, string id, string commentId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await RequireTaskAsync(db, ws, id, ct);
        var row = await (from c in db.TaskComments
            join d in db.TaskPostDetails on c.CommentId equals d.CommentId
            where c.WorkspaceId == ws && c.TaskId == id && c.CommentId == commentId && d.FileData != null
            select new { d.FileName, d.FileData }).SingleOrDefaultAsync(ct);
        return row == null ? null : (row.FileName!, row.FileData!);
    }
}
