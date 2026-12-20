using System.Diagnostics;

namespace Pudding.TestCommon;

/// <summary>Framework-independent helpers shared by the capability and desktop suites.</summary>
public abstract class TestInfrastructure
{
    protected static string RepositoryRoot => RepoLayout.Root;

    protected static Task WaitUntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null)
        => TestWait.UntilAsync(condition, because, timeout);
}

public static class TestWait
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(10);

    public static async Task UntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null)
    {
        var budget = timeout ?? Default;
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) >= budget)
            {
                throw new TimeoutException($"Condition was not met within the test budget: {because}");
            }

            await Task.Delay(10).ConfigureAwait(false);
        }
    }
}

/// <summary>Advance the wall clock without changing the real timer used by watchdogs.</summary>
public sealed class TestTimeProvider : TimeProvider
{
    private long _offsetTicks;

    public override DateTimeOffset GetUtcNow() =>
        new(DateTimeOffset.UtcNow.UtcTicks + Interlocked.Read(ref _offsetTicks), TimeSpan.Zero);

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _offsetTicks, delta.Ticks);
}
