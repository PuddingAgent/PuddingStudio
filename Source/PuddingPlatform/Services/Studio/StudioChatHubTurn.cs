using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingHubShim;
using PuddingPlatform.Data;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.ReleaseCenter;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.AgentTools;

namespace PuddingHost.Services;

/// <summary>Runtime or per-turn budget configuration for Studio CLI Hub turns.</summary>
public sealed record StudioHubBudgetOptions(
    int MessageBudget = StudioHubBudgetOptions.DefaultMessageBudget,
    int HopBudget = StudioHubBudgetOptions.DefaultHopBudget,
    int ManagerMessageBudget = StudioHubBudgetOptions.DefaultManagerMessageBudget)
{
    public const string SectionPath = "Pudding:StudioHub";
    public const int DefaultMessageBudget = 1;
    public const int DefaultHopBudget = 2;
    public const int DefaultManagerMessageBudget = 16;
    public const int MaxMessageBudget = 32;
    public const int MaxHopBudget = 16;

    public static StudioHubBudgetOptions Default { get; } = new();

    public StudioHubBudgetOptions Normalized()
    {
        var ordinary = Math.Clamp(MessageBudget, 0, MaxMessageBudget);
        return new(ordinary, Math.Clamp(HopBudget, 0, MaxHopBudget),
            Math.Clamp(ManagerMessageBudget, ordinary, MaxMessageBudget));
    }
}

/// <summary>Adapts an accepted chat, delegation or task discussion to the scoped Hub and delivery journal.</summary>
internal sealed partial class StudioChatHubTurn(BridgeTurn turn, PuddingDataPaths paths, IServiceScopeFactory scopes,
    StudioCliPeerMailbox mailbox, ExecutionLease lease, HubPairRateLimit rate, StudioHubBudgetOptions? budget = null)
{
    private const int MaxTaskCommentsPerTurn = 5;
    private const int MaxTaskCommentChars = 16000;
    private readonly HashSet<(string TaskId, string OperationId)> postedComments = [];

    public async Task<CliTurnMount> OpenAsync(string role, DateTimeOffset deadline, CancellationToken ct,
        string? model = null, string? peerDirectory = null, StudioHubBudgetOptions? budgetOverride = null,
        string? mainProjectDirectory = null, bool allowManageTasks = false, bool allowManageAgents = false)
    {
        var session = turn.Session;
        var who = new HubPrincipal(session.WorkspaceId, session.ActorId ?? throw new UnauthorizedAccessException(), session.AgentId);
        var delegated = turn.Origin is BridgeOrigin.AgentDelegation;
        var discussion = turn.Origin is BridgeOrigin.TaskDiscussion;
        var assignment = turn.Origin is BridgeOrigin.TaskAssignment;
        string directory;
        StudioChatHistory? history = null;
        string? previous = null;
        if ((delegated || discussion || assignment) && mainProjectDirectory == null)
            directory = peerDirectory ?? throw new UnauthorizedAccessException();
        else if (turn.Origin is BridgeOrigin.UserChat && peerDirectory == null)
        {
            history = new StudioChatHistory(turn, scopes);
            if (mainProjectDirectory != null)
                directory = mainProjectDirectory;
            else
            {
                var key = ExternalToolRuntimeBridge.Key(JsonSerializer.Serialize(new { who, session.SessionId }))[..32];
                directory = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-main-work", key)).FullName;
            }
        }
        else throw new UnauthorizedAccessException();
        var roster = await mailbox.ReadAsync(true, ct, includeReplies: history != null);
        if (history != null) previous = await history.PreviousAsync(ct);
        var peers = roster.Contacts.Select(p => new HubPeer(who with { AgentId = p.Id }, p.Name, "", p.Driver, true)).ToArray();
        var effectiveBudget = (budgetOverride ?? budget ?? StudioHubBudgetOptions.Default).Normalized();
        var hops = turn.Origin switch
        {
            BridgeOrigin.TaskDiscussion or BridgeOrigin.TaskAssignment => 0,
            BridgeOrigin.AgentDelegation => Math.Min(mailbox.RemainingHops, effectiveBudget.HopBudget),
            _ => Math.Min(1, effectiveBudget.HopBudget)
        };
        var permissions = HubPermissions.Discover | HubPermissions.ReadInbox;
        if (hops > 0) permissions |= HubPermissions.Send;
        if (delegated || discussion || assignment || allowManageTasks || allowManageAgents)
        {
            await using var services = scopes.CreateAsyncScope();
            var enabled = services.ServiceProvider.GetRequiredService<IOptions<WorkspaceTaskFeatureOptions>>().Value.Enabled;
            if (discussion || assignment)
            {
                if (!enabled || string.IsNullOrWhiteSpace(turn.TaskId)) throw new UnauthorizedAccessException();
                permissions = discussion ? HubPermissions.TaskDiscussion : HubPermissions.AssignedTasks;
            }
            else if (enabled)
            {
                if (delegated) permissions |= HubPermissions.AssignedTasks;
                if (mailbox.CanCollaborate && (delegated || allowManageTasks)) permissions |= HubPermissions.ManageTasks;
                if (allowManageAgents && turn.Origin is BridgeOrigin.UserChat) permissions |= HubPermissions.ManageAgents;
            }
        }
        var manager = permissions.HasFlag(HubPermissions.ManageAgents);
        var mainCollaboration = turn.Origin is BridgeOrigin.UserChat && mailbox.CanCollaborate;
        var messageBudget = hops == 0 ? 0 : mainCollaboration ? effectiveBudget.ManagerMessageBudget : effectiveBudget.MessageBudget;
        var scope = new HubScope(who, session.SessionId, turn.TurnId, 1, HubMode.Standalone, role, directory,
            permissions, peers.Select(p => p.Identity.AgentId).ToArray(), deadline, hops, messageBudget, turn.TaskId);
        var gateway = new HubGateway(peers.Append(new HubPeer(who, role, role, session.ProviderId, true)), sharedRate: rate);
        using var activityScope = scopes.CreateScope();
        var tracker = activityScope.ServiceProvider.GetRequiredService<HubPeerActivity>();
        var board = activityScope.ServiceProvider.GetRequiredService<HubAnnouncementBoard>();
        var watches = activityScope.ServiceProvider.GetRequiredService<HubEventSubscriptions>();
        var opened = gateway.OpenTurn(scope, cancellation: ct);
        HubPeerActivity.PeerActivityLease activity;
        var adapter = new HubCommandAdapter(opened.Endpoint);
        async Task<JsonElement> Invoke(string command, JsonElement args, CancellationToken token)
        {
            // Even a rejected diagnostic read must not append a journal event via AuditAsync.
            if (command == "task_read_diagnostics")
                return await TaskAssignmentDiagnostics.InvokeAsync(turn, opened.Endpoint, mailbox, scopes, lease, args, token);

            // Every call must still own the executing turn. Record the method only, never its arguments.
            await AuditAsync(command, "requested", token);
            try
            {
                activity.CheckRead(command);
                var now = await mailbox.ReadAsync(true, token, includeReplies: false,
                    requireManageAgents: command == "manage_agents");
                if (mainCollaboration && !mailbox.CanCollaborate)
                    opened.RestrictMessageBudget(effectiveBudget.MessageBudget);
                foreach (var peer in peers)
                    if (!now.Contacts.Any(p => p.Id == peer.Identity.AgentId && p.Driver == peer.Source)) gateway.Revoke(peer.Identity);
                if (command is "ask_user_question" or "hub_send_message" or "task_claim" or
                    "task_comment" or "task_submit_verification" or "publish_artifact" or "manage_tasks" or "manage_agents")
                    activity.ResumeWork();
                if (command == "ask_user_question")
                {
                    var current = opened.Endpoint.WhoAmI();
                    var form = args.Deserialize<AskUserQuestionArgs>(HubWire.Json) ?? throw new HubException(HubError.InvalidRequest);
                    await using var services = scopes.CreateAsyncScope();
                    var dispatcher = services.ServiceProvider.GetRequiredService<IAgentUserQuestionDispatcher>();
                    try
                    {
                        var dispatched = await dispatcher.AskAsync(new(who.WorkspaceId, who.AgentId,
                            current.SessionId, who.ActorId, "cli", turn.TaskId), form, token);
                        return JsonSerializer.SerializeToElement(dispatched, HubWire.Json);
                    }
                    catch (ArgumentException) { throw new HubException(HubError.InvalidRequest); }
                }
                if (discussion && command != "manage_tasks") throw new HubException(HubError.Forbidden);
                if (assignment && command is not ("task_get" or "task_comments" or "task_claim" or "task_comment" or "task_submit_verification" or "publish_artifact" or "manage_tasks"))
                    throw new HubException(HubError.Forbidden);
                if (command is "hub_peek_peer" or "hub_steer_peer")
                    return await InvokePeerAsync(opened.Endpoint, activity, command, args, token);
                if (command is "task_get" or "task_comments" or "task_claim" or "task_comment" or "task_submit_verification" or "publish_artifact" or "manage_tasks" or "manage_agents")
                    return await InvokeTaskAsync(opened.Endpoint.WhoAmI(), command, args, token);
                if (command is "hub_list_peers" or "hub_set_wait" or "hub_board_get" or "hub_board_put"
                    or "hub_subscribe" or "hub_unsubscribe" or "hub_list_subscriptions")
                {
                    // Discover and turn liveness stay in the gateway. Fleet visibility never grants Send.
                    var visible = adapter.Invoke("hub_list_peers", "{}").Deserialize<HubPeer[]>(HubWire.Json)!;
                    if (command is not ("hub_list_peers" or "hub_set_wait"))
                        return await CoordinateAsync(who, command, args, visible, activity, board, watches, token);
                    if (command == "hub_set_wait")
                    {
                        var wait = args.Deserialize<WaitRequest>(TaskJson);
                        if (wait == null || wait.ClearWait == (wait.WaitingFor != null))
                            throw new HubException(HubError.InvalidRequest);
                        return await ListPeersAsync(who, visible, manager, new(), activity, token, wait);
                    }
                    return await ListPeersAsync(who, visible, manager,
                        args.Deserialize<PeerRequest>(TaskJson) ?? throw new HubException(HubError.InvalidRequest), activity, token);
                }
                var result = adapter.Invoke(command, args.GetRawText());
                if (command == "hub_send_message")
                {
                    var send = args.Deserialize<HubSendRequest>(HubWire.Json)!;
                    var messageId = await mailbox.SendAsync(send.To, send.Text, send.OperationId, token);
                    result = JsonSerializer.SerializeToElement(new { messageId,
                        recipient = send.To, status = "accepted" });
                }
                else if (command == "hub_read_inbox")
                {
                    var limit = args.TryGetProperty("limit", out var n) ? n.GetInt32() : 50;
                    var inbox = await mailbox.InboxAsync(now.Contacts.Where(p => scope.PeerIds.Contains(p.Id)).ToArray(), limit, token);
                    result = JsonSerializer.SerializeToElement(inbox, HubWire.Json);
                }
                else if (command != "hub_whoami") throw new HubException(HubError.InvalidRequest);
                return result;
            }
            catch (Exception ex) when (ex is HubException or UnauthorizedAccessException)
            {
                if (ex is UnauthorizedAccessException or HubException { Code: HubError.Forbidden } &&
                    IsComment(command, args))
                {
                    await AuditAsync(command, nameof(HubError.TaskCommentDenied), token);
                    throw new HubException(HubError.TaskCommentDenied);
                }
                await AuditAsync(command, ex is HubException h ? h.Code.ToString() : "Forbidden", token);
                // Only explain a delegated roster miss. Keep self-send, revocation and permission denials opaque.
                if (delegated && command == "hub_send_message" && ex is HubException { Code: HubError.Forbidden } &&
                    permissions.HasFlag(HubPermissions.Send) && args.GetProperty("to").GetString() is { } target &&
                    target != who.AgentId && !scope.PeerIds.Contains(target))
                    throw new HubException(HubError.Forbidden) { TurnPeerIds = opened.Endpoint.WhoAmI().PeerIds };
                throw;
            }
        }

        var clients = new CliTurnClients();
        // Only a resident main chat may receive suggestions. Temporary peer/task sessions are separate audiences.
        HubSteeringInbox.Channel? channel = null;
        async Task<InterjectionBatch?> Pending(CancellationToken token, bool reverse)
        {
            if (channel?.NeedsRead != true) return null;
            try
            {
                // Hub calls have already revoked stale contacts. Reverse tools can run concurrently
                // and must revalidate without mutating the Hub's current permission snapshot.
                var visible = opened.Endpoint.ListPeers().Select(p => p.Identity.AgentId);
                if (reverse)
                {
                    var fresh = await mailbox.ReadMainContactsAsync(token);
                    visible = visible.Intersect(fresh.Contacts.Select(p => p.Id));
                }
                return await channel.TakeAsync(visible.ToArray(), token);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or HubException or IOException or JsonException)
            {
                // An unavailable optional inbox must not turn an already executed tool into a failure.
                return null;
            }
        }
        InterjectionBatch? initial;
        try
        {
            if (history != null) channel = activityScope.ServiceProvider.GetRequiredService<HubSteeringInbox>().Open(scope);
            initial = channel == null ? null : await channel.TakeAsync(scope.PeerIds, ct);
            activity = tracker.Open(who);
        }
        catch { channel?.Dispose(); opened.Dispose(); throw; }
        var server = new HubTurnPipe(Invoke, clients.Allows, ct, channel == null ? null : token => Pending(token, false));
        var context = new CliSessionContext(new CliSessionRunner(Path.Combine(paths.RuntimeRoot, "cli-session-bindings")),
            scope, history == null ? (_, _) => throw new UnauthorizedAccessException() : history.ReadAsync,
            Model: model, InboxSummary: roster.Replies.LastOrDefault() is { } r ? r.From + "：" + r.Text : null,
            PreviousPublicTurnId: previous, ReadPreviousPeerReply: delegated ? mailbox.ReadPreviousPeerReplyAsync : null,
            OriginalPeerRequest: mailbox.OriginalPeerRequest, PendingInterjections: initial,
            TakePending: channel == null ? null : token => Pending(token, true));
        return new(context, server.Name, clients, new MountedEndpoint(server, opened, activity, watches, channel));
    }

    private sealed record PeerRequest(string Detail = "peers", string? TaskId = null);
    private sealed record WaitRequest(string? WaitingFor = null, bool ClearWait = false);

    // Keep the original six camelCase properties, including identity's nested keys.
    private sealed record PeerView(JsonElement Identity, [property: JsonPropertyName("displayName")] string DisplayName,
        string Role, string Source, bool Online, [property: JsonPropertyName("peerScope")] string PeerScope,
        string? Lifecycle, string? Status, string? BoundTaskId, string? ActiveTaskId, string? Worktree,
        string? Branch, string[]? WriteScopes, string? RoleTag, string? ModelId,
        FleetQuotaHealth? QuotaHealth, FleetSpendSummary? TodaySpend)
    {
        public string? Activity { get; init; }
        public string? WaitingFor { get; init; }
        public int? WaitSeconds { get; init; }
        public bool? WaitingForYou { get; init; }
        public bool? WaitCycle { get; init; }
        public bool? SubscribedForYou { get; init; }
        public int? PollCount { get; init; }
        public int? RetryAfterSeconds { get; init; }
        public string? CoordinationHint { get; init; }
    }

    private async Task<JsonElement> ListPeersAsync(HubPrincipal who, HubPeer[] contacts, bool manager,
        PeerRequest request, HubPeerActivity.PeerActivityLease activity, CancellationToken ct, WaitRequest? wait = null)
    {
        if (request.Detail == "fleet" && !manager) throw new HubException(HubError.Forbidden);
        if (request.Detail is not ("peers" or "fleet") || request.TaskId is { } id &&
            (request.Detail != "fleet" || id.Length > 64 || string.IsNullOrWhiteSpace(id)))
            throw new HubException(HubError.InvalidRequest);

        await using var services = scopes.CreateAsyncScope();
        var reader = services.ServiceProvider.GetRequiredService<IFleetStatusReader>();
        var ids = contacts.Select(p => p.Identity.AgentId).ToHashSet(StringComparer.Ordinal);
        var snapshot = await reader.ReadWorkspaceAsync(new(who.WorkspaceId, who.AgentId, who.ActorId,
            manager, request.TaskId, manager ? null : ids), ct);
        if (request.Detail == "fleet" && snapshot.Telemetry == null) throw new HubException(HubError.Forbidden);

        var byId = snapshot.Agents.ToDictionary(a => a.AgentId, StringComparer.Ordinal);
        var roster = contacts.ToList();
        if (manager && snapshot.Telemetry != null)
            foreach (var a in snapshot.Agents.Where(a => a.Lifecycle == "TaskBound" && !ids.Contains(a.AgentId)))
                roster.Add(new HubPeer(who with { AgentId = a.AgentId }, a.DisplayName,
                    a.RoleTag ?? "", a.Driver, a.Online));

        var signals = activity.Observe(roster.ToDictionary(p => p.Identity.AgentId,
            p => byId.GetValueOrDefault(p.Identity.AgentId)?.Status, StringComparer.Ordinal),
            wait?.WaitingFor, wait?.ClearWait ?? false);
        if (wait != null)
        {
            if (wait.WaitingFor is not { } target)
                return JsonSerializer.SerializeToElement(new { registered = false }, TaskJson);
            var signal = signals[target];
            var status = byId.GetValueOrDefault(target)?.Status;
            return JsonSerializer.SerializeToElement(new { registered = status == "busy", status,
                signal.WaitCycle, signal.CoordinationHint }, TaskJson);
        }
        var subscribed = (await services.ServiceProvider.GetRequiredService<HubEventSubscriptions>().PendingAsync(ct))
            .Where(s => s.Owner.Who.WorkspaceId == who.WorkspaceId && s.Owner.Who.ActorId == who.ActorId &&
                s.PeerId == who.AgentId).Select(s => s.Owner.Who.AgentId).ToHashSet(StringComparer.Ordinal);
        var peers = roster.Select(p =>
        {
            var signal = signals[p.Identity.AgentId];
            var watching = subscribed.Contains(p.Identity.AgentId);
            var polls = signal.CoordinationHint != null ? activity.PeerPolls : 0;
            return View(p, byId.GetValueOrDefault(p.Identity.AgentId)) with
            {
                Activity = watching && signal.Activity == "idle" ? "subscribed" : signal.Activity,
                SubscribedForYou = watching ? true : null,
                PollCount = polls >= 3 ? polls : null,
                RetryAfterSeconds = polls >= 5 ? HubPeerActivity.PeerActivityLease.CooldownSeconds : null,
                WaitingFor = signal.WaitingFor, WaitSeconds = signal.WaitSeconds,
                WaitingForYou = signal.WaitingForYou ? true : null, WaitCycle = signal.WaitCycle ? true : null,
                CoordinationHint = signal.CoordinationHint
            };
        }).ToArray();

        return request.Detail == "fleet"
            ? JsonSerializer.SerializeToElement(new { peers, snapshot.Telemetry }, TaskJson)
            : JsonSerializer.SerializeToElement(peers, TaskJson);

        static PeerView View(HubPeer p, FleetAgentStatus? a) =>
            new(JsonSerializer.SerializeToElement(p.Identity, HubWire.Json), p.DisplayName, p.Role, p.Source, p.Online,
                p.PeerScope, a?.Lifecycle, a?.Status, a?.BoundTaskId, a?.ActiveTaskId, a?.Worktree, a?.Branch,
                a?.WriteScopes, a?.RoleTag, a?.ModelId, a?.QuotaHealth, a?.TodaySpend);
    }

    private sealed record ClaimRequest(string TaskId, int ExpectedVersion, string? Worktree = null, string? Branch = null);
    private sealed record CardRequest(string TaskId, long? Before = null);
    private sealed record CommentRequest(string TaskId, string OperationId, string Content, bool Deliverable = false, string[]? Images = null);
    private bool SupportsTaskImages => turn.Session.ProviderId.StartsWith("cli:", StringComparison.Ordinal) &&
        CliImagePolicy.Supports(turn.Session.ProviderId[4..]);

    private sealed record ScopedImageRequest(string Action, string TaskId, string ArtifactId);
    private sealed record ScopedCommentRequest(string Action, string TaskId, string Content, bool Deliverable = false, string[]? Images = null);

    private static bool IsComment(string method, JsonElement args) => method == "task_comment" || method == "manage_tasks" &&
        (args.TryGetProperty("action", out var action) || args.TryGetProperty("command", out action)) &&
        action.ValueKind == JsonValueKind.String && string.Equals(action.GetString()?.Trim(), "comment", StringComparison.OrdinalIgnoreCase);

    private sealed record SubmitVerificationRequest(string TaskId, int ExpectedVersion, string ResultSummary,
        string DeliverableId, string[]? Artifacts = null);

    // Match the API agent's manage_tasks field names while keeping strict Hub validation.
    private static readonly JsonSerializerOptions TaskJson = new(HubWire.Json)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonSerializerOptions TaskResultJson = ManageTasksActionExecutor.ResultOptions(TaskJson);
    private sealed record DiscussionRequest(string Action, string TaskId, string? ReplyTo = null,
        string? Content = null, long? Before = null, string[]? Images = null, string? ArtifactId = null);

    private async Task<JsonElement> InvokeDiscussionAsync(IServiceProvider services, TaskDiscussionService board, HubScope scope,
        JsonElement args, CancellationToken ct)
    {
        if (scope.Permissions != HubPermissions.TaskDiscussion || turn.Origin is not BridgeOrigin.TaskDiscussion invite ||
            scope.TaskId is not { } taskId)
            throw new HubException(HubError.Forbidden);
        var request = args.Deserialize<DiscussionRequest>(TaskJson)!;
        if (request.TaskId != taskId)
            throw new HubException(request.Action == "comment" ? HubError.TaskOutsideTurn : HubError.Forbidden);
        var who = scope.Principal;
        if (request is { Action: "comments" or "read_image", ReplyTo: null, Content: null, Before: null or > 0, Images: null })
        {
            var page = await board.ReadInvitedAsync(who.WorkspaceId, taskId, who.ActorId, who.AgentId,
                invite.CommentId, request.Before, ct);
            // An invite authorizes only its discussion page, never the task body or other cards.
            var image = request.Action == "read_image" ? TaskImageRequest.From(taskId, request.ArtifactId) : null;
            return await StudioTaskImages.AttachAsync(services, who.WorkspaceId,
                JsonSerializer.SerializeToElement((object?)image ?? page, TaskJson), null, page, ct,
                SupportsTaskImages, artifactId: image?.ArtifactId);
        }
        if (request is not { Action: "comment", Before: null, Content: { Length: <= 32000 } } ||
            string.IsNullOrWhiteSpace(request.Content))
            throw new HubException(HubError.InvalidRequest);
        if (request.ReplyTo != invite.CommentId) throw new HubException(HubError.Forbidden);
        if (request.Images is { Length: > 0 })
        {
            await board.ReadInvitedAsync(who.WorkspaceId, taskId, who.ActorId, who.AgentId, invite.CommentId, null, ct);
            request = request with { Content = await services.GetRequiredService<ITaskImages>().EmbedAsync(
                who.WorkspaceId, scope.WorkingDirectory, request.Content, request.Images, ct) };
        }
        var post = await board.PostInvitedReplyAsync(who.WorkspaceId, taskId, who.ActorId, who.AgentId,
            invite.CommentId, request.Content, ct);
        return JsonSerializer.SerializeToElement(post, TaskJson);
    }

    private async Task<JsonElement> InvokeManageAgentsAsync(IServiceProvider services, HubScope scope,
        JsonElement args, CancellationToken ct)
    {
        if (turn.Origin is not BridgeOrigin.UserChat || !scope.Permissions.HasFlag(HubPermissions.ManageAgents) ||
            !services.GetRequiredService<IOptions<WorkspaceTaskFeatureOptions>>().Value.Enabled)
            throw new HubException(HubError.Forbidden);
        var request = args.Deserialize<ManageAgentsArgs>(TaskJson) ?? throw new HubException(HubError.InvalidRequest);
        var executor = new ManageAgentsActionExecutor(services.GetRequiredService<ITaskCrewAgentService>(),
            services.GetService<IFleetTelemetryProvider>());
        var who = scope.Principal;
        try
        {
            var result = await executor.ExecuteAsync(request, who.WorkspaceId, who.AgentId, ct, who.ActorId);
            return request.Action == "batch_spawn" ? BuiltInCrewTools.SpawnNotice(result) : result;
        }
        catch (CrewException ex)
        {
            throw new HubException(ex.Code switch
            {
                CrewError.Forbidden => HubError.Forbidden,
                CrewError.TaskNotFound => HubError.TaskNotFound,
                CrewError.TaskEnded => HubError.TaskEnded,
                CrewError.OperationConflict => HubError.OperationConflict,
                _ => HubError.InvalidRequest
            });
        }
    }

    private async Task<JsonElement> InvokeManageTasksAsync(IServiceProvider services, HubScope scope,
        JsonElement args, bool isComment, CancellationToken ct)
    {
        if (!mailbox.CanCollaborate || !scope.Permissions.HasFlag(HubPermissions.ManageTasks) ||
            !services.GetRequiredService<IOptions<WorkspaceTaskFeatureOptions>>().Value.Enabled)
            throw new HubException(HubError.Forbidden);
        if (args.TryGetProperty("workspace_id", out _) || args.TryGetProperty("workspaceId", out _) ||
            args.TryGetProperty("actor_id", out _) || args.TryGetProperty("actorId", out _))
            throw new HubException(isComment ? HubError.InvalidRequest : HubError.Forbidden);

        var request = args.Deserialize<ManageTasksArgs>(TaskJson)!;
        var who = scope.Principal;
        // Delete returns false for both missing and protected cards. Check references before any
        // writes so a foreign dependency cannot leave behind a partially applied update either.
        async Task ValidateReferencesAsync(ManageTasksArgs resolved)
        {
            var ids = (resolved.DependsOnTaskIds ?? []).Concat(resolved.TaskIds ?? [])
                .Append(resolved.TaskId).Append(resolved.ParentTaskId)
                .Append(resolved.ChildrenOf).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length > 0 && await services.GetRequiredService<PlatformDbContext>().WorkspaceTasks
                .CountAsync(t => t.WorkspaceId == who.WorkspaceId && ids.Contains(t.TaskId), ct) != ids.Length)
                throw new HubException(isComment ? HubError.TaskNotFoundOrNotYours : HubError.Forbidden);
        }

        var executor = new ManageTasksActionExecutor(services.GetRequiredService<IWorkspaceTaskAdminService>(),
            services.GetRequiredService<ITaskDiscussion>(), services.GetService<ITaskStageActions>(), services.GetService<ITaskImages>());
        try
        {
            var result = await executor.ExecuteAsync(request, who.WorkspaceId, who.AgentId, ct, ValidateReferencesAsync, scope.WorkingDirectory);
            var json = JsonSerializer.SerializeToElement(result, TaskResultJson);
            if (result is TaskImageRequest image)
                return await StudioTaskImages.AttachAsync(services, who.WorkspaceId, json, image.TaskId, null,
                    ct, SupportsTaskImages, artifactId: image.ArtifactId);
            if (ManageTasksActionExecutor.IncludesImages(request, result))
                return await StudioTaskImages.AttachAsync(services, who.WorkspaceId, json,
                    (result as TaskAdminGetResult)?.Task.TaskId, result as TaskPostPage, ct, SupportsTaskImages);
            return json;
        }
        catch (StageException ex) when (ex.Code == TaskTriage.Code)
        {
            return TriageConflict();
        }
        catch (StageException ex)
        {
            return JsonSerializer.SerializeToElement(new { error = new { code = ex.Code } }, TaskJson);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new HubException(HubError.InvalidRequest);
        }
    }

    private static JsonElement TriageConflict() => JsonSerializer.SerializeToElement(new
    {
        error = new { code = TaskTriage.Code, errorCode = TaskTriage.Code, status_code = 409 }
    }, TaskJson);

    private async Task<JsonElement> InvokeTaskAsync(HubScope scope, string method, JsonElement args, CancellationToken ct)
    {
        // The MCP tool list is only for discovery. Authority comes from the live, host-issued turn.
        var who = scope.Principal;
        var isComment = IsComment(method, args);
        try
        {
            await using var services = scopes.CreateAsyncScope();
            if (method == "manage_agents")
                return await InvokeManageAgentsAsync(services.ServiceProvider, scope, args, ct);
            // Restricted turns cannot enter the board dispatcher. A single image uses task_get's live card scope.
            var restricted = method == "manage_tasks" && scope.Permissions.HasFlag(HubPermissions.AssignedTasks) &&
                !scope.Permissions.HasFlag(HubPermissions.ManageTasks);
            var scopedComment = restricted && isComment;
            var scopedImage = restricted && args.TryGetProperty("action", out var action) &&
                action.ValueKind == JsonValueKind.String && action.GetString() == "read_image"
                ? args.Deserialize<ScopedImageRequest>(TaskJson) : null;
            var board = new TaskDiscussionService(services.ServiceProvider.GetRequiredService<IDbContextFactory<PlatformDbContext>>());
            if (method == "manage_tasks" && !scopedComment && scopedImage == null)
                return scope.Permissions == HubPermissions.TaskDiscussion
                    ? await InvokeDiscussionAsync(services.ServiceProvider, board, scope, args, ct)
                    : await InvokeManageTasksAsync(services.ServiceProvider, scope, args, isComment, ct);
            if (!scope.Permissions.HasFlag(HubPermissions.AssignedTasks))
                throw new HubException(HubError.Forbidden);
            var boundAssignment = (turn.Origin as BridgeOrigin.TaskAssignment)?.AssignmentId;
            // A delegated account can retain read access after losing workspace write access.
            async Task<bool> CanCommentAsync() =>
                turn.Origin is not BridgeOrigin.AgentDelegation || mailbox.CanCollaborate ||
                await services.ServiceProvider.GetRequiredService<IAgentManagementGrantChecker>()
                    .CanWriteWorkspaceAsync(who.WorkspaceId, who.ActorId, ct);
            // A live claim can author evidence for either dispatch mode. Only direct claims
            // may also submit verification from a delegated turn.
            async Task<string?> DeliveryAssignmentAsync(string taskId, bool requireDirectClaim) =>
                turn.Origin is BridgeOrigin.AgentDelegation
                    ? await services.ServiceProvider.GetRequiredService<TaskAgentCommandService>()
                        .FindPeerAssignmentAsync(who.WorkspaceId, who.AgentId, taskId, lease.ConversationId,
                            lease.RunId, ct, requireDirectClaim)
                    : boundAssignment;
            if (method == "publish_artifact")
            {
                var request = args.Deserialize<PublishArtifactArgs>(TaskJson) ?? throw new HubException(HubError.InvalidRequest);
                var target = scope.TaskId ?? request.TaskId;
                if (target == null || request.TaskId != null && request.TaskId != target)
                    throw new HubException(HubError.TaskOutsideTurn);
                if (!services.ServiceProvider.GetRequiredService<IOptions<WorkspaceTaskFeatureOptions>>().Value.Enabled ||
                    !await CanCommentAsync()) throw new HubException(HubError.Forbidden);
                var active = await services.ServiceProvider.GetRequiredService<TaskAgentCommandService>()
                    .FindPeerAssignmentAsync(who.WorkspaceId, who.AgentId, target, scope.SessionId, lease.RunId, ct,
                        requireDirectClaim: turn.Origin is BridgeOrigin.AgentDelegation);
                if (active == null || boundAssignment != null && boundAssignment != active)
                    throw new HubException(HubError.Forbidden);
                try
                {
                    var file = await services.ServiceProvider.GetRequiredService<ITaskArtifactPublisher>()
                        .PublishAsync(who.WorkspaceId, who.AgentId, target, active, scope.WorkingDirectory, request, ct);
                    return JsonSerializer.SerializeToElement(file, TaskJson);
                }
                catch (ArtifactException ex)
                {
                    throw new HubException(ex.Status switch
                    {
                        403 => HubError.Forbidden, 409 => HubError.OperationConflict, _ => HubError.InvalidRequest
                    });
                }
            }
            if (method == "task_claim")
            {
                var claim = args.Deserialize<ClaimRequest>(HubWire.Json);
                if (claim != null && TaskDisplayKey.Parse(claim.TaskId) is { } displayKey)
                    claim = claim with { TaskId = await board.ResolveAssignedKeyAsync(who.WorkspaceId, displayKey,
                        who.AgentId, scope.TaskId, boundAssignment, ct) };
                if (claim?.TaskId is not { Length: 32 } || !claim.TaskId.All(char.IsAsciiHexDigit) ||
                    claim.ExpectedVersion < 1 || claim.Worktree?.Length > 2048 || claim.Branch?.Length > 256)
                    throw new HubException(HubError.InvalidRequest);
                if (scope.TaskId != null && scope.TaskId != claim.TaskId)
                    throw new HubException(HubError.TaskOutsideTurn);
                var result = await services.ServiceProvider.GetRequiredService<TaskAgentCommandService>()
                    .ClaimPeerAsync(who.WorkspaceId, who.AgentId, claim.TaskId, claim.ExpectedVersion,
                        lease.ConversationId, lease.RunId, claim.Worktree, claim.Branch, ct, boundAssignment)
                    ?? throw new HubException(HubError.TaskNotFoundOrNotYours);
                return JsonSerializer.SerializeToElement(new { result.TaskId, result.Status, result.Version }, HubWire.Json);
            }
            if (method == "task_submit_verification")
            {
                var submit = args.Deserialize<SubmitVerificationRequest>(HubWire.Json);
                if (submit?.TaskId is not { Length: 32 } || !submit.TaskId.All(char.IsAsciiHexDigit) ||
                    submit.ExpectedVersion < 1 || string.IsNullOrWhiteSpace(submit.ResultSummary) ||
                    submit.ResultSummary.Length > MaxTaskCommentChars || string.IsNullOrWhiteSpace(submit.DeliverableId) ||
                    submit.DeliverableId.Length > 64 || submit.Artifacts is { Length: > 32 } ||
                    submit.Artifacts?.Any(string.IsNullOrWhiteSpace) == true)
                    throw new HubException(HubError.InvalidRequest);
                if (scope.TaskId != null && scope.TaskId != submit.TaskId)
                    throw new HubException(HubError.TaskOutsideTurn);
                var assignment = await DeliveryAssignmentAsync(submit.TaskId, requireDirectClaim: true)
                    ?? throw new HubException(HubError.Forbidden);
                var result = await services.ServiceProvider.GetRequiredService<TaskAgentCommandService>()
                    .SubmitVerificationPeerAsync(who.WorkspaceId, who.AgentId, submit.TaskId, submit.ExpectedVersion,
                        lease.ConversationId, lease.RunId, assignment, submit.ResultSummary, submit.DeliverableId,
                        submit.Artifacts, ct)
                    ?? throw new HubException(HubError.TaskNotFoundOrNotYours);
                return JsonSerializer.SerializeToElement(new { result.TaskId, result.Status, result.Version,
                    result.GateRunId, result.DeliveryRevision }, HubWire.Json);
            }
            var comment = method == "task_comment" ? args.Deserialize<CommentRequest>(HubWire.Json) : null;
            if (scopedComment)
            {
                var request = args.Deserialize<ScopedCommentRequest>(TaskJson)!;
                comment = new(request.TaskId, Guid.NewGuid().ToString("N"), request.Content, request.Deliverable, request.Images);
            }
            var taskId = comment?.TaskId ?? scopedImage?.TaskId ?? args.Deserialize<CardRequest>(HubWire.Json)!.TaskId;
            if (string.IsNullOrWhiteSpace(taskId) || taskId.Length > 64 || comment != null &&
                (string.IsNullOrWhiteSpace(comment.OperationId) || comment.OperationId.Length > 256 ||
                 string.IsNullOrWhiteSpace(comment.Content) || comment.Content.Length > MaxTaskCommentChars))
                throw new HubException(HubError.InvalidRequest);
            // Writes still require the exact key. Reads resolve a prefix inside the turn's scope.
            if (comment != null && scope.TaskId != null && taskId != scope.TaskId)
                throw new HubException(HubError.TaskOutsideTurn);

            if (comment == null)
            {
                var (card, error) = await board.GetPeerCardAsync(who.WorkspaceId, taskId, who.AgentId, scope.TaskId, ct, boundAssignment,
                    canReadBoard: mailbox.CanCollaborate && scope.Permissions.HasFlag(HubPermissions.ManageTasks));
                if (card == null)
                    throw new HubException(error switch
                    {
                        PeerTaskError.InvalidId => HubError.InvalidTaskId,
                        PeerTaskError.OutsideTurn => HubError.TaskOutsideTurn,
                        PeerTaskError.Ambiguous => HubError.AmbiguousTaskId,
                        PeerTaskError.NotFoundOrNotYours => HubError.TaskNotFoundOrNotYours,
                        PeerTaskError.NotFound => HubError.TaskNotFound,
                        PeerTaskError.NotYours => HubError.TaskNotYours,
                        PeerTaskError.Ended => HubError.TaskEnded,
                        PeerTaskError.Unassigned => HubError.TaskUnassigned,
                        _ => HubError.Forbidden
                    });
                if (scopedImage != null)
                {
                    var image = TaskImageRequest.From(card.TaskId, scopedImage.ArtifactId);
                    return await StudioTaskImages.AttachAsync(services.ServiceProvider, who.WorkspaceId,
                        JsonSerializer.SerializeToElement(image, TaskJson), card.TaskId, null, ct, SupportsTaskImages,
                        card.CanReadComments, image.ArtifactId);
                }
                if (card.CanComment && !await CanCommentAsync())
                    card = card with { CanComment = false };
                if (!card.ReadOnly && card.Status is "Assigned" or "InProgress")
                {
                    // An in-progress assignment may belong to another turn of the same agent.
                    var owned = await services.ServiceProvider.GetRequiredService<TaskAgentCommandService>()
                        .FindPeerAssignmentAsync(who.WorkspaceId, who.AgentId, card.TaskId, lease.ConversationId,
                            lease.RunId, ct, requireDirectClaim: boundAssignment == null && card.Status == "InProgress");
                    var current = owned != null && (boundAssignment == null || boundAssignment == owned);
                    card = card with
                    {
                        CanClaim = current && card.Status == "Assigned",
                        CanSubmitVerification = current && card.Status == "InProgress"
                    };
                }
                if (method == "task_comments")
                {
                    if (!card.CanReadComments) throw new HubException(HubError.Forbidden);
                    var before = args.Deserialize<CardRequest>(HubWire.Json)!.Before;
                    if (before is <= 0) throw new HubException(HubError.InvalidRequest);
                    var page = await board.ReadAsync(who.WorkspaceId, card.TaskId, before, ct);
                    return await StudioTaskImages.AttachAsync(services.ServiceProvider, who.WorkspaceId,
                        JsonSerializer.SerializeToElement(page, HubWire.Json), null, page, ct, SupportsTaskImages);
                }
                return await StudioTaskImages.AttachAsync(services.ServiceProvider, who.WorkspaceId,
                    JsonSerializer.SerializeToElement(card, HubWire.Json), card.TaskId, null, ct, SupportsTaskImages, card.CanReadComments);
            }

            if (!await CanCommentAsync())
                throw new HubException(HubError.TaskCommentDenied);

            // HubTurnPipe awaits each request in sequence. Count only successful writes across all
            // cards, and let retries reach the store for live access and content checks.
            var key = (taskId, comment.OperationId);
            if (postedComments.Count >= MaxTaskCommentsPerTurn && !postedComments.Contains(key))
                throw new HubException(HubError.RateLimited);

            if (comment.Images is { Length: > 0 })
            {
                var (card, _) = await board.GetPeerCardAsync(who.WorkspaceId, taskId, who.AgentId, scope.TaskId, ct, boundAssignment);
                if (card is not { CanComment: true } || card.TaskId != taskId)
                    throw new HubException(HubError.TaskCommentDenied);
                comment = comment with { Content = await services.ServiceProvider.GetRequiredService<ITaskImages>()
                    .EmbedAsync(who.WorkspaceId, scope.WorkingDirectory, comment.Content, comment.Images, ct) };
                if (comment.Content.Length > MaxTaskCommentChars) throw new HubException(HubError.InvalidRequest);
            }
            var commentId = ExternalToolRuntimeBridge.Key(JsonSerializer.Serialize(
                new { who, scope.TurnId, taskId, comment.OperationId }))[..32];
            var post = await board.PostPeerAsync(who.WorkspaceId, taskId, who.AgentId, comment.Content, commentId, ct,
                comment.Deliverable ? await DeliveryAssignmentAsync(taskId, requireDirectClaim: false) : boundAssignment, comment.Deliverable);
            postedComments.Add(key);
            if (scopedComment) return JsonSerializer.SerializeToElement(post, TaskResultJson);
            return JsonSerializer.SerializeToElement(new { taskId, post.CommentId, post.CreatedAtUtc }, HubWire.Json);
        }
        catch (JsonException) { throw new HubException(HubError.InvalidRequest); }
        catch (TaskStoreException ex) when (ex.DisplayKeyCandidates != null)
        {
            throw new HubException(ex.ErrorCode switch
            {
                TaskErrorCode.TaskNotFound => HubError.TaskNotFoundOrNotYours,
                TaskErrorCode.TaskStateConflict => HubError.AmbiguousTaskId,
                _ => HubError.InvalidTaskId
            }) { DisplayKeyCandidates = ex.DisplayKeyCandidates };
        }
        catch (TaskStoreException ex) when (ex.ErrorCode == TaskErrorCode.TaskTriageRequired)
        {
            return TriageConflict();
        }
        catch (TaskStoreException ex)
        {
            throw new HubException(ex.ErrorCode switch
            {
                TaskErrorCode.TaskNotFound when isComment => HubError.TaskNotFoundOrNotYours,
                TaskErrorCode.CapabilityMissing when isComment => HubError.TaskCommentDenied,
                TaskErrorCode.TaskNotFound or TaskErrorCode.TaskParentNotFound or TaskErrorCode.TaskDependencyTaskNotFound
                    or TaskErrorCode.CapabilityMissing => HubError.Forbidden,
                TaskErrorCode.CompletionRequiresGate => HubError.CompletionRequiresGate,
                TaskErrorCode.TaskCannotHardDelete => HubError.TaskCannotHardDelete,
                TaskErrorCode.TaskStateConflict or TaskErrorCode.TaskVersionConflict => HubError.OperationConflict,
                _ => HubError.InvalidRequest
            });
        }
    }

    private async Task AuditAsync(string method, string outcome, CancellationToken ct)
    {
        if (method is not ("ask_user_question" or "hub_whoami" or "hub_list_peers" or "hub_set_wait" or "hub_send_message" or "hub_read_inbox"
            or "hub_peek_peer" or "hub_steer_peer"
            or "hub_board_get" or "hub_board_put" or "hub_subscribe" or "hub_unsubscribe" or "hub_list_subscriptions"
            or "task_get" or "task_comments" or "task_claim" or "task_comment" or "task_submit_verification" or "publish_artifact" or "manage_tasks" or "manage_agents"))
            throw new HubException(HubError.InvalidRequest);
        await using var scope = scopes.CreateAsyncScope();
        var journal = scope.ServiceProvider.GetRequiredService<IExecutionJournal>();
        await journal.AppendOutputAsync(lease, [new NewConversationEvent(Guid.NewGuid().ToString("N"), "cli.hub.call", 1,
            lease.WorkspaceId, turn.TurnId, lease.CommandId, lease.RunId, null, null, null, null,
            JsonSerializer.SerializeToElement(new { method, outcome }), AgentId: turn.Session.AgentId, ProducerComponent: "studio.hub")], ct);
    }

    private sealed class MountedEndpoint(HubTurnPipe pipe, HubGateway.Lease endpoint, HubPeerActivity.PeerActivityLease activity,
        HubEventSubscriptions watches, HubSteeringInbox.Channel? channel) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { endpoint.Dispose(); await pipe.DisposeAsync(); }
            finally { channel?.Dispose(); activity.Dispose(); watches.NotifyChange(); }
        }
    }
}

internal sealed class StudioChatHistory(BridgeTurn turn, IServiceScopeFactory scopes)
{
    internal static IQueryable<PuddingPlatform.Data.Entities.ChatExecutionCommandEntity> MainCommands(PlatformDbContext db) =>
        // Temporary peer and discussion commands can share a Studio session with the main chat.
        // Apply the same public-turn filter to the high-water mark and the bounded history query.
        db.ChatExecutionCommands.FromSqlRaw("""
            SELECT * FROM chat_execution_commands
            WHERE workflow_node_json IS NULL AND CASE
                WHEN metadata_json IS NULL THEN 1
                WHEN json_valid(metadata_json) THEN
                    coalesce(lower(json_extract(metadata_json, '$.message_fabric_ingress')), '') NOT IN ('true','1')
                    OR (json_extract(metadata_json, '$.message_fabric_from_kind') = 'user'
                        AND json_extract(metadata_json, '$.message_fabric_cli_discussion_task_id') IS NULL)
                ELSE 0 END
            """).AsNoTracking().Where(c => !db.GoalIterations.Any(i => i.CommandId == c.CommandId));

    private IQueryable<PuddingPlatform.Data.Entities.ChatExecutionCommandEntity> Commands(PlatformDbContext db) =>
        MainCommands(db).Where(c => c.WorkspaceId == turn.Session.WorkspaceId &&
            c.SessionId == turn.Session.SessionId && c.AgentInstanceId == turn.Session.AgentId && c.UserId == turn.Session.ActorId);

    public async Task<string?> PreviousAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var commands = Commands(scope.ServiceProvider.GetRequiredService<PlatformDbContext>());
        var current = await commands.Where(c => c.TurnId == turn.TurnId).Select(c => c.Id).SingleAsync(ct);
        return await commands.Where(c => c.Id < current && c.Status == "succeeded").OrderByDescending(c => c.Id)
            .Select(c => c.TurnId).FirstOrDefaultAsync(ct);
    }

    public async Task<CliHistory> ReadAsync(CliHistoryWindow window, CancellationToken ct)
    {
        var s = turn.Session;
        if (window.Owner != new HubPrincipal(s.WorkspaceId, s.ActorId!, s.AgentId) || window.SessionId != s.SessionId ||
            window.BeforeTurn != turn.TurnId || window.FromTurnInclusive != null && window.AfterTurnExclusive != null)
            throw new UnauthorizedAccessException();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var commands = Commands(db);
        var end = await commands.Where(c => c.TurnId == window.BeforeTurn).Select(c => c.Id).SingleAsync(ct);
        var anchor = window.AfterTurnExclusive ?? window.FromTurnInclusive;
        var begin = anchor == null ? 0 : await commands.Where(c => c.TurnId == anchor).Select(c => c.Id).SingleAsync(ct);
        if (window.AfterTurnExclusive != null) begin++;
        if (begin > end) throw new UnauthorizedAccessException();
        var rows = await (from c in commands
            join m in db.ChatMessages on c.UserMessageId equals m.MessageId
            join e in db.ConversationEvents on new { c.SessionId, c.TerminalSequence } equals
                new { SessionId = e.ConversationId, TerminalSequence = (long?)e.Sequence }
            where c.Id >= begin && c.Id < end && c.Status == "succeeded" && e.Type == "turn.completed" &&
                e.WorkspaceId == c.WorkspaceId && e.CommandId == c.CommandId && e.TurnId == c.TurnId &&
                m.SessionId == s.SessionId && m.WorkspaceId == s.WorkspaceId && m.UserId == s.ActorId && m.Role == "user"
            orderby c.Id descending select new { m.Content, e.Payload }).Take(16).ToListAsync(ct);
        var messages = new List<CliHistoryMessage>();
        foreach (var row in Enumerable.Reverse(rows))
        {
            messages.Add(new("user", row.Content));
            if (ConversationTerminalMessageFormatter.Parse(row.Payload) is { IsError: false } reply)
                messages.Add(new("assistant", reply.Content));
        }
        return new(window, messages);
    }
}
