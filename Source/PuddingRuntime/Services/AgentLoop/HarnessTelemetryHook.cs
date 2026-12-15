using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingHarnessAudit;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>Installs one observer per loop. No tool or provider payload enters the queue.</summary>
public sealed class HarnessTelemetryHook : IAgentLoopHook, IDisposable, IAsyncDisposable
{
    private readonly Channel<HarnessTurn> _queue = Channel.CreateBounded<HarnessTurn>(
        new BoundedChannelOptions(256) { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task _drain;
    private readonly Dictionary<(string Session, string? Provider, string? Model), PromptPrefixSnapshot> _prefixes = [];
    private readonly string? _root;
    private long _dropped;

    public HarnessTelemetryHook(PuddingDataPaths? paths = null)
    {
        _root = paths?.DataRoot;
        _drain = DrainAsync();
    }

    internal long Dropped => Interlocked.Read(ref _dropped);

    public Task OnLoopStartAsync(AgentLoopContext context, CancellationToken ct = default)
    {
        if (_root != null && context.Timings is { Audit: null } timings)
        {
            var key = (context.SessionId, context.ProviderId, context.ModelId);
            var audit = new HarnessTurnCollector(key.SessionId, key.ProviderId, key.ModelId, turn =>
            {
                if (timings.Audit?.LastPrefix is { } prefix)
                {
                    lock (_prefixes)
                    {
                        if (_prefixes.Count >= 512 && !_prefixes.ContainsKey(key)) _prefixes.Remove(_prefixes.Keys.First());
                        _prefixes[key] = prefix;
                    }
                }
                Enqueue(turn);
            });
            lock (_prefixes) audit.LastPrefix = _prefixes.GetValueOrDefault(key);
            timings.Audit = audit;
        }
        return Task.CompletedTask;
    }

    public Task OnLoopCompleteAsync(AgentLoopContext context, string finalMessage, AgentLoopStopReason stopReason,
        CancellationToken ct = default)
    {
        // Streaming can still be downgraded after this callback. Freeze only on scope disposal.
        context.Audit?.Stop(stopReason);
        return Task.CompletedTask;
    }

    public Task OnCancelledAsync(AgentLoopContext context, CancellationToken ct = default)
    {
        context.Audit?.Stop(AgentLoopStopReason.Cancelled);
        return Task.CompletedTask;
    }

    internal void Enqueue(HarnessTurn turn)
    {
        if (!_queue.Writer.TryWrite(turn)) Interlocked.Increment(ref _dropped);
    }

    private async Task DrainAsync()
    {
        await foreach (var turn in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var directory = Path.Combine(_root!, "telemetry");
                Directory.CreateDirectory(directory);
                var day = turn.CompletedAt.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                await File.AppendAllTextAsync(Path.Combine(directory, $"harness-{day}.jsonl"),
                    JsonSerializer.Serialize(turn, HarnessTurn.Json) + "\n", new UTF8Encoding(false)).ConfigureAwait(false);
            }
            catch (Exception) { Interlocked.Increment(ref _dropped); }
        }
    }

    public void Dispose() => _queue.Writer.TryComplete();

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _drain.ConfigureAwait(false);
    }
}
