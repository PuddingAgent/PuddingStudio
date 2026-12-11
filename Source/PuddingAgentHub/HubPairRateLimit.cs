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

    internal bool TryConsume(HubPrincipal from, HubPrincipal to, DateTimeOffset now)
    {
        var pair = string.CompareOrdinal(from.AgentId, to.AgentId) < 0 ? (from, to) : (to, from);
        lock (sends)
        {
            while (sends.TryPeek(out var first) && now - first.Time >= window)
            {
                sends.Dequeue();
                if (--counts[first.Pair] == 0) counts.Remove(first.Pair);
            }
            var count = counts.GetValueOrDefault(pair);
            if (count >= limit) return false;
            counts[pair] = count + 1;
            sends.Enqueue((pair, now));
            return true;
        }
    }
}
