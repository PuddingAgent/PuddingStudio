using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

public sealed record PeerTaskCard(string TaskId, string Title, string? Description, string? AcceptanceCriteria,
    string Status, string Priority, int Version, string? ProgressSummary, string? BlockerReason, bool ReadOnly);

public enum PeerTaskError { InvalidId, OutsideTurn, Ambiguous, NotFoundOrNotYours, NotFound, NotYours, Ended, Unassigned }

public sealed class TaskDiscussionService(IDbContextFactory<PlatformDbContext> factory) : ITaskDiscussion
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private const int PageSize = 50;

    // The sender and CLI ingress must agree on the author, mention and exact invitation content.
    public static async Task<MessageEnvelope?> ReadInvitationAsync(PlatformDbContext db, string workspaceId,
        string taskId, string commentId, string user, CancellationToken ct)
    {
        var row = await (from c in db.TaskComments
                         join d in db.TaskPostDetails on c.CommentId equals d.CommentId
                         join t in db.WorkspaceTasks on c.TaskId equals t.TaskId
                         where c.WorkspaceId == workspaceId && t.WorkspaceId == workspaceId && c.TaskId == taskId &&
                               c.CommentId == commentId && c.AuthorKind == TaskCommentAuthorKind.User && c.AuthorId == user
                         select new { d.Mention, t.Title, c.Content }).SingleOrDefaultAsync(ct);
        if (row?.Mention == null) return null;
        return new MessageEnvelope
        {
            MessageId = commentId, RoomId = "task-" + taskId, Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            From = new MessageAddress { Kind = MessageEndpointKinds.User, WorkspaceId = workspaceId, Id = user },
            To = [new MessageAddress { Kind = MessageEndpointKinds.Agent, WorkspaceId = workspaceId, Id = row.Mention }],
            Content = $"任务讨论邀请《{row.Title}》。请用 manage_tasks(action=comments, task_id={taskId}) 阅读，" +
                      $"用 manage_tasks(action=comment, task_id={taskId}, reply_to={commentId}, content=答复) 在原任务下回复。" +
                      "仅参与讨论，未指派执行。请勿引用私人会话。\n" + row.Content,
            Metadata = new Dictionary<string, string> { ["source"] = "task_discussion", ["taskId"] = taskId, ["commentId"] = commentId },
        };
    }

    // A preferred agent or a historical attempt is not an active assignment.
    private static IQueryable<WorkspaceTaskEntity> Assigned(PlatformDbContext db, string ws, string agentId) =>
        from t in db.WorkspaceTasks.AsNoTracking()
        join a in db.TaskAssignmentAttempts on t.ActiveAssignmentId equals a.AttemptId
        where t.WorkspaceId == ws && a.WorkspaceId == ws && a.TaskId == t.TaskId &&
              a.AgentId == agentId && a.ReleasedAtUtc == null &&
              (a.Status == AssignmentAttemptStatus.Assigned || a.Status == AssignmentAttemptStatus.InProgress) &&
              (t.Status == WorkspaceTaskStatus.Assigned || t.Status == WorkspaceTaskStatus.InProgress ||
               t.Status == WorkspaceTaskStatus.Blocked)
        select t;

    public async Task<(PeerTaskCard? Card, PeerTaskError? Error)> GetPeerCardAsync(
        string ws, string id, string agentId, string? boundTaskId, CancellationToken ct, string? boundAssignmentId = null)
    {
        if (id.Length is < 8 or > 32 || !id.All(char.IsAsciiHexDigit))
            return (null, PeerTaskError.InvalidId);
        id = id.ToLowerInvariant();
        if (boundTaskId != null)
        {
            if (boundTaskId.Length != 32 || !boundTaskId.StartsWith(id, StringComparison.Ordinal))
                return (null, PeerTaskError.OutsideTurn);
            id = boundTaskId;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var preferred = db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws &&
            t.PreferredAgentId == agentId && t.ActiveAssignmentId == null);
        // Resolve only within this turn's readable set. A hidden collision must not change the result.
        var readable = Assigned(db, ws, agentId).Concat(preferred.Where(t => t.Status == WorkspaceTaskStatus.Ready));
        if (boundAssignmentId != null)
            readable = readable.Where(t => t.ActiveAssignmentId == boundAssignmentId);
        var matches = id.Length == 32
            ? readable.Where(t => t.TaskId == id)
            : readable.Where(t => t.TaskId.Length == 32 && t.TaskId.StartsWith(id));
        var cards = await matches.Take(2).Select(t => new PeerTaskCard(t.TaskId, t.Title,
            t.Description, t.AcceptanceCriteria, TaskWireMaps.StatusToString(t.Status),
            TaskWireMaps.PriorityToString(t.Priority), t.Version, t.ProgressSummary, t.BlockerReason,
            t.Status == WorkspaceTaskStatus.Ready)).ToListAsync(ct);
        if (cards.Count == 1) return (cards[0], null);
        if (cards.Count > 1) return (null, PeerTaskError.Ambiguous);

        // Only a host-issued binding establishes prior knowledge of an arbitrary ID. Unbound
        // callers get the same miss for absent and private cards, even with an exact key.
        if (id.Length < 32) return (null, PeerTaskError.NotFoundOrNotYours);
        var known = boundTaskId == null ? preferred : db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws);
        var state = await known.Where(t => t.TaskId == id).Select(t => new
        {
            t.Status,
            Unassigned = t.ActiveAssignmentId == null && (t.PreferredAgentId == null || t.PreferredAgentId == agentId)
        }).SingleOrDefaultAsync(ct);
        if (state == null)
            return (null, boundTaskId == null ? PeerTaskError.NotFoundOrNotYours : PeerTaskError.NotFound);
        if (!state.Unassigned) return (null, PeerTaskError.NotYours);
        return (null, TaskStateMachine.IsTerminal(state.Status) ? PeerTaskError.Ended : PeerTaskError.Unassigned);
    }

    private static async Task RequireTaskAsync(PlatformDbContext db, string ws, string id, CancellationToken ct)
    {
        if (!await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws && t.TaskId == id, ct))
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务，请返回任务列表刷新。", id);
    }

    internal static IQueryable<TaskPost> Posts(PlatformDbContext db, string ws, string id, long? before,
        string? commentId = null, bool filesOnly = false) =>
        from c in db.TaskComments.AsNoTracking()
        where c.WorkspaceId == ws && c.TaskId == id && (before == null || c.Id < before) &&
              (commentId == null || c.CommentId == commentId)
        join detail in db.TaskPostDetails on c.CommentId equals detail.CommentId into details
        from d in details.DefaultIfEmpty()
        where !filesOnly || (d != null && (d.Deliverable || d.FileName != null))
        orderby c.Id descending
        select new TaskPost(c.Id, c.CommentId, TaskWireMaps.CommentAuthorKindToString(c.AuthorKind),
            c.AuthorId, c.Content, c.CreatedAtUtc, d.ReplyTo, d.Mention,
            d != null && d.Deliverable, d.FileName, d == null ? 0 : d.FileSize);

    public async Task<TaskPostPage> ReadAsync(string workspaceId, string taskId, long? before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await RequireTaskAsync(db, workspaceId, taskId, ct);
        return await ReadPageAsync(db, workspaceId, taskId, before, PageSize, ct);
    }

    public async Task<TaskPostPage> ReadInvitedAsync(string ws, string id, string user, string agentId,
        string invitationId, long? before, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if ((await ReadInvitationAsync(db, ws, id, invitationId, user, ct))?.To.Single().Id != agentId)
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。", id);
        // Four 32k comments fit the Hub's 1 MB response even with JSON escaping.
        return await ReadPageAsync(db, ws, id, before, 4, ct);
    }

    private static async Task<TaskPostPage> ReadPageAsync(PlatformDbContext db, string workspaceId, string taskId,
        long? before, int pageSize, CancellationToken ct)
    {
        var posts = await Posts(db, workspaceId, taskId, before).Take(pageSize + 1).ToListAsync(ct);
        var more = posts.Count > pageSize;
        if (more) posts.RemoveAt(pageSize);
        posts.Reverse();
        return new(posts, more ? posts[0].Sequence : null);
    }

    public Task<TaskPost> PostAsAgentAsync(string workspaceId, string taskId, string agentId,
        TaskPostDraft draft, CancellationToken ct) =>
        // Agent posts never trigger invitations, even when the text contains @.
        WriteAsync(workspaceId, taskId, TaskCommentAuthorKind.Agent, agentId, draft with { Mention = null }, ct);

    public Task<TaskPost> WriteAsync(string ws, string id, TaskCommentAuthorKind kind,
        string? author, TaskPostDraft draft, CancellationToken ct) =>
        WriteCoreAsync(ws, id, kind, author, draft, null, ct);

    internal Task<TaskPost> PostExternalAsync(string ws, string id, string agentId, TaskPostDraft draft,
        string commentId, CancellationToken ct) =>
        WriteCoreAsync(ws, id, TaskCommentAuthorKind.Agent, agentId, draft, commentId, ct, external: true);

    public Task<TaskPost> PostAssignedAsync(string ws, string id, string agentId, string content,
        string commentId, CancellationToken ct, string? boundAssignmentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commentId);
        return WriteCoreAsync(ws, id, TaskCommentAuthorKind.Agent, agentId, new(content), commentId, ct,
            boundAssignmentId: boundAssignmentId);
    }

    public Task<TaskPost> PostInvitedReplyAsync(string ws, string id, string user, string agentId,
        string replyTo, string content, CancellationToken ct, bool fallback = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(replyTo);
        // A tool call, its retry and terminal projection share one durable reply per invitation.
        var key = string.Join('\n', "task-discussion-reply", ws, replyTo, agentId);
        var commentId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        return WriteCoreAsync(ws, id, TaskCommentAuthorKind.Agent, agentId,
            new(content, ReplyTo: replyTo), commentId, ct, invitedBy: user, fallback: fallback);
    }

    private async Task<TaskPost> WriteCoreAsync(string ws, string id, TaskCommentAuthorKind kind,
        string? author, TaskPostDraft draft, string? stableCommentId, CancellationToken ct, string? invitedBy = null,
        bool fallback = false, string? boundAssignmentId = null, bool external = false)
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
        if (stableCommentId == null)
            await RequireTaskAsync(db, ws, id, ct);
        else
        {
            // Recheck the grant inside the transaction. An invitation only permits a reply to that post.
            var allowed = external
                ? await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws && t.TaskId == id, ct)
                : invitedBy == null
                ? await Assigned(db, ws, author!).AnyAsync(t => t.TaskId == id &&
                    (boundAssignmentId == null || t.ActiveAssignmentId == boundAssignmentId), ct)
                : (await ReadInvitationAsync(db, ws, id, draft.ReplyTo!, invitedBy, ct))?.To.Single().Id == author;
            if (!allowed)
                throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。", id);
            var previous = await Posts(db, ws, id, null, stableCommentId).SingleOrDefaultAsync(ct);
            if (previous != null)
            {
                if (previous.AuthorKind != "agent" || previous.AuthorId != author || (!fallback && previous.Content != text) ||
                    previous.ReplyTo != draft.ReplyTo)
                    throw new TaskStoreException(TaskErrorCode.TaskStateConflict, "同一操作的留言内容不一致。", id);
                return previous;
            }
            if (external)
            {
                // Check after replay and inside the write transaction, across all cards for this binding.
                var recent = await db.TaskComments.Where(c => c.WorkspaceId == ws &&
                        c.AuthorKind == TaskCommentAuthorKind.Agent && c.AuthorId == author)
                    .OrderByDescending(c => c.Id).Select(c => c.CreatedAtUtc).Take(5).ToListAsync(ct);
                if (recent.Count == 5 && recent.All(at => at > DateTimeOffset.UtcNow.AddMinutes(-1)))
                    throw new PuddingAgentHub.Contracts.HubException(PuddingAgentHub.Contracts.HubError.RateLimited);
            }
        }
        if (draft.ReplyTo != null && !await db.TaskComments.AnyAsync(c => c.WorkspaceId == ws &&
            c.TaskId == id && c.CommentId == draft.ReplyTo, ct))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "引用的留言不存在，请重新选择。", id);

        var post = new TaskCommentEntity
        {
            CommentId = stableCommentId ?? Guid.NewGuid().ToString("N"), TaskId = id, WorkspaceId = ws,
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
