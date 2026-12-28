using System.Net;

namespace PuddingMcpServer;

/// <summary>Reserve before authentication so parallel bad requests share the same bounded budget.</summary>
internal sealed class McpAuthFailureLimiter(TimeProvider clock)
{
    private const int MaxSources = 4096;
    private const int MaxFailures = 10;
    private readonly Dictionary<IPAddress, SourceBudget> _sources = [];
    private long _start = clock.GetTimestamp();

    internal sealed class SourceBudget(IPAddress source)
    {
        public IPAddress Source { get; } = source;
        public int Count { get; set; }
    }

    public bool TryStart(IPAddress source, out SourceBudget? budget)
    {
        lock (_sources)
        {
            var now = clock.GetTimestamp();
            if (clock.GetElapsedTime(_start, now) >= TimeSpan.FromMinutes(1))
            {
                _start = now;
                _sources.Clear();
            }
            if (!_sources.TryGetValue(source, out budget))
            {
                if (_sources.Count >= MaxSources) return false;
                _sources[source] = budget = new(source);
            }
            if (budget.Count >= MaxFailures) return false;
            budget.Count++;
            return true;
        }
    }

    public void Release(SourceBudget budget)
    {
        lock (_sources)
        {
            if (_sources.GetValueOrDefault(budget.Source) == budget && --budget.Count == 0)
                _sources.Remove(budget.Source);
        }
    }
}
