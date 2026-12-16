using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Ptc;

[assembly: DoNotParallelize]

namespace Pudding.PtcTests;

internal sealed class PtcFixture : IPtcWire, IPtcCallHost
{
    internal static readonly PtcCatalog Catalog = new([
        new("read", PtcType.Object(new PtcField("id", PtcType.Integer)), PtcType.Integer, true),
        new("discover", PtcType.Object(), PtcType.Integer)
    ]);

    private readonly Channel<JsonElement> _frames = Channel.CreateUnbounded<JsonElement>();
    internal readonly Channel<int> Replies = Channel.CreateUnbounded<int>();
    internal readonly Channel<int> Begun = Channel.CreateUnbounded<int>();
    internal readonly List<PtcCall> Accepted = [];
    internal readonly List<(int Seq, PtcStatus Status)> Commits = [];
    internal readonly ConcurrentDictionary<int, TaskCompletionSource> Holds = new();
    internal readonly TaskCompletionSource Prepared = NewGate();
    internal readonly TaskCompletionSource Committing = NewGate();
    internal readonly TaskCompletionSource CommitGate = NewGate();
    internal int StopOnPrepare;
    internal int BlockCommit;
    internal int ForceExclusive;
    internal int IgnoreCancel;
    internal int ThrowOnCommit;
    internal Func<PtcCall, PtcReply> Reply = call => new(PtcStatus.Ok, JsonSerializer.SerializeToElement(call.Ordinal));
    internal bool Stopped;
    internal readonly PtcRunner Runner;
    internal static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PtcFixture()
    {
        Runner = new PtcRunner(_ => this);
        Frame(new { type = "ready", version = 1 });
    }
    public void Dispose() => Stop();
    public void Stop() { Stopped = true; _frames.Writer.TryComplete(); }
    internal void Frame(object value) => _frames.Writer.TryWrite(JsonSerializer.SerializeToElement(value));
    internal void Call(int seq, int? id = null) => Frame(new { type = "call", seq, name = "read", args = new { id = id ?? seq } });
    internal void Exclusive(int seq) => Frame(new { type = "call", seq, name = "discover", args = new { } });
    internal void Hold(params int[] ids) { foreach (var id in ids) Holds[id] = NewGate(); }
    internal void Release(int id) => Holds[id].TrySetResult();
    internal void Finish() => Frame(new { type = "finish", ok = true });
    internal static PtcProgram Program(PtcLimits? limits = null, PtcBudget? budget = null)
        => new("root-1", "inspect(0)", Catalog, budget ?? new(400), DateTimeOffset.UtcNow.AddMinutes(1), limits ?? new(TimeoutMs: 5000));
    internal Task<PtcResult> Run(PtcLimits? limits = null, PtcBudget? budget = null, CancellationToken ct = default)
        => Runner.RunAsync(Program(limits, budget), this, ct);
    internal Task<int> NextStart() => Begun.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    internal Task<int> NextReply() => Replies.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

    public Task<JsonElement> ReadAsync(CancellationToken ct) => _frames.Reader.ReadAsync(ct).AsTask();
    public Task WriteAsync(object message, CancellationToken ct)
    {
        var root = JsonSerializer.SerializeToElement(message);
        if (root.GetProperty("type").GetString() == "result")
            Replies.Writer.TryWrite(root.GetProperty("seq").GetInt32());
        return Task.CompletedTask;
    }
    public ValueTask AcceptedAsync(PtcCall call, CancellationToken ct)
    {
        Accepted.Add(call);
        return ValueTask.CompletedTask;
    }
    public ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct)
    {
        Prepared.TrySetResult();
        if (StopOnPrepare == call.Ordinal) throw new PtcRejection(PtcStatus.HumanDecisionRequired);
        return ValueTask.FromResult<IPtcTicket>(new PtcTicket(this, call));
    }
    public async ValueTask CommitAsync(PtcCall call, PtcReply reply, CancellationToken ct)
    {
        Commits.Add((call.Ordinal, reply.Status));
        if (ThrowOnCommit == call.Ordinal) throw new IOException();
        if (BlockCommit == call.Ordinal)
        {
            Committing.TrySetResult();
            await CommitGate.Task.WaitAsync(IgnoreCancel == call.Ordinal ? CancellationToken.None : ct);
        }
    }

    private sealed class PtcTicket(PtcFixture owner, PtcCall call) : IPtcTicket
    {
        public bool CanOverlap => owner.ForceExclusive != call.Ordinal;
        public async Task<PtcReply> ExecuteAsync(CancellationToken ct)
        {
            owner.Begun.Writer.TryWrite(call.Ordinal);
            if (owner.Holds.TryGetValue(call.Ordinal, out var gate))
                await gate.Task.WaitAsync(owner.IgnoreCancel == call.Ordinal ? CancellationToken.None : ct);
            return owner.Reply(call);
        }
    }
}
