using System.Text.Json;

namespace Pudding.Ptc;

/// <summary>Shared by all root calls in one dispatch. A queued or rejected attempt is never refunded.</summary>
public sealed class PtcBudget
{
    private int _remaining;
    public PtcBudget(int remaining) => _remaining = remaining >= 0 ? remaining : throw new ArgumentOutOfRangeException(nameof(remaining));
    public int Remaining => Volatile.Read(ref _remaining);

    internal bool TrySpend()
    {
        int old;
        do
        {
            old = Remaining;
            if (old == 0) return false;
        } while (Interlocked.CompareExchange(ref _remaining, old - 1, old) != old);
        return true;
    }
}

public sealed record PtcLimits(
    int Parallelism = 4, int MaxCalls = 32, int TimeoutMs = 30000,
    int ProgramBytes = 16384, int ArgumentBytes = 16384, int ValueBytes = 65536,
    int TotalValueBytes = 524288, int InspectBytes = 6144, int DrainMs = 3000)
{
    internal void Validate()
    {
        if (Parallelism is < 1 or > 32 || MaxCalls is < 1 or > 256 || TimeoutMs is < 1 or > 120000 ||
            ProgramBytes is < 1 or > 65536 || ArgumentBytes is < 1 or > 65536 ||
            ValueBytes is < 1 or > 262144 || TotalValueBytes is < 1 or > 4194304 ||
            InspectBytes is < 2 or > 8192 || DrainMs is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(PtcLimits));
    }
}

public sealed record PtcProgram(
    string RootCallId, string Code, PtcCatalog Catalog, PtcBudget Budget, DateTimeOffset Deadline,
    PtcLimits Limits);

public sealed record PtcCall(string RootCallId, Guid Id, int Ordinal, string Name, JsonElement Arguments);
public enum PtcStatus
{
    Ok, Partial, Failed, Cancelled, Timeout, BudgetExceeded, InvalidArguments, Unavailable,
    Denied, DependencyWait, HumanDecisionRequired, ProtocolError, InvalidResult, OutputLimit,
    UnfinishedCalls, HostError, DrainIncomplete
}

/// <summary>Closed diagnostic categories only. No program text, exception details or tool data.</summary>
public enum PtcProgramFault
{
    Compile, UndefinedArgument, InvalidArgument, UndefinedInspection, InvalidInspection,
    TypeError, ReferenceError, SyntaxError, RangeError, ToolFailure, SendFailed, Runtime
}

public sealed record PtcReply(PtcStatus Status, JsonElement Value = default);
public sealed record PtcResult(PtcStatus Status, IReadOnlyList<JsonElement> Output, bool OutputTruncated,
    int Attempted, int Started, int Failed, int PeakConcurrency)
{
    public PtcProgramFault? ProgramFault { get; init; }
}

/// <summary>A single authorized invocation. The host may narrow parallelism based on current arguments.</summary>
public interface IPtcTicket
{
    bool CanOverlap { get; }
    Task<PtcReply> ExecuteAsync(CancellationToken ct);
}

/// <summary>Callbacks are serialized. Only ticket bodies can overlap. No host object crosses the wire.</summary>
public interface IPtcCallHost
{
    ValueTask AcceptedAsync(PtcCall call, CancellationToken ct);
    ValueTask<IPtcTicket> PrepareAsync(PtcCall call, CancellationToken ct);
    ValueTask CommitAsync(PtcCall call, PtcReply reply, CancellationToken ct);
}

/// <summary>Explicit, terminal policy denial or admission wait. Other host exceptions fail closed.</summary>
public sealed class PtcRejection(PtcStatus status) : Exception(status.ToString())
{
    public PtcStatus Status { get; } = status is PtcStatus.Denied or PtcStatus.DependencyWait
        or PtcStatus.HumanDecisionRequired or PtcStatus.InvalidArguments ? status : PtcStatus.HostError;
}
