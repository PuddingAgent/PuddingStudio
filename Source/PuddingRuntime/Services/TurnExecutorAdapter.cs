using System.Runtime.CompilerServices;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Goals;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Messaging;

namespace PuddingRuntime.Services;

/// <summary>Projects the bound provider's attempt onto the existing execution journal contract.</summary>
public sealed class TurnExecutorAdapter(IAgentRuntimeBridgeFactory<TurnExecutionContext> bridges) : ITurnExecutor
{
    public TurnExecutorAdapter(IRuntimeAgentDispatcher runtime, ILogger<TurnExecutorAdapter> logger,
        AgentExecutionAdmissionCoordinator? admissionCoordinator = null)
        : this(new BuiltInApiRuntimeBridgeFactory(runtime, logger, admissionCoordinator ?? new())) { }

    public async IAsyncEnumerable<TurnExecutionEvent> ExecuteAsync(TurnExecutionContext context,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var bridge = bridges.Bind(context);
        var expected = context.ToBridgeTurn();
        expected.DemandMatch(bridge.Turn);
        var cursor = new BridgeEventCursor(expected, bridge.Capabilities);
        await foreach (var item in bridge.ExecuteAsync(new(expected, context.MessageText), ct).WithCancellation(ct))
        {
            if (!cursor.TryAccept(item)) continue;
            var info = item.Type switch
            {
                BridgeEventTypes.TurnCompleted => BuildCompletedTerminalInfo(item.Payload),
                BridgeEventTypes.TurnCancelled => TurnTerminalInfo.Cancelled(),
                BridgeEventTypes.TurnFailed => TurnTerminalInfo.Failure(
                    TryGetString(item.Payload, "errorCode") ?? TerminalErrorCodes.RuntimeExecutionFailed,
                    TryGetString(item.Payload, "message") ?? "Execution failed.") with { Diagnostic = item.Payload },
                _ => null
            };
            yield return new(item.EventId, item.Type, item.SchemaVersion, item.Payload, item.IsTerminal, info);
            if (item.IsTerminal) yield break;
        }

        ct.ThrowIfCancellationRequested();
        var failure = new BridgeFailure(TerminalErrorCodes.ExecutionProtocolError, "Stream ended without terminal event.");
        var error = TurnTerminalInfo.Failure(failure.Code, failure.Message);
        var payload = JsonSerializer.SerializeToElement(failure);
        var missing = new BridgeEvent(expected, cursor.LastSequence + 1, BridgeEventTypes.TurnFailed, payload);
        yield return new(missing.EventId, missing.Type, missing.SchemaVersion, payload, true, error);
    }

    private static TurnTerminalInfo BuildCompletedTerminalInfo(JsonElement payload)
    {
        var reply = TryGetString(payload, "reply");
        return TurnTerminalInfo.Success(
            reply,
            TryGetProperty(payload, "usage"),
            TryExtractGoalContractProposal(reply)) with
        {
            Timings = ReadTimings(payload),
        };
    }

    private static TurnTimingSummary? ReadTimings(JsonElement payload)
    {
        if (!payload.TryGetProperty("timings", out var timings) || timings.ValueKind != JsonValueKind.Object)
            return null;

        long? Read(string name) =>
            timings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var n) && n >= 0 ? n : null;
        var calls = Read("modelCalls");
        return new(Read("providerTtftMs"), Read("completedMs"), calls <= int.MaxValue ? (int?)calls : null);
    }

    private static GoalContractProposal? TryExtractGoalContractProposal(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return null;

        var trimmed = reply.TrimStart();
        if (!trimmed.StartsWith('{'))
            return null;

        try
        {
            return AgentLoopResponse.Parse(trimmed).Meta?.GoalContractProposal;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? TryGetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement? TryGetProperty(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) ? v : null;
}
