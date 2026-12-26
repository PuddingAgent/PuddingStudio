using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingHost.Services;

internal sealed partial class StudioChatHubTurn
{
    private sealed record BoardRead(long After = 0);
    private sealed record BoardWrite(string OperationId, string Text);
    private sealed record SubscribeRequest(string Event, string? PeerId = null, long? After = null, int TtlSeconds = 1800);
    private sealed record UnsubscribeRequest(string SubscriptionId);

    private static object SubscriptionView(HubEventSubscription s) => new
    {
        subscriptionId = s.Id, s.Event, s.PeerId, s.After, s.ExpiresAt
    };

    private async Task<JsonElement> CoordinateAsync(HubPrincipal who, string method, JsonElement args, HubPeer[] visible,
        HubPeerActivity.PeerActivityLease activity, HubAnnouncementBoard board, HubEventSubscriptions watches,
        CancellationToken ct)
    {
        if (!mailbox.CanCollaborate) throw new HubException(HubError.Forbidden);
        T Read<T>() where T : class => args.Deserialize<T>(TaskJson) ?? throw new HubException(HubError.InvalidRequest);
        static JsonElement Result(object value) => JsonSerializer.SerializeToElement(value, TaskJson);
        if (method == "hub_board_get")
        {
            var page = await board.GetAsync(who.WorkspaceId, Read<BoardRead>().After, ct);
            var reads = activity.ObserveBoard(page.Version);
            return Result(new { page.Version, page.Truncated, page.Items,
                coordinationHint = reads >= 3 ? "公告未变化。停止轮询，主会话可用 hub_subscribe 订阅 board_updated 后结束本轮。" : null,
                retryAfterSeconds = reads >= 5 ? (int?)HubPeerActivity.PeerActivityLease.CooldownSeconds : null });
        }
        if (method == "hub_board_put")
        {
            var write = Read<BoardWrite>();
            var item = await board.PutAsync(who, write.OperationId, write.Text, ct);
            activity.ResumeWork();
            watches.NotifyChange();
            return Result(item);
        }

        // A delegated request must not create a fresh main-chat turn with the account's authority.
        if (turn.Origin is not BridgeOrigin.UserChat) throw new HubException(HubError.Forbidden);
        if (method == "hub_unsubscribe")
        {
            var idToRemove = Read<UnsubscribeRequest>().SubscriptionId;
            var owned = (await watches.PendingAsync(ct)).FirstOrDefault(s => s.Id == idToRemove &&
                s.Owner.Who == who && s.Owner.SessionId == turn.Session.SessionId);
            var removed = owned != null && await watches.CancelAsync(who, idToRemove, ct);
            if (removed && owned?.PeerId != null) activity.ResumeWork();
            return Result(new { removed });
        }
        if (method == "hub_list_subscriptions")
        {
            if (args.EnumerateObject().Any()) throw new HubException(HubError.InvalidRequest);
            return Result((await watches.PendingAsync(ct)).Where(s => s.Owner.Who == who &&
                s.Owner.SessionId == turn.Session.SessionId &&
                (s.PeerId == null || visible.Any(p => p.Identity.AgentId == s.PeerId))).Select(SubscriptionView));
        }

        var request = Read<SubscribeRequest>();
        var after = request.After;
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var session = turn.Session;
        if (await StudioCliPeerMailbox.MainSessionAsync(sp, who.WorkspaceId, who.ActorId, who.AgentId, ct, false) != session.SessionId ||
            !await sp.GetRequiredService<PlatformDbContext>().ChatExecutionCommands.AsNoTracking().AnyAsync(c =>
                c.WorkspaceId == who.WorkspaceId && c.UserId == who.ActorId && c.AgentInstanceId == who.AgentId &&
                c.SessionId == session.SessionId && c.CommandId == lease.CommandId && !c.UserMessageId.StartsWith("hub-event-"), ct))
            throw new HubException(HubError.Forbidden);

        if (request.TtlSeconds is < 30 or > 86400) throw new HubException(HubError.InvalidRequest);
        Dictionary<string, string?>? statuses = null;
        if (request.Event == HubEventSubscription.PeerIdle && request.PeerId is { } id)
        {
            if (!visible.Any(p => p.Identity.AgentId == id)) throw new HubException(HubError.Forbidden);
            var snapshot = await sp.GetRequiredService<IFleetStatusReader>().ReadWorkspaceAsync(
                new(who.WorkspaceId, who.AgentId, who.ActorId, false,
                    AllowedAgentIds: visible.Select(p => p.Identity.AgentId).ToHashSet(StringComparer.Ordinal)), ct);
            var target = snapshot.Agents.SingleOrDefault(a => a.AgentId == id);
            if (target is not { Online: true, Lifecycle: "Resident", BoundTaskId: null })
                throw new HubException(HubError.Forbidden);
            if (request.After != null) throw new HubException(HubError.InvalidRequest);
            if (target.Status == "idle")
            {
                activity.ResumeWork();
                return Result(new { registered = false, status = "idle" });
            }
            if (target.Status != "busy") throw new HubException(HubError.Forbidden);
            statuses = snapshot.Agents.ToDictionary(p => p.AgentId, p => (string?)p.Status, StringComparer.Ordinal);
        }
        else if (request.Event == HubEventSubscription.BoardUpdated)
        {
            var page = await board.GetAsync(who.WorkspaceId, request.After ?? 0, ct);
            after ??= page.Version;
        }

        var owner = new HubSubscriber(who, session.SessionId, lease.CommandId, session.ProviderId, session.BindingRevision);
        var watch = await watches.SubscribeAsync(owner, request.Event, request.PeerId, after, request.TtlSeconds, ct);
        var signal = watch.PeerId is { } targetId && statuses != null
            ? activity.Observe(statuses, targetId)[targetId] : null;
        return Result(new { registered = true, subscription = SubscriptionView(watch), waitCycle = signal?.WaitCycle,
            coordinationHint = signal?.CoordinationHint + "已登记一次性通知。请结束本轮释放占用，条件满足时续接主会话。取消本轮会撤销通知。" });
    }
}
