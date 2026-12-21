using System.Text;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

/// <summary>In-process reference gateway. A single lock commits delivery, budgets, deduplication and events together.</summary>
public sealed class HubGateway
{
    private readonly object sync = new();
    private readonly TimeProvider clock;
    private readonly HubPairRateLimit rate;
    private readonly Dictionary<HubPrincipal, HubPeer> directory;
    private readonly Dictionary<HubPrincipal, Turn> active = [];
    private readonly Dictionary<(HubPrincipal, string), TurnHistory> turns = [];
    private readonly Dictionary<string, Delivery> deliveries = [];
    private readonly Dictionary<HubPrincipal, List<Delivery>> inboxes = [];
    private readonly List<HubEvent> events = [];

    public HubGateway(IEnumerable<HubPeer> authorizedPeers, TimeProvider? clock = null,
        int pairLimit = 10, TimeSpan? rateWindow = null, HubPairRateLimit? sharedRate = null)
    {
        this.clock = clock ?? TimeProvider.System;
        rate = sharedRate ?? new HubPairRateLimit(pairLimit, rateWindow);
        directory = authorizedPeers.ToDictionary(peer => peer.Identity);
    }

    public IReadOnlyList<HubEvent> Events { get { lock (sync) return events.ToArray(); } }

    public void Revoke(HubPrincipal principal)
    {
        lock (sync)
        {
            directory.Remove(principal);
            active.Remove(principal);
        }
    }

    // Only the scheduler sees OpenTurn. A delivered message ID is the only way to inherit a peer cause.
    public Lease OpenTurn(HubScope scope, string? causeMessageId = null, CancellationToken cancellation = default)
    {
        lock (sync)
        {
            var who = scope.Principal;
            if (who is null || scope.PeerIds is null || !ValidId(who.ActorId) || !ValidId(who.WorkspaceId) ||
                !ValidId(who.AgentId) || !ValidId(scope.TurnId) || !ValidId(scope.SessionId) || scope.Attempt < 1 ||
                scope.HopBudget < 0 || scope.MessageBudget < 0)
                throw new HubException(HubError.InvalidRequest);
            if (!directory.ContainsKey(who)) throw new HubException(HubError.Forbidden);
            if (cancellation.IsCancellationRequested || scope.ExpiresAt <= clock.GetUtcNow())
                throw new HubException(HubError.TurnClosed);
            if (active.TryGetValue(who, out var previous) && IsLive(previous))
                throw new HubException(HubError.TurnBusy);

            Delivery? cause = null;
            if (causeMessageId is not null &&
                (!deliveries.TryGetValue(causeMessageId, out cause) || cause.Message.To != who))
                throw new HubException(HubError.Forbidden);

            var key = (who, scope.TurnId);
            if (!turns.TryGetValue(key, out var history))
            {
                var chain = cause?.Chain ?? new Chain(NewId(), scope.MessageBudget);
                history = new TurnHistory(scope.SessionId, causeMessageId, chain, cause?.Message.HopCount ?? 0,
                    Math.Min(scope.HopBudget, cause?.HopLimit ?? int.MaxValue), scope.MessageBudget);
                turns.Add(key, history);
            }
            else if (history.SessionId != scope.SessionId || history.Cause != causeMessageId || history.Attempt >= scope.Attempt)
                throw new HubException(HubError.AttemptConflict);

            history.Attempt = scope.Attempt;
            history.HopLimit = Math.Min(history.HopLimit, scope.HopBudget);
            history.MessageLimit = Math.Min(history.MessageLimit, scope.MessageBudget);
            var snapshot = scope with { PeerIds = Array.AsReadOnly(scope.PeerIds.Distinct(StringComparer.Ordinal).ToArray()) };
            var turn = new Turn(snapshot, history, cancellation);
            active[who] = turn;
            var endpoint = new Endpoint(this, turn);
            return new Lease(endpoint, limit =>
            {
                lock (sync)
                    if (ReferenceEquals(active.GetValueOrDefault(who), turn))
                        history.MessageLimit = Math.Clamp(limit, 0, history.MessageLimit);
            }, () =>
            {
                lock (sync)
                    if (ReferenceEquals(active.GetValueOrDefault(who), turn)) active.Remove(who);
            });
        }
    }

    public sealed class Lease : IDisposable
    {
        private readonly Action<int> restrict;
        private readonly Action close;
        public IHubTurnEndpoint Endpoint { get; }

        internal Lease(IHubTurnEndpoint endpoint, Action<int> restrict, Action close)
        {
            Endpoint = endpoint;
            this.restrict = restrict;
            this.close = close;
        }

        // Lower the total limit under the same lock as send. Never reset history or the chain.
        public void RestrictMessageBudget(int limit) => restrict(limit);
        public void Dispose() => close();
    }

    private bool IsLive(Turn turn) => !turn.Cancellation.IsCancellationRequested &&
        turn.Scope.ExpiresAt > clock.GetUtcNow();

    private T Apply<T>(Turn turn, HubPermissions required, Func<T> operation)
    {
        lock (sync)
        {
            if (!ReferenceEquals(active.GetValueOrDefault(turn.Scope.Principal), turn) || !IsLive(turn))
                throw new HubException(HubError.TurnClosed);
            if (!turn.Scope.Permissions.HasFlag(required)) throw new HubException(HubError.Forbidden);
            return operation();
        }
    }

    private IEnumerable<HubPeer> Peers(HubScope scope)
    {
        foreach (var id in scope.PeerIds)
            if (id != scope.Principal.AgentId && directory.TryGetValue(scope.Principal with { AgentId = id }, out var peer))
                yield return peer;
    }

    private HubMessage Send(Turn turn, HubSendRequest request)
    {
        if (request is null || !ValidId(request.OperationId) || !ValidId(request.To) ||
            string.IsNullOrWhiteSpace(request.Text) || Encoding.UTF8.GetByteCount(request.Text) > 16_000)
            throw new HubException(HubError.InvalidRequest);

        var scope = turn.Scope;
        var target = scope.Principal with { AgentId = request.To };
        if (target == scope.Principal || !scope.PeerIds.Contains(request.To) || !directory.ContainsKey(target))
            throw new HubException(HubError.Forbidden);
        var history = turn.History;
        if (history.Sent.TryGetValue(request.OperationId, out var prior))
        {
            if (prior.To != target || prior.Text != request.Text) throw new HubException(HubError.OperationConflict);
            return prior;
        }
        if (history.Depth >= history.HopLimit) throw Reject(turn, HubError.HopBudgetExceeded);
        if (history.Chain.Remaining == 0 || history.Sent.Count >= history.MessageLimit)
            throw Reject(turn, HubError.MessageBudgetExceeded);
        var now = clock.GetUtcNow();
        if (!rate.TryConsume(scope.Principal, target, now)) throw Reject(turn, HubError.RateLimited);

        var message = new HubMessage(NewId(), scope.Principal, target, request.Text, scope.TurnId,
            history.Chain.Id, history.Cause ?? scope.TurnId, history.Depth + 1, now);
        var sent = Record(HubEventKind.MessageSent, message, scope, message.CausationId, now);
        var delivered = Record(HubEventKind.MessageDelivered, message, scope, sent.Id, now);
        var delivery = new Delivery(message, history.Chain, history.HopLimit, delivered.Id);
        deliveries.Add(message.Id, delivery);
        if (!inboxes.TryGetValue(target, out var inbox)) inboxes.Add(target, inbox = []);
        inbox.Add(delivery);
        history.Sent.Add(request.OperationId, message);
        history.Chain.Remaining--;
        return message;
    }

    private HubEvent Record(HubEventKind kind, HubMessage message, HubScope scope, string cause, DateTimeOffset at)
    {
        var entry = new HubEvent(NewId(), kind, message.Id, scope.Principal, scope.TurnId, message.RootCauseId, cause, at);
        events.Add(entry);
        return entry;
    }

    private static int RemainingHops(Turn turn) => Math.Max(0, turn.History.HopLimit - turn.History.Depth);

    private static int RemainingMessages(Turn turn) => Math.Max(0, Math.Min(turn.History.Chain.Remaining,
        turn.History.MessageLimit - turn.History.Sent.Count));

    private HubException Reject(Turn turn, HubError reason)
    {
        if (turn.History.Reported.Add(reason))
            events.Add(new HubEvent(NewId(), HubEventKind.DeliveryRejected, null, turn.Scope.Principal,
                turn.Scope.TurnId, turn.History.Chain.Id, turn.History.Cause ?? turn.Scope.TurnId, clock.GetUtcNow(), reason));
        return reason is HubError.MessageBudgetExceeded or HubError.HopBudgetExceeded
            ? new HubException(reason)
            {
                RemainingMessageBudget = RemainingMessages(turn),
                RemainingHopBudget = RemainingHops(turn),
            }
            : new HubException(reason);
    }

    private IReadOnlyList<HubMessage> Read(HubPrincipal who, int limit)
    {
        if (limit is < 1 or > 100) throw new HubException(HubError.InvalidRequest);
        return inboxes.TryGetValue(who, out var inbox)
            ? inbox.Where(d => !d.Acknowledged).Take(limit).Select(d => d.Message).ToArray() : [];
    }

    private void Ack(HubScope scope, string id)
    {
        if (!ValidId(id)) throw new HubException(HubError.InvalidRequest);
        if (!deliveries.TryGetValue(id, out var item) || item.Message.To != scope.Principal)
            throw new HubException(HubError.Forbidden);
        if (item.Acknowledged) return;
        Record(HubEventKind.MessageRead, item.Message, scope, item.DeliveredEventId, clock.GetUtcNow());
        item.Acknowledged = true;
    }

    private sealed class Endpoint(HubGateway hub, Turn turn) : IHubTurnEndpoint
    {
        public HubScope WhoAmI() => hub.Apply(turn, HubPermissions.None, () => turn.Scope with
        {
            HopBudget = RemainingHops(turn),
            MessageBudget = RemainingMessages(turn),
            PeerIds = turn.Scope.Permissions.HasFlag(HubPermissions.Discover)
                ? hub.Peers(turn.Scope).Select(p => p.Identity.AgentId).ToArray() : []
        });
        public IReadOnlyList<HubPeer> ListPeers() => hub.Apply(turn, HubPermissions.Discover, () => hub.Peers(turn.Scope).ToArray());
        public HubMessage Send(HubSendRequest request) => hub.Apply(turn, HubPermissions.Send, () => hub.Send(turn, request));
        public IReadOnlyList<HubMessage> ReadInbox(int limit = 50) => hub.Apply(turn, HubPermissions.ReadInbox, () => hub.Read(turn.Scope.Principal, limit));
        public void Acknowledge(string messageId) => hub.Apply(turn, HubPermissions.ReadInbox, () =>
        {
            hub.Ack(turn.Scope, messageId);
            return true;
        });
    }

    private static bool ValidId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
    private static string NewId() => Guid.NewGuid().ToString("N");
    private sealed record Turn(HubScope Scope, TurnHistory History, CancellationToken Cancellation);
    private sealed class Chain(string id, int remaining)
    {
        public string Id { get; } = id;
        public int Remaining { get; set; } = remaining;
    }
    private sealed class TurnHistory(string sessionId, string? cause, Chain chain, int depth, int hopLimit, int messageLimit)
    {
        public string SessionId { get; } = sessionId;
        public string? Cause { get; } = cause;
        public Chain Chain { get; } = chain;
        public int Depth { get; } = depth;
        public int HopLimit { get; set; } = hopLimit;
        public int MessageLimit { get; set; } = messageLimit;
        public int Attempt { get; set; }
        public Dictionary<string, HubMessage> Sent { get; } = new(StringComparer.Ordinal);
        public HashSet<HubError> Reported { get; } = [];
    }
    private sealed record Delivery(HubMessage Message, Chain Chain, int HopLimit, string DeliveredEventId)
    {
        public bool Acknowledged { get; set; }
    }
}
