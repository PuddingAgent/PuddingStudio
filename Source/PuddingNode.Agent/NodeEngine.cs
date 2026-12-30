using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using PuddingCode.Diagnostics;
using PuddingNode.Protocol.V1;
using OperationId = PuddingExecution.Contracts.OperationId;

namespace PuddingNode.Agent;

/// <summary>One instance, one live lease. Operations outlive streams but never their lease.</summary>
internal sealed class NodeEngine : IAsyncDisposable
{
    private sealed class Operation(OperationReceipt receipt)
    {
        public OperationReceipt Receipt { get; } = receipt;
        public Queue<OutputChunk> Pending { get; } = new();
        public CancellationTokenSource? Cancel { get; set; }
        public Task Work { get; set; } = Task.CompletedTask;
        public bool Attached, Sent;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Operation> _ops = [];
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private readonly OperationJournal _journal;
    private readonly NodeExecutor _executor;
    private readonly TimeProvider _clock;
    private readonly ITimer _expiry;
    private readonly NodeMetricsSampler _metrics;
    private Capability[]? _refreshed;
    private Pong? _pong;
    private CapabilitiesSnapshot? _snapshot;
    private Task _probe = Task.CompletedTask;
    private Lease? _lease;
    private long _expires;
    private ulong _generation;
    private int _maxOps, _maxBytes, _frame, _queued;

    public NodeEngine(string directory, NodeExecutor executor, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _journal = new(directory, _clock);
        _executor = executor;
        _metrics = new(directory, _clock);
        _expiry = _clock.CreateTimer(_ => { lock (_gate) Expire(); }, null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static readonly string[] Supported = [.. NodeTools.Baseline, .. NodeTools.Cli, "file.grep"];

    private static void SplitProbes(IEnumerable<Capability> results, ICollection<Capability> facts, ICollection<string> keys)
    {
        foreach (var item in results)
        {
            if (item.Key.StartsWith("shell.", StringComparison.Ordinal) || item.Key == "tool.rg")
                keys.Add(item.Key);
            else facts.Add(item);
        }
    }

    public Hello Hello(IEnumerable<Capability> facts)
    {
        lock (_gate)
        {
            _journal.Purge();
            var hello = new Hello { Version = 1, SupportsProbes = true,
                ToolProtocolVersion = NodeTools.Version, SupportedTools = { Supported } };
            SplitProbes(_refreshed ?? facts, hello.Facts, hello.ProbeKeys);
            hello.ActiveOrRecentOps.Add(_journal.Recent());
            foreach (var op in _ops.Values)
            {
                var r = op.Receipt;
                if (r.Status == Status.Running)
                    hello.ActiveOrRecentOps.Add(new OperationSummary
                        { OpId = r.OpId, PayloadHash = r.PayloadHash, LastSeq = r.LastSeq, Status = r.Status });
            }
            return hello;
        }
    }

    public void Connect(ControlFrame frame)
    {
        lock (_gate)
        {
            if (frame.Generation == 0 || frame.HelloAck is not
                { Version: 1, MaxFrameBytes: >= 1024, MaxInFlightOps: > 0, HeartbeatSeconds: > 0 } limits ||
                limits.MaxQueuedBytes < limits.MaxFrameBytes) throw new InvalidDataException();
            _generation = frame.Generation;
            _pong = null;
            _snapshot = null;
            _maxOps = (int)Math.Min(32, limits.MaxInFlightOps);
            _maxBytes = (int)Math.Min(32 * 1024 * 1024, limits.MaxQueuedBytes);
            _frame = (int)Math.Min(4 * 1024 * 1024, limits.MaxFrameBytes);
            foreach (var op in _ops.Values)
            {
                // A lost final ACK must not consume one of the bounded slots forever.
                if (op.Cancel == null && op.Pending.Count == 0) _ops.Remove(op.Receipt.OpId);
                else op.Attached = op.Sent = false;
            }
        }
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private void Expire()
    {
        if (_lease == null) return;
        long now = Now;
        if (_expires > now)
        {
            _expiry.Change(TimeSpan.FromMilliseconds(Math.Min(900000, _expires - now)), Timeout.InfiniteTimeSpan);
            return;
        }
        StopLease();
    }

    // Ordinary transport loss is resumable. Only an explicit denial invalidates the lease.
    public Task RevokeAsync()
    {
        lock (_gate)
        {
            StopLease();
            return Task.WhenAll(_ops.Values.Select(op => op.Work));
        }
    }

    private void StopLease()
    {
        _lease = null;
        foreach (var op in _ops.Values) op.Cancel?.Cancel();
        _executor.CloseSessions();
    }

    private void UpdateLease(LeaseUpdate update)
    {
        if (update.Lease is not { } next || string.IsNullOrWhiteSpace(next.LeaseId) ||
            string.IsNullOrWhiteSpace(next.WorkspaceId) || string.IsNullOrWhiteSpace(next.SlotId))
            throw new InvalidDataException();
        if (update.Fenced && !next.Equals(_lease)) return;
        if (_lease != null && !_lease.Equals(next))
        {
            _expires = 0;
            Expire();
        }
        _lease = next.Clone();
        _expires = update.Fenced ? 0 : Math.Min(update.ExpiresUnixMs, Now + 900000);
        Expire();
    }

    public NodeFrame Heartbeat()
    {
        var metrics = _metrics.Snapshot();
        lock (_gate)
        {
            Expire();
            var beat = new Heartbeat { Metrics = metrics, ActiveRuns = (uint)_ops.Values.Count(op => op.Cancel != null) };
            if (_lease != null) beat.ActiveLeases.Add(_lease.Clone());
            return new() { Generation = _generation, Heartbeat = beat };
        }
    }

    private async Task ReprobeAsync(ulong generation, ulong seq, CancellationToken stream)
    {
        try
        {
            var facts = await _executor.ProbeAsync(stream);
            lock (_gate)
            {
                if (stream.IsCancellationRequested || generation != _generation) return;
                _refreshed = facts;
                _snapshot = new() { Seq = seq, SupportedTools = { Supported } };
                SplitProbes(facts, _snapshot.Facts, _snapshot.ProbeKeys);
                _wake.Writer.TryWrite(true);
            }
        }
        catch (OperationCanceledException) when (stream.IsCancellationRequested) { }
    }

    public void Receive(ControlFrame frame, CancellationToken stream = default)
    {
        lock (_gate)
        {
            if (frame.Generation != _generation || frame.CalculateSize() > _frame) throw new InvalidDataException();
            Expire();
            switch (frame.BodyCase)
            {
                case ControlFrame.BodyOneofCase.Ping:
                    _pong = new() { Seq = frame.Ping.Seq };
                    break;
                case ControlFrame.BodyOneofCase.Reprobe:
                    if (_probe.IsCompleted && _snapshot == null)
                        _probe = Task.Run(() => ReprobeAsync(frame.Generation, frame.Reprobe.Seq, stream));
                    break;
                case ControlFrame.BodyOneofCase.Lease: UpdateLease(frame.Lease); break;
                case ControlFrame.BodyOneofCase.Execute: Execute(frame.Execute); break;
                case ControlFrame.BodyOneofCase.Cancel:
                    _ops.GetValueOrDefault(frame.Cancel.OpId)?.Cancel?.Cancel();
                    break;
                case ControlFrame.BodyOneofCase.Resume:
                    if (Lookup(frame.Resume.OpId) is { } op && !op.Sent)
                    {
                        Advance(op, frame.Resume.AfterSeq);
                        op.Attached = true;
                    }
                    break;
                case ControlFrame.BodyOneofCase.Ack: Acknowledge(frame.Ack); break;
                default: throw new InvalidDataException();
            }
            _wake.Writer.TryWrite(true);
        }
    }

    private Operation? Lookup(string id)
    {
        if (_ops.TryGetValue(id, out var existing)) return existing;
        if (_journal.Find(id) is not { } receipt) return null;
        if (_ops.Count >= 64) throw new LimitException();
        return _ops[id] = new(receipt);
    }

    private void Execute(ExecuteCommand command)
    {
        if (!OperationId.IsValid(command.OpId) ||
            !SHA256.HashData(command.Payload.Span).AsSpan().SequenceEqual(command.PayloadHash.Span))
            throw new InvalidDataException("invalid_request");
        _journal.Purge();
        if (Lookup(command.OpId) is { } previous)
        {
            if (previous.Receipt.PayloadHash != command.PayloadHash) throw new InvalidDataException("invalid_request");
            previous.Attached = true;
            return;
        }
        if (_ops.Count >= 64) throw new LimitException();
        var op = new Operation(new() { OpId = command.OpId, PayloadHash = command.PayloadHash, Status = Status.Running })
            { Attached = true };
        _journal.Reserve(command);
        _ops.Add(command.OpId, op);
        ToolCall call;
        try { call = ToolCall.Parser.ParseFrom(command.Payload); }
        catch (InvalidProtocolBufferException) { Finish(op, Status.Failed, "invalid_request"); return; }
        if (_lease == null || !_lease.Equals(call.Lease))
        {
            Finish(op, Status.Failed, "node.lease_invalid");
            return;
        }
        if (_ops.Values.Count(o => o.Cancel != null) >= _maxOps)
        {
            Finish(op, Status.Failed, "node.busy");
            return;
        }
        if (call.DeadlineUnixMs != 0 && call.DeadlineUnixMs <= Now)
        {
            Finish(op, Status.Cancelled, "node.deadline");
            return;
        }
        var stop = op.Cancel = new();
        if (call.DeadlineUnixMs != 0)
            stop.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(call.DeadlineUnixMs - Now, 1, int.MaxValue)));
        else if (call.Tool != "cli.start") stop.CancelAfter(TimeSpan.FromMinutes(15));
        op.Work = Task.Run(() => RunAsync(op, call, stop.Token));
    }

    private async Task RunAsync(Operation op, ToolCall call, CancellationToken ct)
    {
        int? code = null;
        string error = "";
        try
        {
            code = await _executor.ExecuteAsync(call, (kind, bytes) => Append(op, kind, bytes), ct,
                denial => RecordDenial(op.Receipt, denial));
            if (code != 0) error = "node.nonzero_exit";
        }
        catch (Exception ex)
        {
            error = ex switch
            {
                CliProcessException cli => cli.Message,
                OperationCanceledException => "node.timeout",
                HardLinkException => "node.hardlink_denied",
                UnauthorizedAccessException => "node.path_denied",
                OutboundAddressBlockedException => "node.egress_policy_blocked",
                LimitException => "node.resource_limit",
                FileNotFoundException or DirectoryNotFoundException => "node.not_found",
                InvalidDataException or System.Text.Json.JsonException or FormatException or KeyNotFoundException => "invalid_request",
                _ => "node.execution_failed"
            };
        }
        lock (_gate)
        {
            if (code.HasValue) op.Receipt.ExitCode = code.Value;
            if (ct.IsCancellationRequested) Finish(op, Status.Cancelled, "node.cancelled");
            else Finish(op, error == "" ? Status.Completed : Status.Failed, error);
        }
    }

    // Bound the receipt even when a tool retries in a tight loop. The proxy drains before Finish.
    private void RecordDenial(OperationReceipt receipt, EgressDenial denial)
    {
        lock (_gate)
        {
            var match = receipt.EgressDenials.FirstOrDefault(d => d.Rule == denial.Rule &&
                d.HostFingerprint == denial.HostFingerprint && d.Port == denial.Port && d.Proxy == denial.Proxy);
            if (match != null) match.Count++;
            else if (receipt.EgressDenials.Count < 8) receipt.EgressDenials.Add(denial);
            else receipt.OmittedDenials++;
        }
    }

    private void Append(Operation op, OutputKind kind, ReadOnlyMemory<byte> bytes)
    {
        lock (_gate)
        {
            while (bytes.Length != 0)
            {
                int count = Math.Min(bytes.Length, Math.Min(16384, _frame - 640));
                if (_queued + count > _maxBytes || op.Pending.Count >= 1024) throw new LimitException();
                op.Pending.Enqueue(new()
                {
                    OpId = op.Receipt.OpId, Kind = kind, Data = ByteString.CopyFrom(bytes.Span[..count]),
                    Seq = ++op.Receipt.LastSeq
                });
                _queued += count;
                bytes = bytes[count..];
            }
            _wake.Writer.TryWrite(true);
        }
    }

    private void Finish(Operation op, Status status, string error)
    {
        op.Cancel?.Dispose();
        op.Cancel = null;
        op.Receipt.Status = status;
        op.Receipt.ErrorCode = error;
        op.Receipt.ErrorDetail = error switch
        {
            "node.hardlink_denied" => "文件有多个硬链接，请使用槽位内独立的文件副本。",
            "node.resource_limit" => "操作超过资源上限，请缩小范围后重试。",
            "node.timeout" => "操作超时，请缩小范围后重试。",
            _ => ""
        };
        _journal.Complete(op.Receipt);
        _wake.Writer.TryWrite(true);
    }

    private void Advance(Operation op, ulong through)
    {
        // After a node restart the ledger retains the result but no user output.
        // A controller missing such output must get a terminal error at its own cursor.
        if (op.Cancel == null && op.Pending.Count == 0 && through != op.Receipt.LastSeq)
        {
            op.Receipt.Status = Status.Failed;
            op.Receipt.ErrorCode = "node.output_unavailable";
            op.Receipt.ClearExitCode();
            op.Receipt.LastSeq = through;
            return;
        }
        if (through > op.Receipt.LastSeq) throw new InvalidDataException();
        while (op.Pending.TryPeek(out var chunk) && chunk.Seq <= through)
            _queued -= op.Pending.Dequeue().Data.Length;
        _journal.Acknowledge(op.Receipt.OpId, through);
    }

    private void Acknowledge(Ack ack)
    {
        if (!_ops.TryGetValue(ack.OpId, out var op) || !op.Attached || !op.Sent) return;
        if (ack.FinalReceipt)
        {
            if (op.Pending.Count != 0 || op.Cancel != null || ack.ThroughSeq != op.Receipt.LastSeq)
                throw new InvalidDataException();
            _ops.Remove(ack.OpId);
        }
        else
        {
            if (!op.Pending.TryPeek(out var chunk) || chunk.Seq != ack.ThroughSeq) throw new InvalidDataException();
            Advance(op, ack.ThroughSeq);
            op.Sent = false;
        }
    }

    public async Task<NodeFrame> NextAsync(CancellationToken ct)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_pong != null)
                {
                    var pong = _pong;
                    _pong = null;
                    return new() { Generation = _generation, Pong = pong };
                }
                if (_snapshot != null)
                {
                    var snapshot = _snapshot;
                    _snapshot = null;
                    return new() { Generation = _generation, Capabilities = snapshot };
                }
                foreach (var op in _ops.Values)
                {
                    if (!op.Attached || op.Sent) continue;
                    var frame = new NodeFrame { Generation = _generation };
                    if (op.Pending.TryPeek(out var chunk)) frame.Output = chunk;
                    else if (op.Cancel == null) frame.Receipt = op.Receipt.Clone();
                    else continue;
                    op.Sent = true;
                    return frame;
                }
            }
            await _wake.Reader.ReadAsync(ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (_gate)
        {
            _expiry.Dispose();
            foreach (var op in _ops.Values) op.Cancel?.Cancel();
            tasks = _ops.Values.Select(op => op.Work).Append(_probe).ToArray();
        }
        await Task.WhenAll(tasks);
        _executor.CloseSessions();
        _journal.Dispose();
    }
}
