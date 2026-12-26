using System.Text.Json;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

public sealed record HubSubscriber(HubPrincipal Who, string SessionId, string CommandId,
    string ProviderId, string BindingRevision);
public sealed record HubEventSubscription(string Id, HubSubscriber Owner, string Event, string? PeerId,
    long? After, DateTimeOffset ExpiresAt)
{
    public const string PeerIdle = "peer_idle";
    public const string BoardUpdated = "board_updated";
    public string RequestId => "hub-event-" + Id;
}

/// <summary>Bounded one-shot watches. The same request ID survives a crash between acceptance and removal.</summary>
public sealed class HubEventSubscriptions(string path, TimeProvider? time = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private HubEventSubscription[]? snapshot;

    public void NotifyChange()
    {
        lock (signal)
            if (signal.CurrentCount == 0) signal.Release();
    }

    public Task<bool> WaitForChangeAsync(TimeSpan timeout, CancellationToken ct) => signal.WaitAsync(timeout, ct);

    private async Task<HubEventSubscription[]> LoadAsync(CancellationToken ct)
    {
        snapshot ??= File.Exists(path)
            ? JsonSerializer.Deserialize<HubEventSubscription[]>(await File.ReadAllBytesAsync(path, ct))
                ?? throw new InvalidDataException() : [];
        var now = clock.GetUtcNow();
        if (snapshot.Any(s => s.ExpiresAt <= now)) await SaveAsync(snapshot.Where(s => s.ExpiresAt > now), ct);
        return snapshot;
    }

    private async Task SaveAsync(IEnumerable<HubEventSubscription> items, CancellationToken ct)
    {
        var next = items.ToArray();
        await HubJsonFile.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(next), ct);
        snapshot = next;
    }

    public async Task<HubEventSubscription[]> PendingAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return [.. await LoadAsync(ct)]; }
        finally { gate.Release(); }
    }

    public async Task<HubEventSubscription> SubscribeAsync(HubSubscriber owner, string kind, string? peerId,
        long? after, int ttlSeconds, CancellationToken ct)
    {
        if (ttlSeconds is < 30 or > 86400 || kind switch
            {
                HubEventSubscription.PeerIdle => string.IsNullOrWhiteSpace(peerId) || peerId == owner.Who.AgentId || after != null,
                HubEventSubscription.BoardUpdated => peerId != null || after is null or < 0,
                _ => true
            }) throw new HubException(HubError.InvalidRequest);
        await gate.WaitAsync(ct);
        try
        {
            var active = await LoadAsync(ct);
            var owned = active.Where(s => s.Owner.Who == owner.Who).ToArray();
            var old = owned.FirstOrDefault(s => s.Event == kind && s.PeerId == peerId);
            // A retry without an explicit cursor must not advance past an intervening announcement.
            if (old?.Owner == owner) return old;
            if (old == null && owned.Length >= 8) throw new HubException(HubError.RateLimited);
            var sub = new HubEventSubscription(Guid.NewGuid().ToString("N"), owner, kind, peerId, after,
                clock.GetUtcNow().AddSeconds(ttlSeconds));
            await SaveAsync(active.Where(s => s != old).Append(sub), ct);
            NotifyChange();
            return sub;
        }
        finally { gate.Release(); }
    }

    public Task<bool> CancelAsync(HubPrincipal who, string id, CancellationToken ct) =>
        ConsumeAsync(who, id, null, ct);

    // Serialize cancellation with the final, idempotent enqueue, never with the readiness checks.
    public async Task<bool> ConsumeAsync(HubPrincipal who, string id,
        Func<HubEventSubscription, CancellationToken, Task>? enqueue, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var active = await LoadAsync(ct);
            var sub = active.FirstOrDefault(s => s.Id == id && s.Owner.Who == who);
            if (sub == null) return false;
            if (enqueue != null) await enqueue(sub, ct);
            await SaveAsync(active.Where(s => s != sub), ct);
            return true;
        }
        finally { gate.Release(); }
    }
}
