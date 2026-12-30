using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingAgentHub.Contracts;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingMcpHub;
using PuddingMemoryEngine.Data;
using PuddingPlatform.Data;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.MessageFabric;

public sealed class LocalHubActions(IWorkspaceTaskAdminService board, IDbContextFactory<PlatformDbContext> factory,
    IDbContextFactory<MemoryLibraryDbContext> memory, IOptions<WorkspaceTaskFeatureOptions> features,
    ILocalHubContact contacts, IConversationNotificationStore notifications, AgentMainSessionResolver sessions)
{
    public async Task<object> ExecuteAsync(ExternalAgentBinding binding, HubAction action, CancellationToken ct)
    {
        var ws = binding.WorkspaceId;
        var agent = binding.AgentId;
        if (action is SearchMemory search) return await SearchAsync(binding, search, ct);
        if (!features.Value.Enabled) throw new HubException(HubError.Forbidden);
        var discussion = new TaskDiscussionService(factory);
        try
        {
            switch (action)
            {
                case ListCards list:
                    return await ListAsync(binding, list, ct);
                case GetCard get:
                    var id = await ResolveReadIdAsync(ws, get.TaskId, ct);
                    var card = await CardAsync(id);
                    return new { card.Task, card.Labels, comments = (await discussion.ReadAsync(ws, id, null, ct)).Items };
                case Comment comment:
                    return await PostAsync(comment.TaskId, comment.OperationId, comment.Text, false);
                case SubmitHandoff handoff:
                    if (handoff.Handoff.Schema != "pudding.handoff/1" || string.IsNullOrWhiteSpace(handoff.Handoff.Summary))
                        throw new HubException(HubError.InvalidRequest);
                    var json = JsonSerializer.Serialize(handoff.Handoff, HubWire.Json);
                    return await PostAsync(handoff.TaskId, handoff.OperationId ?? json, json, true);
                case CreateCard create:
                    if (create.AssigneeAgentId != null) await CheckPeerAsync(create.AssigneeAgentId);
                    return (await board.CreateTaskAsync(new()
                    {
                        WorkspaceId = ws, ActorId = agent, Origin = "external.api", Title = create.Title,
                        WorkItemKind = create.Type, Priority = create.Priority, Description = create.Description,
                        PreferredAgentId = create.AssigneeAgentId, AcceptanceCriteria = create.AcceptanceCriteria
                    }, ct)).Task;
                case UpdateCard update:
                    var p = update.Patch;
                    return (await board.UpdateTaskAsync(new()
                    {
                        WorkspaceId = ws, ActorId = agent, TaskId = update.TaskId, ExpectedVersion = update.ExpectedVersion,
                        Title = p.Title, Status = p.Status, Description = p.Description, Priority = p.Priority,
                        DueAtUtc = p.DueAtUtc, LabelNames = p.Tags
                    }, ct)).Task;
                case AssignCard assign:
                    await CheckPeerAsync(assign.AssigneeAgentId);
                    return (await board.ApplyCommandAsync(new() { WorkspaceId = ws, ActorId = agent,
                        Command = "assign", TaskId = assign.TaskId, AgentId = assign.AssigneeAgentId,
                        ExpectedVersion = assign.ExpectedVersion }, ct)).Task;
                case LaunchCard launch:
                    var ready = (await CardAsync(launch.TaskId)).Task;
                    if (ready is not { Status: "Ready", PreferredAgentId: { } recipient })
                        throw new HubException(HubError.InvalidRequest);
                    await CheckPeerAsync(recipient);
                    return (await board.ApplyCommandAsync(new() { WorkspaceId = ws, ActorId = agent,
                        Command = "run_now", TaskId = launch.TaskId, AgentId = recipient,
                        ExpectedVersion = launch.ExpectedVersion ?? ready.Version }, ct)).Task;
                default: throw new HubException(HubError.InvalidRequest);
            }
        }
        catch (TaskStoreException ex)
        {
            throw new HubException(ex.ErrorCode == TaskErrorCode.TaskNotFound
                ? HubError.TaskNotFound : HubError.InvalidRequest);
        }
        catch (ArgumentException) { throw new HubException(HubError.InvalidRequest); }

        async Task CheckPeerAsync(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['/', '\\', ':']) >= 0 ||
                await contacts.DriverAsync(ws, binding.ActorId, id, ct) == null)
                throw new HubException(HubError.Forbidden);
        }

        async Task<TaskAdminGetResult> CardAsync(string id) =>
            await board.GetTaskAsync(ws, id, ct: ct) ?? throw new HubException(HubError.TaskNotFound);

        async Task<TaskPost> PostAsync(string taskId, string operation, string text, bool handoff)
        {
            var card = await CardAsync(taskId);
            var postId = ExternalHubOperation.StableId(binding, JsonSerializer.Serialize(new { taskId, operation, handoff }));
            var post = await discussion.PostExternalAsync(ws, taskId, agent, new(text, Deliverable: handoff), postId, ct);
            // Only an actor-owned main session may see the passive activity. Never wake an agent for a comment.
            if ((card.ActiveAssignment?.AgentId ?? card.Task.PreferredAgentId) is { } target &&
                await sessions.ResolveAsync(ws, binding.ActorId, target, ct) is { } session &&
                (session.PrincipalId ?? session.AgentInstanceId) == target)
                await notifications.AcceptAsync(new(ws, session.SessionId, target, "hub-post-" + postId,
                    $"{binding.DisplayName} 在任务 {taskId} 下提交了{(handoff ? "交接单" : "留言")}。",
                    post.CreatedAtUtc.ToUnixTimeMilliseconds(), binding.ActorId,
                    new Dictionary<string, string> { ["source"] = "local_mcp", ["taskId"] = taskId,
                        ["commentId"] = postId, ["contentOrigin"] = "peer" }, postId, postId), ct);
            return post;
        }
    }

    // Prefixes are for reading only. Resolve against the entire authorized workspace, including closed cards.
    private async Task<string> ResolveReadIdAsync(string workspace, string input, CancellationToken ct)
    {
        var id = input?.Trim();
        if (id?.StartsWith('#') == true) id = id[1..];
        if (id is not { Length: >= 8 and <= 32 } || !id.All(char.IsAsciiHexDigit))
            throw new HubException(HubError.InvalidTaskId);
        id = id.ToLowerInvariant();
        if (id.Length == 32) return id;

        await using var db = await factory.CreateDbContextAsync(ct);
        var matches = await db.WorkspaceTasks
            .Where(t => t.WorkspaceId == workspace && t.TaskId.Length == 32 && t.TaskId.StartsWith(id))
            .Select(t => t.TaskId).Take(2).ToListAsync(ct);
        return matches.Count switch
        {
            0 => throw new HubException(HubError.TaskNotFound),
            1 => matches[0],
            _ => throw new HubException(HubError.AmbiguousTaskId)
        };
    }

    private async Task<object> ListAsync(ExternalAgentBinding binding, ListCards filter, CancellationToken ct)
    {
        if (filter.Limit is < 1 or > 100) throw new HubException(HubError.InvalidRequest);
        await using var db = await factory.CreateDbContextAsync(ct);
        var cards = db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == binding.WorkspaceId);
        if (filter.Status != null)
        {
            var status = TaskWireMaps.StatusFromString(filter.Status);
            cards = cards.Where(t => t.Status == status);
        }
        else
            cards = cards.Where(t => t.Status != WorkspaceTaskStatus.Archived && t.Status != WorkspaceTaskStatus.Closed &&
                t.Status != WorkspaceTaskStatus.Completed && t.Status != WorkspaceTaskStatus.Cancelled &&
                t.Status != WorkspaceTaskStatus.Failed);
        if (filter.AssignedToMe)
            cards = cards.Where(t => (t.ActiveAssignmentId == null && t.PreferredAgentId == binding.AgentId) ||
                db.TaskAssignmentAttempts.Any(a => a.WorkspaceId == binding.WorkspaceId && a.TaskId == t.TaskId &&
                    a.AttemptId == t.ActiveAssignmentId && a.AgentId == binding.AgentId && a.ReleasedAtUtc == null));
        var rows = await cards.OrderBy(t => t.SortOrder).ThenBy(t => t.TaskId).Take(filter.Limit)
            .Select(t => new { t.TaskId, t.Title, t.Status, t.Priority, t.Version, t.PreferredAgentId }).ToArrayAsync(ct);
        return rows.Select(t => new { t.TaskId, t.Title, status = TaskWireMaps.StatusToString(t.Status),
            priority = TaskWireMaps.PriorityToString(t.Priority), t.Version, t.PreferredAgentId });
    }

    private async Task<object> SearchAsync(ExternalAgentBinding b, SearchMemory search, CancellationToken ct)
    {
        var term = search.Query.Trim();
        if (term.Length is 0 or > 256 || search.Limit is < 1 or > 50) throw new HubException(HubError.InvalidRequest);
        await using var db = await memory.CreateDbContextAsync(ct);
        var hits = from chapter in MemoryLibrary.Knowledge(db.Chapters.AsNoTracking())
                   join book in db.Books on chapter.BookId equals book.BookId
                   join library in db.Libraries on book.LibraryId equals library.LibraryId
                   where library.WorkspaceId == b.WorkspaceId && (library.AgentId == null || library.AgentId == b.AgentId)
                      && (chapter.AgentInstanceId == null || chapter.AgentInstanceId == b.AgentId)
                      && book.Status == "active" && chapter.Status == "active"
                      && (chapter.Title.Contains(term) || chapter.Content.Contains(term))
                   orderby chapter.UpdatedAt descending
                   // SQLite translates Substring to substr, so the full chapter never leaves the database.
                   select new { chapter.ChapterId, chapter.Title,
                       Content = chapter.Content.Substring(0, SearchMemory.MaxContentLength) };
        return await hits.Take(search.Limit).ToArrayAsync(ct);
    }
}
