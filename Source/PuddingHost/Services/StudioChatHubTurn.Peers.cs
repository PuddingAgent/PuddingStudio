using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingConversationReadModel;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.AgentChat;

namespace PuddingHost.Services;

internal sealed partial class StudioChatHubTurn : IPeerTurn
{
    private readonly SemaphoreSlim apiGate = new(1, 1);
    private HubGateway? apiGateway;
    private HubGateway.Lease? apiLease;
    private HubPeerActivity.PeerActivityLease? observer;
    private readonly Dictionary<string, PeerSteerTarget> destinations = new(StringComparer.Ordinal);

    // Bound to the execution identity, never a process-wide cache keyed by a caller-supplied agent ID.
    async Task<ToolExecutionResult> IPeerTurn.InvokeAsync(string method, JsonElement arguments,
        ToolExecutionContext caller, CancellationToken ct)
    {
        var session = turn.Session;
        if (method is not ("hub_peek_peer" or "hub_steer_peer") ||
            caller.WorkspaceId != session.WorkspaceId || caller.AgentInstanceId != session.AgentId ||
            caller.SessionId != session.SessionId || caller.ExecutionIdentity is not { } identity ||
            identity.RunId != lease.RunId || identity.CommandId != lease.CommandId || identity.TurnId != turn.TurnId ||
            session.ActorId == null || identity.TaskBoardUserId != session.ActorId)
            return ToolExecutionResult.Fail("当前会话无法访问同伴，请回到主会话。");

        await apiGate.WaitAsync(ct);
        try
        {
            await AuditAsync(method, "requested", ct);
            await using var services = scopes.CreateAsyncScope();
            var sp = services.ServiceProvider;
            var who = new HubPrincipal(session.WorkspaceId, session.ActorId, session.AgentId);
            if (await StudioCliPeerMailbox.MainSessionAsync(sp, who.WorkspaceId, who.ActorId, who.AgentId, ct, false)
                != session.SessionId) throw new HubException(HubError.Forbidden);
            var now = await mailbox.ReadAsync(true, ct, includeReplies: false);
            var limits = (budget ?? StudioHubBudgetOptions.Default).Normalized();
            if (apiLease == null)
            {
                var peers = now.Contacts.Select(p => new HubPeer(who with { AgentId = p.Id }, p.Name, "", p.Driver, true)).ToArray();
                var delegated = turn.Origin is BridgeOrigin.AgentDelegation;
                var hops = Math.Min(delegated ? mailbox.RemainingHops : 1, limits.HopBudget);
                var messages = !delegated && mailbox.CanCollaborate ? limits.ManagerMessageBudget : limits.MessageBudget;
                var scope = new HubScope(who, session.SessionId, turn.TurnId, 1, HubMode.Standalone, "", "",
                    HubPermissions.Discover | (hops > 0 ? HubPermissions.Send : HubPermissions.None),
                    peers.Select(p => p.Identity.AgentId).ToArray(), caller.ExecutionDeadlineUtc ?? DateTimeOffset.MaxValue,
                    hops, messages);
                apiGateway = new HubGateway(peers.Append(new(who, "", "", "api", true)), sharedRate: rate);
                apiLease = apiGateway.OpenTurn(scope);
                observer = sp.GetRequiredService<HubPeerActivity>().Observer(who);
            }
            if (!mailbox.CanCollaborate) apiLease.RestrictMessageBudget(limits.MessageBudget);
            foreach (var peer in apiLease.Endpoint.ListPeers())
                if (!now.Contacts.Any(p => p.Id == peer.Identity.AgentId && p.Driver == peer.Source))
                    apiGateway!.Revoke(peer.Identity);
            var result = await InvokePeerAsync(apiLease.Endpoint, observer!, method, arguments, ct);
            return ToolExecutionResult.Ok(result.GetRawText());
        }
        catch (HubException ex)
        {
            return ToolExecutionResult.Fail(ex.Code switch
            {
                HubError.RateLimited when method == "hub_peek_peer" => "RateLimited 进度未变化，请停止轮询，30 秒后再查。",
                HubError.InvalidRequest => "请核对同伴 ID、消息或增量游标。",
                HubError.OperationConflict => "操作编号已用于其他内容，请为新消息换一个编号。",
                _ => $"{ex.Code} 当前回合无法继续联系该同伴，请核对协作范围与剩余次数。"
            });
        }
        catch (UnauthorizedAccessException) { return ToolExecutionResult.Fail("同伴权限已变更，请重新查询可联系的智能体。"); }
        finally { apiGate.Release(); }
    }

    private async Task<JsonElement> InvokePeerAsync(IHubTurnEndpoint endpoint, HubPeerActivity.PeerActivityLease activity,
        string method, JsonElement args, CancellationToken ct)
    {
        var scope = endpoint.WhoAmI();
        var who = scope.Principal;
        var peek = method == "hub_peek_peer" ? args.Deserialize<PeekPeerArgs>(TaskJson) : null;
        var steer = method == "hub_steer_peer" ? args.Deserialize<SteerPeerArgs>(TaskJson) : null;
        var id = peek?.PeerId ?? steer?.PeerId ?? throw new HubException(HubError.InvalidRequest);
        var peer = endpoint.ListPeers().SingleOrDefault(p => p.Identity.AgentId == id);
        if (peer == null || peer.Source == "mcp" || !scope.PeerIds.Contains(id)) throw new HubException(HubError.Forbidden);
        var kind = peer.Source == "api" ? "api" : "cli:" + peer.Source;
        if (peek != null) activity.CheckRead(method, id);
        await using var services = scopes.CreateAsyncScope();
        var sp = services.ServiceProvider;
        var main = await sp.GetRequiredService<AgentMainSessionResolver>().ResolveAsync(who.WorkspaceId, who.ActorId, id, ct);
        if (main != null && (main.SessionRole != SessionRole.Main || (main.PrincipalId ?? main.AgentInstanceId) != id))
            throw new HubException(HubError.Forbidden);
        var db = sp.GetRequiredService<PlatformDbContext>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sessionId = main?.SessionId;
        var commands = StudioChatHistory.MainCommands(db).Where(c => c.WorkspaceId == who.WorkspaceId &&
            c.UserId == who.ActorId && c.AgentInstanceId == id && c.SessionId == sessionId);
        var active = sessionId == null ? null : await (
            from c in commands join r in db.ExecutionRuns.AsNoTracking() on c.CommandId equals r.CommandId
            where c.Status == "running" &&
                r.ConversationId == c.SessionId && r.TurnId == c.TurnId && r.Status == "running" && r.LeaseUntil > now
            select new { c.TurnId, c.ExecutionProviderJson, r.RunId, r.StartedAt }).SingleOrDefaultAsync(ct);
        static string? Provider(string? json)
        {
            if (json == null) return "api";
            var binding = JsonSerializer.Deserialize<RuntimeBridgeProviderBinding>(json);
            return binding == RuntimeBridgeProviderBinding.BuiltIn ? "api" : binding?.ProviderId;
        }
        if (active != null && Provider(active.ExecutionProviderJson) != kind) throw new HubException(HubError.Forbidden);

        if (peek != null)
        {
            AgentPeekQuery query;
            try { query = AgentPeekQuery.Parse(peek.DetailLevel, peek.SinceSeq, peek.Limit); }
            catch (ArgumentException) { throw new HubException(HubError.InvalidRequest); }
            var waiting = sp.GetRequiredService<HubPeerActivity>().IsWaiting(peer.Identity);
            var snapshot = active == null ? new AgentPeekSnapshot("main_agent", kind, "idle", 0)
                : await sp.GetRequiredService<IAgentPeekService>().ReadAsync(
                    new(who.WorkspaceId, sessionId!, active.RunId, active.TurnId, kind, waiting ? "waiting_input" : "running",
                        Math.Max(0, now - (active.StartedAt ?? now))), query, ct) ?? throw new HubException(HubError.TurnClosed);
            // A run can finish between two polls. Keep the terminal cursor without reading its answer.
            if (active == null && sessionId != null && query.SinceSeq is { } since)
            {
                var terminal = await (from c in commands
                    join e in db.ConversationEvents.AsNoTracking() on c.TurnId equals e.TurnId
                    where c.TerminalSequence >= since && e.Sequence == c.TerminalSequence &&
                        e.WorkspaceId == who.WorkspaceId && e.ConversationId == sessionId &&
                        (e.Type == ConversationEventTypes.TurnCompleted || e.Type == ConversationEventTypes.TurnCancelled ||
                         e.Type == ConversationEventTypes.TurnFailed)
                    orderby e.Sequence descending
                    select new { c.ExecutionProviderJson, e.Sequence, e.Type }).FirstOrDefaultAsync(ct);
                if (terminal != null && Provider(terminal.ExecutionProviderJson) == kind)
                    snapshot = new("main_agent", kind, terminal.Type["turn.".Length..], terminal.Sequence)
                    {
                        Recent = [new(terminal.Sequence, terminal.Type)]
                    };
            }
            if (query.Level != AgentPeekDetailLevel.Delta)
            {
                var fleet = await sp.GetRequiredService<IFleetStatusReader>().ReadWorkspaceAsync(
                    new(who.WorkspaceId, who.AgentId, who.ActorId, false, AllowedAgentIds: new HashSet<string> { id }), ct);
                var info = fleet.Agents.SingleOrDefault(a => a.AgentId == id);
                var goal = info?.ActiveTaskId is { } taskId ? await db.WorkspaceTasks.AsNoTracking()
                    .Where(t => t.WorkspaceId == who.WorkspaceId && t.TaskId == taskId).Select(t => t.Title)
                    .SingleOrDefaultAsync(ct) : null;
                // Only refer to this agent's public task posts. Never load comment text or attachment bytes.
                var artifacts = query.Level == AgentPeekDetailLevel.Recent && info?.ActiveTaskId is { } task
                    ? await (from c in db.TaskComments.AsNoTracking()
                        join d in db.TaskPostDetails.AsNoTracking() on c.CommentId equals d.CommentId
                        where c.WorkspaceId == who.WorkspaceId && c.TaskId == task && c.AuthorId == id &&
                            c.AuthorKind == TaskCommentAuthorKind.Agent && (d.Deliverable || d.FileName != null)
                        orderby c.Id descending select c.CommentId).Take(8).ToArrayAsync(ct)
                    : null;
                snapshot = snapshot with { ActiveTaskId = info?.ActiveTaskId, CurrentGoal = goal, ArtifactRefs = artifacts,
                    Worktree = info?.Worktree, Branch = info?.Branch, WriteScopes = info?.WriteScopes };
            }
            var hint = activity.ObservePeek(id, snapshot.CursorSeq);
            return (snapshot.Project(query) with { CoordinationHint = hint }).ToJson();
        }

        if (steer == null || string.IsNullOrWhiteSpace(steer.OperationId) || steer.OperationId.Length > 128)
            throw new HubException(HubError.InvalidRequest);
        var inbox = sp.GetRequiredService<HubSteeringInbox>();
        var target = new PeerSteerTarget(who.WorkspaceId, id, sessionId, active?.TurnId, kind,
            inbox.IsLive(peer.Identity, sessionId, active?.TurnId, who.AgentId));
        var status = PeerSteerPlanner.Plan(target, steer.Message, steer.SteerMode, steer.ArtifactRefs);
        if (status == "rejected_by_policy") return JsonSerializer.SerializeToElement(new { status });
        if (!mailbox.CanSteer(id) || !scope.Permissions.HasFlag(HubPermissions.Send)) throw new HubException(HubError.Forbidden);
        if (status == "not_running") return JsonSerializer.SerializeToElement(new { status });
        // Charge the same gateway and pair window as private messages, including operation conflicts.
        var operation = endpoint.Send(new(steer.OperationId, id, JsonSerializer.Serialize(steer)));
        if (!destinations.TryAdd(operation.Id, target)) target = destinations[operation.Id];
        var key = ExternalToolRuntimeBridge.Key(JsonSerializer.Serialize(new { who, scope.TurnId, steer.OperationId }));
        if (target.RuntimeKind == "api")
        {
            if (target.TurnId == null || target.TurnId != active?.TurnId || target.SessionId != sessionId)
                return JsonSerializer.SerializeToElement(new { status = "not_running" });
            var result = await sp.GetRequiredService<ISessionSteeringService>().EnqueueAsync(
                new(who.WorkspaceId, sessionId!, target.TurnId, id, steer.Message, key, who.AgentId,
                    PeerSteerPlanner.PeerPriority, "peer_agent", who.AgentId, ArtifactRefs: steer.ArtifactRefs), ct);
            status = result.Status == "consumed" ? "delivered" : "queued_for_next_round";
            return JsonSerializer.SerializeToElement(new { status, steering_id = result.SteeringId });
        }
        status = await inbox.EnqueueAsync(peer.Identity, target.SessionId, target.TurnId,
            new(key, who.AgentId, steer.Message, steer.ArtifactRefs), ct);
        return JsonSerializer.SerializeToElement(new { status, steering_id = key });
    }
}
