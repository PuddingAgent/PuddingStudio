using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

/// <summary>One rolling window for both directions of a pair, across turn endpoints.</summary>
public sealed class HubPairRateLimit
{
    private readonly int limit;
    private readonly TimeSpan window;
    private readonly Queue<((HubPrincipal, HubPrincipal) Pair, DateTimeOffset Time)> sends = [];
    private readonly Dictionary<(HubPrincipal, HubPrincipal), int> counts = [];

    public HubPairRateLimit(int limit = 10, TimeSpan? window = null)
    {
        this.limit = limit;
        this.window = window ?? TimeSpan.FromMinutes(1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.window, TimeSpan.Zero);
    }

    private static (HubPrincipal, HubPrincipal) Pair(HubPrincipal from, HubPrincipal to) =>
        string.CompareOrdinal(from.AgentId, to.AgentId) < 0 ? (from, to) : (to, from);

    // Under the sends lock, counts includes pending reservations. Only committed sends expire.
    private bool TryReserve((HubPrincipal, HubPrincipal) pair, DateTimeOffset now)
    {
        while (sends.TryPeek(out var first) && now - first.Time >= window)
            Release(sends.Dequeue().Pair);

        var count = counts.GetValueOrDefault(pair);
        if (count >= limit) return false;
        counts[pair] = count + 1;
        return true;
    }

    private void Release((HubPrincipal, HubPrincipal) pair)
    {
        if (--counts[pair] == 0) counts.Remove(pair);
    }

    internal bool TryConsume(HubPrincipal from, HubPrincipal to, DateTimeOffset now)
    {
        var pair = Pair(from, to);
        lock (sends)
        {
            if (!TryReserve(pair, now)) return false;
            sends.Enqueue((pair, now));
            return true;
        }
    }

    /// <summary>Reserve in both directions, run I/O outside the lock and charge only on success.</summary>
    public async Task RunWithReservationAsync(HubPrincipal from, HubPrincipal to, Func<Task> dispatch)
    {
        var pair = Pair(from, to);
        lock (sends)
            if (!TryReserve(pair, DateTimeOffset.UtcNow)) throw new HubException(HubError.RateLimited);

        try
        {
            await dispatch().ConfigureAwait(false);
        }
        catch
        {
            lock (sends) Release(pair);
            throw;
        }

        lock (sends) sends.Enqueue((pair, DateTimeOffset.UtcNow));
    }
}
