using System.Collections.Concurrent;
using System.Text.Json;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

/// <summary>Durable internal queue. Never shares the external MCP recipient namespace or binding validator.</summary>
public sealed class HubSteeringInbox(string directory)
{
    private readonly HubInboxCoordinator store = new(directory);
    private readonly ConcurrentDictionary<HubPrincipal, Channel> active = new();
    private static string Mailbox(HubPrincipal who) => JsonSerializer.Serialize(new[] { who.ActorId, who.AgentId });

    public async Task<string> EnqueueAsync(HubPrincipal target, string? session, string? turn,
        HubInterjection item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.SourceAgentId)) throw new HubException(HubError.InvalidRequest);
        var pending = await store.AppendPendingAsync(new(item.SteeringId, target.WorkspaceId, Mailbox(target),
            item.SourceAgentId, JsonSerializer.Serialize(item), item.SteeringId, DateTimeOffset.UtcNow), ct);
        if (!pending) return "delivered";
        if (active.TryGetValue(target, out var channel)) channel.Signal();
        return IsLive(target, session, turn, item.SourceAgentId) ? "queued_for_tool_piggyback" : "queued_in_inbox";
    }

    public async Task<string> EnqueueHumanAsync(HubPrincipal target, string session, string turn,
        string id, string message, CancellationToken ct)
    {
        if (!active.TryGetValue(target, out var channel) || channel.Scope.SessionId != session ||
            channel.Scope.TurnId != turn)
            throw new InvalidOperationException("当前会话没有可接收插话的命令行助手，请稍后重试或在下一轮发送。");
        var item = new HubInterjection(id, null, message, null);
        var pending = await store.AppendPendingAsync(new(id, target.WorkspaceId, Mailbox(target), "",
            JsonSerializer.Serialize(item), id, DateTimeOffset.UtcNow) { TargetSessionId = session }, ct);
        if (!pending) return "delivered";
        channel.Signal();
        return active.GetValueOrDefault(target) == channel ? "queued_for_tool_piggyback" : "queued_in_inbox";
    }

    public bool IsLive(HubPrincipal target, string? session, string? turn, string sender) =>
        active.TryGetValue(target, out var channel) && channel.Scope.SessionId == session &&
        channel.Scope.TurnId == turn && channel.Scope.PeerIds.Contains(sender);

    public Channel Open(HubScope scope)
    {
        var channel = new Channel(this, scope);
        if (!active.TryAdd(scope.Principal, channel)) throw new HubException(HubError.TurnBusy);
        return channel;
    }

    public sealed class Channel : IDisposable
    {
        private readonly HubSteeringInbox owner;
        private readonly HashSet<string> claimed = new(StringComparer.Ordinal);
        // Always check disk on mount. After that the single Core writer wakes this turn on append.
        private int dirty = 1;
        public bool NeedsRead => Volatile.Read(ref dirty) != 0;
        internal void Signal() => Volatile.Write(ref dirty, 1);
        internal HubScope Scope { get; }
        internal Channel(HubSteeringInbox owner, HubScope scope) => (this.owner, Scope) = (owner, scope);

        public void Dispose() => owner.active.TryRemove(new KeyValuePair<HubPrincipal, Channel>(Scope.Principal, this));

        // The prompt, reverse tool path and Hub pipe can overlap. Reserve once per turn and
        // acknowledge only after handoff. Failed writes remain on disk for the next main turn.
        public async Task<InterjectionBatch?> TakeAsync(IReadOnlyCollection<string> visible, CancellationToken ct)
        {
            var who = Scope.Principal;
            var key = Mailbox(who);
            bool Eligible(HubInboxEntry e)
            {
                lock (claimed)
                {
                    if (claimed.Contains(e.Id)) return false;
                    if (e.TargetSessionId != null) return e.TargetSessionId == Scope.SessionId;
                    if (!Scope.PeerIds.Contains(e.FromAgentId)) return false;
                    if (visible.Contains(e.FromAgentId)) return true;
                    Signal(); // Visibility may change before the next tool call.
                    return false;
                }
            }
            if (Interlocked.Exchange(ref dirty, 0) == 0) return null;
            HubInboxEntry[] entries;
            try { entries = await owner.store.PendingAsync(who.WorkspaceId, key, Eligible, ct); }
            catch { Signal(); throw; }
            if (entries.Length == HubInboxCoordinator.PendingBatchSize) Signal();
            if (entries.Length == 0) return null;
            lock (claimed)
            {
                if (owner.active.GetValueOrDefault(who) != this) return null;
                var batch = entries.Where(e => !claimed.Contains(e.Id))
                    .Select(e => JsonSerializer.Deserialize<HubInterjection>(e.Text)!).ToArray();
                if (batch.Length == 0) return null;
                var ids = batch.Select(item => item.SteeringId).ToArray();
                claimed.UnionWith(ids);
                return new(batch, () => owner.store.AckAsync(who.WorkspaceId, key, ids));
            }
        }
    }
}
