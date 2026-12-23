using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Lightweight in-memory observability tracker for <c>search_tools</c>.
/// Tracks zero-hit queries, repeated queries within a session, and search-to-call conversion.
/// All emissions use structured <c>[SearchTools:Obs]</c> log lines so they can be aggregated
/// directly from system logs without adding database writes or affecting execution latency.
/// </summary>
internal static class SearchToolsTelemetry
{
    private const int MaxTrackedSessions = 512;

    private sealed class SessionStats
    {
        public readonly object Gate = new();
        public readonly HashSet<string> SeenQueries = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> LoadedToolIds = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> CalledToolIds = new(StringComparer.OrdinalIgnoreCase);
        public long LastTouchedTicks = Environment.TickCount64;
    }

    private static readonly ConcurrentDictionary<string, SessionStats> Sessions = new(StringComparer.Ordinal);

    internal readonly record struct SearchObservation(
        bool IsZeroHit,
        bool IsRepeat,
        int HitCount,
        int LoadedCount,
        int CalledCount);

    internal static SearchObservation RecordSearch(
        string? sessionId,
        string action,
        string? query,
        IReadOnlyList<string> loadedToolIds,
        ILogger? logger)
    {
        var hitCount = loadedToolIds.Count;
        var isZeroHit = action.Equals("search", StringComparison.OrdinalIgnoreCase) && hitCount == 0;
        var normalizedQuery = query?.Trim() ?? string.Empty;

        var isRepeat = false;
        var loadedCount = hitCount;
        var calledCount = 0;

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var stats = GetOrCreate(sessionId);
            lock (stats.Gate)
            {
                stats.LastTouchedTicks = Environment.TickCount64;
                if (action.Equals("search", StringComparison.OrdinalIgnoreCase) && normalizedQuery.Length > 0)
                    isRepeat = !stats.SeenQueries.Add(normalizedQuery);
                foreach (var id in loadedToolIds)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                        stats.LoadedToolIds.Add(id);
                }
                loadedCount = stats.LoadedToolIds.Count;
                calledCount = stats.CalledToolIds.Count;
            }
        }

        if (isZeroHit)
        {
            logger?.LogWarning(
                "[SearchTools:Obs] event=zero_hit session={Session} action={Action} query={Query} isRepeat={IsRepeat}",
                sessionId ?? "(none)",
                action,
                normalizedQuery,
                isRepeat);
        }
        else if (isRepeat)
        {
            logger?.LogInformation(
                "[SearchTools:Obs] event=repeat_search session={Session} action={Action} query={Query} hitCount={HitCount} loadedTools={LoadedTools}",
                sessionId ?? "(none)",
                action,
                normalizedQuery,
                hitCount,
                string.Join(",", loadedToolIds));
        }
        else
        {
            logger?.LogInformation(
                "[SearchTools:Obs] event=search session={Session} action={Action} query={Query} hitCount={HitCount} loadedTools={LoadedTools}",
                sessionId ?? "(none)",
                action,
                normalizedQuery,
                hitCount,
                string.Join(",", loadedToolIds));
        }

        return new SearchObservation(isZeroHit, isRepeat, hitCount, loadedCount, calledCount);
    }

    internal static bool RecordToolCalled(string? sessionId, string? toolId, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(sessionId)
            || string.IsNullOrWhiteSpace(toolId)
            || toolId.Equals(ToolExposurePlanner.SearchToolId, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Sessions.TryGetValue(sessionId, out var stats))
            return false;

        int loadedCount;
        int calledCount;
        lock (stats.Gate)
        {
            stats.LastTouchedTicks = Environment.TickCount64;
            if (!stats.LoadedToolIds.Contains(toolId) || !stats.CalledToolIds.Add(toolId))
                return false;
            loadedCount = stats.LoadedToolIds.Count;
            calledCount = stats.CalledToolIds.Count;
        }

        var conversionRate = loadedCount == 0 ? 0d : (double)calledCount / loadedCount;
        logger?.LogInformation(
            "[SearchTools:Obs] event=converted session={Session} tool={Tool} loadedCount={LoadedCount} calledCount={CalledCount} conversionRate={ConversionRate:F2}",
            sessionId,
            toolId,
            loadedCount,
            calledCount,
            conversionRate);
        return true;
    }

    internal static void ResetForTests() => Sessions.Clear();

    private static SessionStats GetOrCreate(string sessionId)
    {
        if (Sessions.Count > MaxTrackedSessions)
        {
            var cutoff = Sessions
                .OrderBy(pair => pair.Value.LastTouchedTicks)
                .Take(MaxTrackedSessions / 4)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var key in cutoff)
                Sessions.TryRemove(key, out _);
        }

        return Sessions.GetOrAdd(sessionId, _ => new SessionStats());
    }
}
