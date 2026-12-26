using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingAgentRuntimeBridge;

[Flags]
public enum BridgeCapabilities
{
    None = 0, TextStream = 1, PublicProgress = 2, Tools = 4, Resume = 8,
    Cancellation = 16, Approval = 32, Usage = 64, ImageInput = 1 << 7
}

/// <summary>A provider instance bound by the host to one accepted execution attempt.</summary>
public interface IAgentRuntimeBridge
{
    BridgeTurn Turn { get; }
    BridgeCapabilities Capabilities { get; }

    /// <summary>Executes once. The owner cancels the supplied token to stop this attempt.
    /// Reconnecting clients read the durable journal, never re-enumerate execution.</summary>
    IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, CancellationToken cancellationToken);

    ValueTask DecideApprovalAsync(BridgeApproval approval, string actorId, bool allow, CancellationToken ct)
        => ValueTask.FromException(new NotSupportedException("Interactive approval is unavailable."));
}

public sealed record BridgeImageAttachment(string ArtifactId, string LocalPath, string MimeType,
    long SizeBytes, string Sha256, int? Width = null, int? Height = null);

public static class CliImagePolicy
{
    public const int MaxImages = 4;
    public const long MaxImageBytes = 10 * 1024 * 1024;
    public const long MaxTurnBytes = 20 * 1024 * 1024;
    public static bool Supports(string? driver) => driver is "codex" or "antigravity";
    public static bool Allows(string mime) => mime is "image/png" or "image/jpeg" or "image/webp" or "image/gif";
}

public sealed record BridgeInput(BridgeTurn Turn, string Text, BridgeContinuation? Continuation = null,
    IReadOnlyList<BridgeImageAttachment>? Images = null)
{
    public void ValidateFor(IAgentRuntimeBridge provider)
    {
        provider.Turn.DemandMatch(Turn);
        ArgumentNullException.ThrowIfNull(Text);
        if (Images is { Count: > 0 } && !provider.Capabilities.HasFlag(BridgeCapabilities.ImageInput))
            throw new NotSupportedException("Image input is unavailable for this turn.");
        Continuation?.ValidateFor(Turn.Session, provider.Capabilities);
    }
}

public sealed record BridgeFailure(
    [property: JsonPropertyName("errorCode")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("causeCode")] string? Category = null,
    [property: JsonPropertyName("retryable")] bool? Retryable = null,
    [property: JsonPropertyName("remediationHint")] string? SuggestedAction = null,
    [property: JsonPropertyName("errorId")] string? DiagnosticId = null);

/// <summary>The host supplies validated native context without exposing provider options to other drivers.</summary>
public interface IAgentRuntimeBridgeFactory<in TContext>
{
    IAgentRuntimeBridge Bind(TContext acceptedContext);
}

// Names shared with the canonical journal. Drivers can additionally emit host-supported domain events.
public static class BridgeEventTypes
{
    public const string TextDelta = "message.content.appended";
    public const string ThinkingDelta = "message.thinking_summary.appended"; // public summaries only
    public const string ToolCallStarted = "tool.call.requested";
    public const string ToolCallFinished = "tool.call.completed";
    // Transient signal for tools beyond the public detail limit, never journaled.
    public const string ToolCheckpoint = "tool.checkpoint";
    public const string ApprovalRequired = "approval.required";
    public const string UsageReported = "usage.recorded";
    public const string TurnCompleted = "turn.completed";
    public const string TurnFailed = "turn.failed";
    public const string TurnCancelled = "turn.cancelled";
}

public sealed record BridgeEvent(BridgeTurn Turn, long Sequence, string Type, JsonElement Payload, int SchemaVersion = 1)
{
    // The host-issued attempt id is unique for each execution. Replayed positions keep the same id.
    public string EventId => FormattableString.Invariant($"{Turn.AttemptId}:{Sequence}");
    public bool IsTerminal => Type is BridgeEventTypes.TurnCompleted or BridgeEventTypes.TurnFailed or BridgeEventTypes.TurnCancelled;
}

/// <summary>Per-attempt, single-reader cursor. Gaps require a replay from the last accepted position.</summary>
public sealed class BridgeEventCursor
{
    private readonly BridgeTurn _turn;
    private readonly BridgeCapabilities _capabilities;
    public long LastSequence { get; private set; }
    public bool IsTerminal { get; private set; }

    public BridgeEventCursor(BridgeTurn turn, BridgeCapabilities capabilities, long lastSequence = 0, bool isTerminal = false)
    {
        turn.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(lastSequence);
        if (isTerminal && lastSequence == 0) throw new ArgumentException("Missing terminal position.");
        _turn = turn;
        _capabilities = capabilities;
        LastSequence = lastSequence;
        IsTerminal = isTerminal;
    }

    public bool TryAccept(BridgeEvent item)
    {
        _turn.DemandMatch(item.Turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(item.Sequence);
        if (IsTerminal || item.Sequence <= LastSequence) return false;
        if (item.Sequence != LastSequence + 1) throw new InvalidDataException("Missing runtime bridge event.");
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Type);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(item.SchemaVersion);
        var required = item.Type switch
        {
            BridgeEventTypes.TextDelta => BridgeCapabilities.TextStream,
            BridgeEventTypes.ThinkingDelta => BridgeCapabilities.PublicProgress,
            BridgeEventTypes.ToolCallStarted or BridgeEventTypes.ToolCallFinished or BridgeEventTypes.ToolCheckpoint => BridgeCapabilities.Tools,
            BridgeEventTypes.ApprovalRequired => BridgeCapabilities.Approval,
            BridgeEventTypes.UsageReported => BridgeCapabilities.Usage,
            _ => BridgeCapabilities.None
        };
        if (!_capabilities.HasFlag(required)) throw new InvalidDataException("Undeclared runtime bridge capability.");
        LastSequence = item.Sequence;
        IsTerminal = item.IsTerminal;
        return true;
    }
}
