using System.Runtime.CompilerServices;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Pipelines;
using PuddingCode.Runtime;
using PuddingRuntime.Services.Messaging;

namespace PuddingRuntime.Services;

public sealed class BuiltInApiRuntimeBridgeFactory(IRuntimeAgentDispatcher runtime, ILogger<TurnExecutorAdapter> logger,
    AgentExecutionAdmissionCoordinator admission, IWorkflowNodeTurnExecutor? workflowNodes = null) : IAgentRuntimeBridgeFactory<TurnExecutionContext>
{
    public IAgentRuntimeBridge Bind(TurnExecutionContext acceptedContext)
    {
        if (acceptedContext.ExecutionProvider != RuntimeBridgeProviderBinding.BuiltIn)
            throw new NotSupportedException("This provider binding is not supported by the built-in runtime.");
        if (acceptedContext.WorkflowNode is { } node)
            return new WorkflowNodeRuntimeBridge(acceptedContext, node,
                workflowNodes ?? throw new InvalidOperationException("Missing Workflow node executor."));
        return new BuiltInApiRuntimeBridge(acceptedContext, acceptedContext.ToBridgeTurn(), runtime, logger, admission);
    }
}

internal sealed class WorkflowNodeRuntimeBridge(TurnExecutionContext context, WorkflowNodeInvocation invocation,
    IWorkflowNodeTurnExecutor nodes) : IAgentRuntimeBridge
{
    public BridgeTurn Turn { get; } = context.ToBridgeTurn();
    public BridgeCapabilities Capabilities => BridgeCapabilities.Usage | BridgeCapabilities.Cancellation;

    public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        input.ValidateFor(this);
        var request = invocation.Request;
        if (Turn.Origin != new BridgeOrigin.WorkflowNode(request.RunId, request.Node.NodeId) ||
            Turn.Session.WorkspaceId != request.WorkspaceId || Turn.Session.SessionId != request.SubSessionId ||
            Turn.Session.ActorId != request.ActorId || Turn.OperationId != invocation.OperationId || input.Text != request.Prompt ||
            context.ExecutionIdentity is not { Kind: RuntimeExecutionKind.ConversationTurn } execution ||
            execution.ConversationId != context.ConversationId || execution.TurnId != context.TurnId ||
            execution.CommandId != context.CommandId || execution.RunId != context.RunId)
            throw new UnauthorizedAccessException("Invalid Workflow execution binding.");
        var result = await nodes.ExecuteAcceptedAsync(invocation, execution, ct);
        long sequence = 0;
        // The verification gate consumes its structured receipt only after the canonical terminal is committed.
        yield return new(Turn, ++sequence, WorkflowNodeInvocation.ResultEvent, JsonSerializer.SerializeToElement(result with { Reasoning = null }));
        if (result.Usage is { } usage)
            yield return new(Turn, ++sequence, BridgeEventTypes.UsageReported, JsonSerializer.SerializeToElement(new
            {
                usage, providerId = invocation.ProviderId, modelId = invocation.ModelId, profileId = "workflow.node",
                invocationIndex = 1, role = "workflow", aggregateOfSubAgent = true
            }, JsonSerializerOptions.Web), 2);
        if (result.Succeeded)
            yield return new(Turn, ++sequence, BridgeEventTypes.TurnCompleted, JsonSerializer.SerializeToElement(new { reply = result.Reply }));
        else
            yield return new(Turn, ++sequence, BridgeEventTypes.TurnFailed, JsonSerializer.SerializeToElement(
                new BridgeFailure(result.BudgetExhausted ? "workflow.budget_exhausted" : "workflow.node_failed",
                    result.Error ?? "Workflow node failed.")));
    }
}

internal sealed class BuiltInApiRuntimeBridge(TurnExecutionContext context, BridgeTurn accepted,
    IRuntimeAgentDispatcher runtimeDispatcher, ILogger<TurnExecutorAdapter> logger,
    AgentExecutionAdmissionCoordinator admission) : IAgentRuntimeBridge
{
    private int _started;
    public BridgeTurn Turn => accepted;
    public BridgeCapabilities Capabilities => BridgeCapabilities.TextStream | BridgeCapabilities.Tools |
        BridgeCapabilities.Resume | BridgeCapabilities.Cancellation | BridgeCapabilities.Usage;

    public async IAsyncEnumerable<BridgeEvent> ExecuteAsync(BridgeInput input, [EnumeratorCancellation] CancellationToken ct)
    {
        input.ValidateFor(this);
        if (input.Text != context.MessageText || (input.Continuation is { } continuation && continuation.Handle != context.ConversationId))
            throw new UnauthorizedAccessException("Input does not match the accepted conversation.");
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("This attempt has already been started.");
        var request = new RuntimeDispatchRequest
        {
            SessionId = context.ConversationId,
            AgentTemplateId = context.AgentTemplateId ?? "global:general-assistant",
            MessageText = input.Text,
            WorkspaceId = context.WorkspaceId,
            MessageId = context.InboundMessageId,
            UserId = context.UserId,
            AgentInstanceId = context.AgentInstanceId,
            LlmProfile = context.LlmProfile,
            LlmConfig = context.LlmConfig,
            CapabilityPolicy = context.CapabilityPolicy,
            ToolDefinitions = context.ToolDefinitions,
            SkillPackages = context.SkillPackages,
            MaxRounds = context.MaxRounds ?? 0,
            MaxElapsedSeconds = context.MaxElapsedSeconds ?? 0,
            ExecutionDeadlineUtc = context.ExecutionDeadlineUtc,
            MaxToolCallsTotal = context.MaxToolCallsTotal ?? 0,
            ExecutionIdentity = context.ExecutionIdentity,
            VisualArtifactIds = context.VisualArtifactIds,
            AudioArtifactIds = context.AudioArtifactIds,
            ContentParts = context.ContentParts,
            CallerLlmSnapshot = context.CallerLlmSnapshot,
            Origin = context.Origin,
            ReturnedStage = context.ReturnedStage,
            OutputOwnership = context.OutputOwnership,
            TaskPlanId = context.TaskPlanId,
            TaskNodeId = context.TaskNodeId,
            ParentTaskNodeId = context.ParentTaskNodeId,
            UsageBudget = context.UsageBudget,
            ActiveTask = context.ActiveTask,
        };

        using var foregroundLease = admission.AcquireForeground(
            context.WorkspaceId,
            Turn.Session.AgentId);

        // 复核 P1（前台租约接线）：**同键 session 前台租约**，覆盖「水合 → 终态释放」整段。
        // 消息入口的 ReserveSessionForeground 只是**限时预留**（默认 5 秒即过期），
        // 长 Turn 一旦跨过该窗口，后台可选维护就可能在 Turn 中途开工；这里用真正的租约把它挡住。
        using var sessionForegroundLease = admission.AcquireSessionForeground(
            context.WorkspaceId,
            context.ConversationId);

        var usageInvocationIndex = 0;
        var busyAttempt = 0;
        var lastBusyLogAt = DateTimeOffset.MinValue;
        long sequence = 0;
        while (true)
        {
            var retryAfterBusy = false;
            await foreach (var frame in runtimeDispatcher.DispatchStreamAsync(request, ct))
            {
                // The legacy thinking frame contains raw model reasoning, not a public progress summary.
                if (frame.Event == SseEventTypes.Thinking) continue;
                var payload = ParsePayload(frame.Data);
                if (IsBusyFrame(frame.Event, payload))
                {
                    retryAfterBusy = true;
                    busyAttempt++;
                    var now = DateTimeOffset.UtcNow;
                    if (busyAttempt == 1 || now - lastBusyLogAt >= TimeSpan.FromSeconds(10))
                    {
                        lastBusyLogAt = now;
                        logger.LogInformation(
                            "[TurnExecutorAdapter] Waiting for foreground admission conversation={ConversationId} run={RunId} attempt={Attempt}",
                            context.ConversationId,
                            context.RunId,
                            busyAttempt);
                    }
                    break;
                }

                var type = frame.Event switch
                {
                    SseEventTypes.Metadata => ConversationEventTypes.TurnStarted,
                    SseEventTypes.Delta => BridgeEventTypes.TextDelta,
                    SseEventTypes.ToolCall => BridgeEventTypes.ToolCallStarted,
                    SseEventTypes.ToolResult => BridgeEventTypes.ToolCallFinished,
                    SseEventTypes.Usage => BridgeEventTypes.UsageReported,
                    SseEventTypes.Done => BridgeEventTypes.TurnCompleted,
                    SseEventTypes.Error => BridgeEventTypes.TurnFailed,
                    SseEventTypes.Cancelled => BridgeEventTypes.TurnCancelled,
                    _ => frame.Event
                };
                var version = 1;
                if (type == BridgeEventTypes.UsageReported)
                {
                    payload = CreateUsageRecordedPayload(payload, context.LlmProfile, ++usageInvocationIndex);
                    version = 2;
                }
                if (type == BridgeEventTypes.TurnFailed) payload = ExtractDiagnostic(payload);
                var item = new BridgeEvent(Turn, ++sequence, type, payload, version);
                yield return item;
                if (item.IsTerminal) yield break;
            }

            if (!retryAfterBusy) yield break;
            var delayMs = Math.Min(1000, 100 * (1 << Math.Min(busyAttempt - 1, 4)));
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
        }
    }

    private static JsonElement ExtractDiagnostic(JsonElement payload)
    {
        // Copy only the public diagnostic contract, never arbitrary runtime payloads.
        string[] fields = [
            "message", "errorCode", "errorId", "traceId", "timestampUtc", "location",
            "sessionId", "messageId", "turnId", "providerId", "modelId", "endpointHost",
            "round", "maxRounds", "httpStatusCode", "exceptionType",
            "causeCode", "causeTitle", "causeShortCause", "causePhase", "retryable",
            "remediationHint", "reportVersion", "evidenceJson", "reportText", "reportJson",
        ];
        var values = new Dictionary<string, JsonElement>();
        foreach (var field in fields)
            if (payload.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
                values[field] = value;
        if (!values.ContainsKey("errorCode") && TryGetString(payload, "code") is { } code)
            values["errorCode"] = JsonSerializer.SerializeToElement(code);
        return JsonSerializer.SerializeToElement(values);
    }

    private static bool IsBusyFrame(string eventType, JsonElement payload)
    {
        if (!string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase))
            return false;

        var state = TryGetString(payload, "executionState")
            ?? TryGetString(payload, "ExecutionState");
        return string.Equals(state, AgentExecutionState.Busy.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement CreateUsageRecordedPayload(
        JsonElement usage,
        LlmInvocationProfile profile,
        int invocationIndex)
    {
        return JsonSerializer.SerializeToElement(new
        {
            usage,
            providerId = profile.ProviderId,
            profileId = profile.ProfileId,
            modelId = profile.ModelId,
            role = profile.Role,
            invocationIndex,
        });
    }

    private static string? TryGetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement ParsePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return EmptyPayload();

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return EmptyPayload();
        }
    }

    private static JsonElement EmptyPayload()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
