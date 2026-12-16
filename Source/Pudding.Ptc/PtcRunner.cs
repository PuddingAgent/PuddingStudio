using System.Text;
using System.Text.Json;
using Pudding.Ptc.Windows;

namespace Pudding.Ptc;

/// <summary>Only the isolated backend is publicly constructible. The caller owns the dispatch budget.</summary>
public sealed class PtcRunner
{
    private readonly Func<CancellationToken, IPtcWire> _launch;
    private readonly SemaphoreSlim _programs = new(2, 2);
    private readonly SemaphoreSlim _bodies = new(8, 8);

    public PtcRunner(string packageDirectory)
    {
        if (!Path.IsPathFullyQualified(packageDirectory))
            throw new ArgumentException("An absolute private worker package path is required.");
        _launch = token => OperatingSystem.IsWindows()
            ? IsolatedProcess.Start(packageDirectory, token)
            : throw new PlatformNotSupportedException();
    }

    internal PtcRunner(Func<CancellationToken, IPtcWire> launch) => _launch = launch;

    public async Task<PtcResult> RunAsync(PtcProgram program, IPtcCallHost host, CancellationToken ct = default)
    {
        program.Limits.Validate();
        if (string.IsNullOrWhiteSpace(program.RootCallId) || string.IsNullOrWhiteSpace(program.Code) ||
            Encoding.UTF8.GetByteCount(program.Code) > program.Limits.ProgramBytes)
            return Empty(PtcStatus.InvalidArguments);
        if (ct.IsCancellationRequested) return Empty(PtcStatus.Cancelled);
        var remaining = program.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return Empty(PtcStatus.Timeout);
        if (!program.Budget.TrySpend()) return Empty(PtcStatus.BudgetExceeded);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, program.Limits.TimeoutMs)));
        var token = timeout.Token;
        bool entered = false;
        try
        {
            await _programs.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            using var wire = await Task.Run(() => _launch(token), token).ConfigureAwait(false);
            using var registration = token.Register(wire.Stop);
            var run = new PtcDispatch(program, host, wire, _bodies);
            var result = await run.RunAsync(token).ConfigureAwait(false);
            if (result.Status == PtcStatus.Cancelled && !ct.IsCancellationRequested && token.IsCancellationRequested)
                return result with { Status = PtcStatus.Timeout };
            return result;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return Empty(ct.IsCancellationRequested ? PtcStatus.Cancelled : PtcStatus.Timeout);
        }
        catch (Exception) { return Empty(PtcStatus.Unavailable); }
        finally { if (entered) _programs.Release(); }
    }

    private static PtcResult Empty(PtcStatus status) => new(status, [], false, 0, 0, 0, 0);
}

internal sealed class PtcDispatch(PtcProgram program, IPtcCallHost host, IPtcWire wire, SemaphoreSlim slots)
{
    private sealed class PtcEntry(PtcCall call)
    {
        internal PtcCall Call { get; } = call;
        internal PtcBinding Binding { get; set; } = null!;
        internal string Fingerprint { get; set; } = "";
        internal IPtcTicket? PtcTicket { get; set; }
        internal Task<PtcReply>? Body { get; set; }
        internal bool Exclusive { get; set; }
        internal bool Committed { get; set; }
    }

    private readonly Queue<PtcEntry> _pending = new(), _started = new();
    private readonly List<JsonElement> _output = [];
    private int _attempts, _starts, _failures, _peak, _valueBytes, _inspectBytes = 2;
    private bool _truncated;
    private Task<JsonElement>? _reading;
    private Task? _callback;
    private PtcLimits Limits => program.Limits;

    public async Task<PtcResult> RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        PtcStatus status;
        try { status = await DriveAsync(stop.Token).ConfigureAwait(false); }
        catch (PtcRejection e) { status = e.Status; }
        catch (Exception) when (ct.IsCancellationRequested) { status = PtcStatus.Cancelled; }
        catch (Exception e) when (e is JsonException or InvalidDataException or EndOfStreamException)
        { status = PtcStatus.ProtocolError; }
        catch (Exception) { status = PtcStatus.HostError; }

        wire.Stop();
        using var cleanup = new CancellationTokenSource(Limits.DrainMs);
        bool drained;
        try
        {
            await stop.CancelAsync().WaitAsync(cleanup.Token).ConfigureAwait(false);
            drained = await DrainAsync(status, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception) { drained = false; }
        if (!drained) status = PtcStatus.DrainIncomplete;
        var keep = status is PtcStatus.Ok or PtcStatus.Partial;
        return new(status, keep ? _output.ToArray() : [], keep && _truncated, _attempts, _starts, _failures, _peak);
    }

    private async Task<PtcStatus> DriveAsync(CancellationToken ct)
    {
        var ready = await wire.ReadAsync(ct).WaitAsync(ct).ConfigureAwait(false);
        PtcProtocol.Require(ready, "type", "version");
        if (PtcProtocol.Text(ready, "type") != "ready" || ready.GetProperty("version").GetRawText() != "1")
            throw new InvalidDataException();
        await wire.WriteAsync(new { type = "start", version = PtcProtocol.Version, code = program.Code,
            names = program.Catalog.Names }, ct).WaitAsync(ct).ConfigureAwait(false);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            while (_started.TryPeek(out var head) && head.Body!.IsCompleted)
            {
                var result = await head.Body.ConfigureAwait(false);
                var terminal = await CommitAsync(head, result, ct).ConfigureAwait(false);
                _started.Dequeue();
                if (terminal is not null) return terminal.Value;
            }
            await LaunchReadyAsync(ct).ConfigureAwait(false);
            _reading ??= wire.ReadAsync(ct);
            var running = _started.Select(e => e.Body!).Where(t => !t.IsCompleted).Cast<Task>().ToList();
            if (_started.TryPeek(out var next) && next.Body!.IsCompleted) continue;
            if (!_reading.IsCompleted)
            {
                running.Add(_reading);
                await Task.WhenAny(running).WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            var frame = await _reading.ConfigureAwait(false);
            _reading = null;
            switch (PtcProtocol.Text(frame, "type"))
            {
                case "call":
                    PtcProtocol.Require(frame, "type", "seq", "name", "args");
                    if (frame.GetProperty("seq").GetRawText() != (_attempts + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new InvalidDataException();
                    if (_attempts >= Limits.MaxCalls || !program.Budget.TrySpend()) return PtcStatus.BudgetExceeded;
                    var entry = new PtcEntry(new(program.RootCallId, Guid.NewGuid(), ++_attempts,
                        PtcProtocol.Text(frame, "name"), frame.GetProperty("args")));
                    _pending.Enqueue(entry);
                    _callback = host.AcceptedAsync(entry.Call, ct).AsTask();
                    await _callback.WaitAsync(ct).ConfigureAwait(false);
                    entry.Binding = program.Catalog.Get(entry.Call.Name);
                    var args = entry.Call.Arguments;
                    if (args.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(args.GetRawText()) > Limits.ArgumentBytes ||
                        !entry.Binding.Input.Accepts(args)) return PtcStatus.InvalidArguments;
                    entry.Fingerprint = Fingerprint(entry.Call);
                    break;
                case "inspect":
                    PtcProtocol.Require(frame, "type", "value");
                    var value = frame.GetProperty("value");
                    int bytes = Encoding.UTF8.GetByteCount(value.GetRawText()) + (_output.Count == 0 ? 0 : 1);
                    if (bytes > Limits.InspectBytes - _inspectBytes || _output.Count >= 128) _truncated = true;
                    if (!_truncated) { _output.Add(value); _inspectBytes += bytes; }
                    break;
                case "finish":
                    PtcProtocol.Require(frame, "type", "ok");
                    if (_pending.Count != 0 || _started.Count != 0) return PtcStatus.UnfinishedCalls;
                    if (frame.GetProperty("ok").ValueKind == JsonValueKind.False) return PtcStatus.Failed;
                    if (frame.GetProperty("ok").ValueKind != JsonValueKind.True) throw new InvalidDataException();
                    return _failures == 0 ? PtcStatus.Ok : _failures < _attempts ? PtcStatus.Partial : PtcStatus.Failed;
                default: throw new InvalidDataException();
            }
        }
    }

    private async Task LaunchReadyAsync(CancellationToken ct)
    {
        while (_pending.TryPeek(out var entry))
        {
            int live = _started.Count(x => !x.Body!.IsCompleted);
            if (live >= Limits.Parallelism || _started.Any(x => x.Exclusive || x.Fingerprint == entry.Fingerprint)) return;
            if (!entry.Binding.CanOverlap && _started.Count != 0) return;
            if (entry.PtcTicket is null)
            {
                var preparing = host.PrepareAsync(entry.Call, ct).AsTask();
                _callback = preparing;
                entry.PtcTicket = await preparing.WaitAsync(ct).ConfigureAwait(false);
            }
            entry.Exclusive = !entry.Binding.CanOverlap || !entry.PtcTicket.CanOverlap;
            if (entry.Exclusive && _started.Count != 0) return;
            ct.ThrowIfCancellationRequested();
            _pending.Dequeue();
            _started.Enqueue(entry);
            _starts++;
            _peak = Math.Max(_peak, live + 1);
            entry.Body = Task.Run(async () =>
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                try { ct.ThrowIfCancellationRequested(); return await entry.PtcTicket.ExecuteAsync(ct).ConfigureAwait(false); }
                finally { slots.Release(); }
            }, ct);
        }
    }

    private async Task<PtcStatus?> CommitAsync(PtcEntry entry, PtcReply reply, CancellationToken ct)
    {
        if (reply.Status == PtcStatus.Partial || !Enum.IsDefined(reply.Status))
            reply = new(PtcStatus.InvalidResult);
        if (reply.Status == PtcStatus.Ok)
        {
            if (reply.Value.ValueKind == JsonValueKind.Undefined || !entry.Binding.Output.Accepts(reply.Value))
                reply = new(PtcStatus.InvalidResult);
            else
            {
                int bytes = Encoding.UTF8.GetByteCount(reply.Value.GetRawText());
                if (bytes > Limits.ValueBytes || bytes > Limits.TotalValueBytes - _valueBytes)
                    reply = new(PtcStatus.OutputLimit);
                else _valueBytes += bytes;
            }
        }
        entry.Committed = true;
        _callback = host.CommitAsync(entry.Call, reply, ct).AsTask();
        await _callback.WaitAsync(ct).ConfigureAwait(false);
        if (reply.Status is not (PtcStatus.Ok or PtcStatus.DependencyWait or PtcStatus.HumanDecisionRequired))
            _failures++;
        if (reply.Status is not (PtcStatus.Ok or PtcStatus.Failed)) return reply.Status;
        object message = reply.Status == PtcStatus.Ok
            ? new { type = "result", seq = entry.Call.Ordinal, ok = true, value = reply.Value }
            : new { type = "result", seq = entry.Call.Ordinal, ok = false };
        await wire.WriteAsync(message, ct).WaitAsync(ct).ConfigureAwait(false);
        return null;
    }

    private async Task<bool> DrainAsync(PtcStatus status, CancellationToken ct)
    {
        bool complete = true;
        // Never overlap cleanup commits with a host callback that ignored cancellation.
        if (_callback is { IsCompleted: false } callback)
        {
            try { await callback.WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception) { if (!callback.IsCompleted) return false; }
        }
        foreach (var entry in _started.Concat(_pending))
        {
            if (entry.Committed) continue;
            if (entry.Body is { } body)
            {
                try { await body.WaitAsync(ct).ConfigureAwait(false); }
                catch (Exception) { if (!body.IsCompleted) complete = false; }
            }
            try
            {
                await host.CommitAsync(entry.Call, new(complete ? status : PtcStatus.DrainIncomplete), ct)
                    .AsTask().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) { complete = false; }
        }
        if (_reading is not null)
        {
            try { await _reading.WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception) { complete &= _reading.IsCompleted; }
        }
        return complete;
    }

    private static string Fingerprint(PtcCall call)
    {
        static object? Normalize(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.Object => v.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal)
                .ToDictionary(x => x.Name, x => Normalize(x.Value)),
            JsonValueKind.Array => v.EnumerateArray().Select(Normalize).ToArray(),
            _ => v
        };
        return call.Name + ":" + JsonSerializer.Serialize(Normalize(call.Arguments));
    }
}
