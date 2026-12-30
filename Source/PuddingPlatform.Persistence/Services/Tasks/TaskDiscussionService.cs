using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

public sealed record PeerTaskCard(string TaskId, string Title, string? Description, string? AcceptanceCriteria,
    string Status, string Priority, int Version, string? ProgressSummary, string? BlockerReason, bool ReadOnly,
    long TaskNumber, long? SubtaskNumber, string DisplayKey, string? DefectSeverity,
    bool PeerAccessGranted, [property: JsonIgnore] bool CanManage)
{
    // ReadOnly only describes execution ownership. A grant can coexist with an assignment or board access.
    public string AccessMode => !ReadOnly ? "assignee" : PeerAccessGranted ? "peer_collaborator" :
        CanManage ? "manager" : "read_only";

    [JsonIgnore] public bool CanReadComments => !ReadOnly || PeerAccessGranted || CanManage;
    [JsonIgnore] public bool CanComment { get; init; } = !ReadOnly || PeerAccessGranted;
    [JsonIgnore] public bool CanClaim { get; init; } = !ReadOnly && Status == "Assigned";
    [JsonIgnore] public bool CanSubmitVerification { get; init; }

    // Only task_* operations. The host narrows these using the account and live execution binding.
    public IEnumerable<string> AllowedActions
    {
        get
        {
            yield return "get";
            if (CanReadComments) yield return "comments";
            if (CanComment) yield return "comment";
            if (CanClaim) yield return "claim";
            if (CanSubmitVerification) yield return "submit_verification";
        }
    }
}

public enum PeerTaskError { InvalidId, OutsideTurn, Ambiguous, NotFoundOrNotYours, NotFound, NotYours, Ended, Unassigned }

public sealed class TaskDiscussionService(IDbContextFactory<PlatformDbContext> factory,
    IWorkspaceAgentCatalog? agents = null, ILogger<TaskDiscussionService>? logger = null) : ITaskDiscussion
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private const int PageSize = 50;
    private static readonly WorkspaceTaskStatus[] TerminalStatuses =
        Enum.GetValues<WorkspaceTaskStatus>().Where(TaskStateMachine.IsTerminal).ToArray();

    // Both manage_tasks adapters check workspace board access and supply the caller's trusted identity.
    public async Task<TaskPeerAccess> SetPeerAccessAsync(string workspaceId, string taskId, string agentId,
        string managerId, bool granted, CancellationToken ct, string? worktree = null, string? branch = null)
    {
        if (taskId.Length != 32 || !taskId.All(char.IsAsciiHexDigit) || string.IsNullOrWhiteSpace(agentId) ||
            string.IsNullOrWhiteSpace(managerId))
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请提供完整任务编号和智能体编号。");
        if (worktree != null || branch != null)
        {
            if (!granted || !TaskStageCheckBinding.ValidPath(worktree) || !TaskStageCheckBinding.ValidBranch(branch))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "登记协作时请同时填写工作树绝对路径和有效的分支名。");
            worktree = TaskStageCheckBinding.Normalize(worktree!);
        }
        // Revocation must still work after a peer was disabled or removed.
        if (granted)
        {
            var peer = agents == null ? null : (await agents.FindChatAgentAsync(workspaceId, agentId, ct))?.Identity;
            if (peer is not { Enabled: true, Frozen: false } || !(peer.IsResident || peer.Visible(taskId)))
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid, "请指定当前工作区内可用的智能体。");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var status = await db.WorkspaceTasks.Where(t => t.WorkspaceId == workspaceId && t.TaskId == taskId)
            .Select(t => (WorkspaceTaskStatus?)t.Status).SingleOrDefaultAsync(ct)
            ?? throw new TaskStoreException(TaskErrorCode.TaskNotFound, "找不到此任务。", taskId);
        if (granted && TaskStateMachine.IsTerminal(status))
            throw new TaskStoreException(TaskErrorCode.TaskStateConflict, "任务已结束，无法新增协作者。", taskId);
        var current = await AccessHistory(db, workspaceId, agentId).FirstOrDefaultAsync(e => e.TaskId == taskId, ct);
        if ((current?.Granted ?? false) == granted)
        {
            if (worktree == null) return new(taskId, agentId, granted, false);
            var existing = await TaskStageCheckBinding.ForGrantAsync(db, taskId, current!.Id, ct);
            if (existing?.Branch == branch && TaskStageCheckBinding.SamePath(existing?.Worktree, worktree))
                return new(taskId, agentId, granted, false);
        }
        var access = new TaskPeerAccessEventEntity
        {
            WorkspaceId = workspaceId, TaskId = taskId, AgentId = agentId, ManagerId = managerId,
            Granted = granted, CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.TaskPeerAccessEvents.Add(access);
        await db.SaveChangesAsync(ct);
        if (worktree != null)
        {
            // The grant generation is unique and cannot collide with a formal assignment or delivery.
            var key = TaskStageCheckBinding.GrantKey(access.Id);
            db.TaskExecutionBindings.Add(new()
            {
                TaskId = taskId, AssignmentId = key, DeliveryId = key,
                Branch = branch, Worktree = worktree, BoundAtUtc = access.CreatedAtUtc
            });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(taskId, agentId, granted, true);
    }

    internal static IQueryable<TaskPeerAccessEventEntity> AccessHistory(PlatformDbContext db, string ws, string agentId) =>
        db.TaskPeerAccessEvents.Where(e => e.WorkspaceId == ws && e.AgentId == agentId).OrderByDescending(e => e.Id);

    private static IQueryable<WorkspaceTaskEntity> GrantedCards(PlatformDbContext db, string ws, string agentId)
    {
        var history = AccessHistory(db, ws, agentId);
        return db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws && !TerminalStatuses.Contains(t.Status) &&
            history.Where(e => e.TaskId == t.TaskId).Select(e => e.Granted).FirstOrDefault());
    }

    // Start with the task so an exact ID stays an indexed lookup, even with overlapping access.
    private static IQueryable<WorkspaceTaskEntity> PeerCards(PlatformDbContext db, string ws, string agentId,
        string? boundAssignmentId, bool includePreferred)
    {
        var assigned = Assigned(db, ws, agentId);
        if (boundAssignmentId != null)
            return assigned.Where(t => t.ActiveAssignmentId == boundAssignmentId);

        var granted = GrantedCards(db, ws, agentId);
        return db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws && (
            assigned.Any(a => a.TaskId == t.TaskId) ||
            (includePreferred && t.Status == WorkspaceTaskStatus.Ready && t.ActiveAssignmentId == null &&
                t.PreferredAgentId == agentId) ||
            granted.Any(g => g.TaskId == t.TaskId)));
    }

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
            Content = $"用户{user}在《{row.Title}》给你发送了一条消息。请用 manage_tasks(action=comments, task_id={taskId}) 阅读，" +
                      $"用 manage_tasks(action=comment, task_id={taskId}, reply_to={commentId}, content=答复) 在原任务下回复。" +
                      "\n用户消息原文是：\n\n" + row.Content,
            Metadata = new Dictionary<string, string>
            {
                ["source"] = "task_discussion", ["message_type"] = "task_discussion",
                ["taskId"] = taskId, ["commentId"] = commentId,
            },
        };
    }

    // A preferred agent or a historical attempt is not an active assignment.
    internal static IQueryable<WorkspaceTaskEntity> Assigned(PlatformDbContext db, string ws, string agentId) =>
        from t in db.WorkspaceTasks.AsNoTracking()
        join a in db.TaskAssignmentAttempts on t.ActiveAssignmentId equals a.AttemptId
        where t.WorkspaceId == ws && a.WorkspaceId == ws && a.TaskId == t.TaskId &&
              a.AgentId == agentId && a.ReleasedAtUtc == null &&
              (a.Status == AssignmentAttemptStatus.Assigned || a.Status == AssignmentAttemptStatus.InProgress) &&
              (t.Status == WorkspaceTaskStatus.Assigned || t.Status == WorkspaceTaskStatus.InProgress ||
               t.Status == WorkspaceTaskStatus.Blocked)
        select t;

    public async Task<string> ResolveAssignedKeyAsync(string ws, TaskDisplayKey key, string agentId,
        string? boundTaskId, string? boundAssignmentId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var assigned = Assigned(db, ws, agentId);
        if (boundTaskId != null) assigned = assigned.Where(t => t.TaskId == boundTaskId);
        if (boundAssignmentId != null) assigned = assigned.Where(t => t.ActiveAssignmentId == boundAssignmentId);
        return await TaskDisplayLookup.ResolveAsync(assigned, key, ct);
    }

    public async Task<(PeerTaskCard? Card, PeerTaskError? Error)> GetPeerCardAsync(
        string ws, string id, string agentId, string? boundTaskId, CancellationToken ct, string? boundAssignmentId = null,
        bool canReadBoard = false)
    {
        // Preserve the existing hex prefix path, including numeric prefixes. Use # to force
        // a display number when it would otherwise be a valid prefix.
        if (id.Length is < 8 or > 32 || !id.All(char.IsAsciiHexDigit))
        {
            if (TaskDisplayKey.Parse(id) is not { } key) return (null, PeerTaskError.InvalidId);
            await using var lookup = await factory.CreateDbContextAsync(ct);
            var visible = canReadBoard && boundTaskId == null && boundAssignmentId == null
                ? lookup.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws)
                : PeerCards(lookup, ws, agentId, boundAssignmentId, includePreferred: true);
            if (boundTaskId != null) visible = visible.Where(t => t.TaskId == boundTaskId);
            id = await TaskDisplayLookup.ResolveAsync(visible, key, ct);
            if (id.Length != 32 || !id.All(char.IsAsciiHexDigit)) return (null, PeerTaskError.InvalidId);
        }
        id = id.ToLowerInvariant();
        if (boundTaskId != null)
        {
            if (boundTaskId.Length != 32 || !boundTaskId.StartsWith(id, StringComparison.Ordinal))
                return (null, PeerTaskError.OutsideTurn);
            id = boundTaskId;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        // Resolve only within this turn's readable set. A hidden collision must not change the result.
        var assigned = Assigned(db, ws, agentId);
        var granted = GrantedCards(db, ws, agentId);
        var canManage = canReadBoard && boundTaskId == null && boundAssignmentId == null;
        // Only exact, unbound lookups can use workspace board access. Prefixes stay personal.
        var readable = canManage && id.Length == 32
            ? db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws)
            : PeerCards(db, ws, agentId, boundAssignmentId, includePreferred: true);
        var matches = id.Length == 32
            ? readable.Where(t => t.TaskId == id)
            : readable.Where(t => t.TaskId.Length == 32 && t.TaskId.StartsWith(id));
        var cards = await matches.Take(2).Select(t => new PeerTaskCard(t.TaskId, t.Title,
            t.Description, t.AcceptanceCriteria, TaskWireMaps.StatusToString(t.Status),
            TaskWireMaps.PriorityToString(t.Priority), t.Version, t.ProgressSummary, t.BlockerReason,
            !assigned.Any(a => a.TaskId == t.TaskId), t.TaskNumber, t.SubtaskNumber, t.DisplayKey, t.DefectSeverity,
            granted.Any(g => g.TaskId == t.TaskId), canManage)).ToListAsync(ct);
        if (cards.Count == 1) return (cards[0], null);
        if (cards.Count > 1) return (null, PeerTaskError.Ambiguous);

        // Only a host-issued binding establishes prior knowledge of an arbitrary ID. Unbound
        // callers get the same miss for absent and private cards, even with an exact key.
        if (id.Length < 32) return (null, PeerTaskError.NotFoundOrNotYours);
        var known = db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws);
        if (boundTaskId == null)
            known = known.Where(t => t.PreferredAgentId == agentId && t.ActiveAssignmentId == null);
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

    public async Task<TaskPost> PostScopedAsync(string workspaceId, string taskId, string agentId,
        TaskPostDraft draft, ActiveTaskRuntimeContext? active, CancellationToken ct)
    {
        if (active != null && (active.WorkspaceId != workspaceId || active.AgentId != agentId ||
            string.IsNullOrWhiteSpace(active.AssignmentId)))
            throw new TaskStoreException(TaskErrorCode.CapabilityMissing, "请核对本轮任务指派。", taskId);
        if (TaskDisplayKey.Parse(taskId) is { } key)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var visible = PeerCards(db, workspaceId, agentId, active?.AssignmentId, includePreferred: false);
            if (active != null) visible = visible.Where(t => t.TaskId == active.TaskId);
            taskId = await TaskDisplayLookup.ResolveAsync(visible, key, ct);
        }
        if (active != null && taskId != active.TaskId)
            throw new TaskStoreException(TaskErrorCode.TaskNotFound, "只能在本轮指派的任务上留言。", taskId);
        return await WriteCoreAsync(workspaceId, taskId, TaskCommentAuthorKind.Agent, agentId,
            draft with { Mention = null }, Guid.NewGuid().ToString("N"), ct, boundAssignmentId: active?.AssignmentId);
    }

    public Task<TaskPost> WriteAsync(string ws, string id, TaskCommentAuthorKind kind,
        string? author, TaskPostDraft draft, CancellationToken ct) =>
        WriteCoreAsync(ws, id, kind, author, draft, null, ct);

    internal Task<TaskPost> PostExternalAsync(string ws, string id, string agentId, TaskPostDraft draft,
        string commentId, CancellationToken ct) =>
        WriteCoreAsync(ws, id, TaskCommentAuthorKind.Agent, agentId, draft, commentId, ct, external: true);

    public Task<TaskPost> PostPeerAsync(string ws, string id, string agentId, string content,
        string commentId, CancellationToken ct, string? boundAssignmentId = null, bool deliverable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commentId);
        return WriteCoreAsync(ws, id, TaskCommentAuthorKind.Agent, agentId, new(content, Deliverable: deliverable), commentId, ct,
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
        // Preserve Markdown indentation and trailing hard breaks for the invited agent.
        var text = kind == TaskCommentAuthorKind.User && draft.Mention != null
            ? draft.Content : draft.Content.Trim();
        var size = draft.File?.Length ?? 0;
        var name = draft.FileName?.Trim();
        if ((string.IsNullOrWhiteSpace(text) && size == 0) || text.Length > 32000 || size > MaxBytes ||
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
                ? await PeerCards(db, ws, author!, boundAssignmentId, includePreferred: false).AnyAsync(t => t.TaskId == id, ct)
                : (await ReadInvitationAsync(db, ws, id, draft.ReplyTo!, invitedBy, ct))?.To.Single().Id == author;
            // A deliverable advances the revision. Discussion access alone must never
            // invalidate another assignee's delivery or an in-flight formal gate.
            if (allowed && draft.Deliverable && !external)
            {
                var assigned = Assigned(db, ws, author!);
                // 正式派单回合由宿主绑定指派，认领后即可交付。普通协作仍必须有有效登记。
                allowed = boundAssignmentId != null
                    ? await assigned.AnyAsync(t => t.TaskId == id && t.ActiveAssignmentId == boundAssignmentId &&
                        t.Status == WorkspaceTaskStatus.InProgress && db.TaskAssignmentAttempts.Any(a =>
                            a.AttemptId == boundAssignmentId && a.Status == AssignmentAttemptStatus.InProgress), ct)
                    : await AccessHistory(db, ws, author!).Where(e => e.TaskId == id)
                        .Select(e => e.Granted).FirstOrDefaultAsync(ct) &&
                      await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws && t.TaskId == id &&
                          (t.ActiveAssignmentId == null || assigned.Any(a => a.TaskId == id)), ct);
            }
            if (!allowed)
                throw new TaskStoreException(TaskErrorCode.TaskNotFound,
                    "未找到任务或无权留言，请核对任务编号、当前指派或协作登记。", id);
            var previous = await Posts(db, ws, id, null, stableCommentId).SingleOrDefaultAsync(ct);
            if (previous != null)
            {
                if (previous.AuthorKind != "agent" || previous.AuthorId != author || (!fallback && previous.Content != text) ||
                    previous.ReplyTo != draft.ReplyTo || previous.Deliverable != draft.Deliverable)
                    throw new TaskStoreException(TaskErrorCode.TaskStateConflict, "同一操作的留言内容不一致。", id);
                return previous;
            }
            if (draft.Deliverable && !external &&
                await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws && t.TaskId == id && t.CurrentGateRunId != null, ct))
                throw new TaskStoreException(TaskErrorCode.TaskStateConflict, "任务正在验收，请等待结果再交付。", id);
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
        if (draft.Deliverable)
            await DomainEventOutboxWriter.DeliverablePostedAsync(db, post, ct);
        await tx.CommitAsync(ct);
        if (draft.Deliverable && TaskDeliveryReceipt.Parse(text).Missing is { Length: > 0 } missing)
            logger?.LogInformation("交付留言 {CommentId} 的回执缺少或无法识别 {Fields}，已保留交付。", post.CommentId, string.Join(", ", missing));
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
