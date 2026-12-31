namespace PuddingRuntime.Services;

/// <summary>
/// Bounded session-scoped park for in-flight or prepared background compaction candidates.
/// Allows a candidate prepared during one turn to survive normal turn completion and commit
/// at a safe request boundary in a subsequent turn, preventing repeated
/// <c>candidate_owner_disposed</c> cancellations on short multi-turn sessions.
/// </summary>
internal sealed class WarmPrefixCandidateRegistry<TBoundary, TResult>(
    int maxEntries = 64, TimeSpan? parkedTtl = null, TimeProvider? clock = null) : IAsyncDisposable
{
    private sealed record Entry(
        string CompactionId,
        BackgroundCompactionCandidate<TBoundary, TResult> Candidate,
        DateTimeOffset ParkedAtUtc);

    private readonly Dictionary<string, Entry> _parked = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _parkedTtl = parkedTtl ?? TimeSpan.FromMinutes(30);

    internal int Count { get { lock (_sync) return _parked.Count; } }

    internal async ValueTask<(string CompactionId, BackgroundCompactionCandidate<TBoundary, TResult> Candidate)?> TryTakeAsync(
        string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        List<BackgroundCompactionCandidate<TBoundary, TResult>>? toDispose = null;
        Entry? taken = null;
        lock (_sync)
        {
            toDispose = CollectExpiredLocked();
            if (_parked.Remove(sessionId, out var entry))
            {
                if (entry.Candidate.Completion.IsCompleted)
                {
                    (toDispose ??= []).Add(entry.Candidate);
                }
                else
                {
                    taken = entry;
                }
            }
        }
        await DisposeAllAsync(toDispose).ConfigureAwait(false);
        return taken is null ? null : (taken.CompactionId, taken.Candidate);
    }

    internal async ValueTask ParkAsync(
        string sessionId,
        string compactionId,
        BackgroundCompactionCandidate<TBoundary, TResult> candidate)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || maxEntries <= 0 || candidate.Completion.IsCompleted)
        {
            await candidate.DisposeAsync().ConfigureAwait(false);
            return;
        }

        List<BackgroundCompactionCandidate<TBoundary, TResult>>? toDispose = null;
        lock (_sync)
        {
            toDispose = CollectExpiredLocked();
            if (_parked.Remove(sessionId, out var existing))
                (toDispose ??= []).Add(existing.Candidate);

            while (_parked.Count >= maxEntries)
            {
                var oldestKey = _parked.MinBy(pair => pair.Value.ParkedAtUtc).Key;
                if (_parked.Remove(oldestKey, out var evicted))
                    (toDispose ??= []).Add(evicted.Candidate);
                else
                    break;
            }

            _parked[sessionId] = new(compactionId, candidate, _clock.GetUtcNow());
        }

        await DisposeAllAsync(toDispose).ConfigureAwait(false);
    }

    internal ValueTask SweepExpiredAsync()
    {
        List<BackgroundCompactionCandidate<TBoundary, TResult>>? expired;
        lock (_sync) expired = CollectExpiredLocked();
        return DisposeAllAsync(expired);
    }

    internal async ValueTask DiscardAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        Entry? removed = null;
        lock (_sync) _parked.Remove(sessionId, out removed);
        if (removed is not null)
            await removed.Candidate.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        List<BackgroundCompactionCandidate<TBoundary, TResult>> toDispose;
        lock (_sync)
        {
            toDispose = _parked.Values.Select(e => e.Candidate).ToList();
            _parked.Clear();
        }
        await DisposeAllAsync(toDispose).ConfigureAwait(false);
    }

    private List<BackgroundCompactionCandidate<TBoundary, TResult>>? CollectExpiredLocked()
    {
        if (_parked.Count == 0) return null;
        var now = _clock.GetUtcNow();
        List<BackgroundCompactionCandidate<TBoundary, TResult>>? expired = null;
        foreach (var (key, entry) in _parked.ToArray())
        {
            if (entry.Candidate.Completion.IsCompleted || now - entry.ParkedAtUtc >= _parkedTtl)
            {
                _parked.Remove(key);
                (expired ??= []).Add(entry.Candidate);
            }
        }
        return expired;
    }

    private static async ValueTask DisposeAllAsync(List<BackgroundCompactionCandidate<TBoundary, TResult>>? list)
    {
        if (list is null) return;
        foreach (var candidate in list)
            await candidate.DisposeAsync().ConfigureAwait(false);
    }
}
