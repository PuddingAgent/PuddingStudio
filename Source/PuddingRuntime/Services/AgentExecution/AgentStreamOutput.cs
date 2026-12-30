using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingRuntime.Services.Tools;
using PuddingCode.Observability;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services;

/// <summary>单次流式执行的事件写入与工具展示投影。SSE 发送仍由主循环负责。</summary>
internal sealed class AgentStreamOutput(
    RuntimeDispatchRequest request,
    StreamPipelineDiagnosticsAccumulator pipelineDiagnostics,
    ISessionEventWriter? eventWriter,
    ISessionOutputWriter? sessionOutputWriter,
    ISessionStateManager? sessionState,
    IToolPresentationProjector? toolPresentationProjector,
    ILogger logger)
{
    // ADR-056-E：prefer ISessionEventWriter (unified envelope); fallback to sessionOutputWriter / SSM for backward compat.
    internal async Task AppendAsync(ServerSentEventFrame frame)
    {
        // P0-4f-3: CoordinatorCanonical 时 Runtime 只产流，不写旧流表持久化。
        // 此处仅 gate 持久化写入（eventWriter / sessionOutputWriter / sessionState），
        // SSE 实时传输由各 yield return 完成，Channel fan-out 在下游，均不受此 gate 影响。
        if (request.OutputOwnership == TurnOutputOwnership.CoordinatorCanonical)
            return;

        try
        {
            var appendStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var scopedFrame = EnsureFrameMessageId(frame, request.MessageId);

            if (eventWriter is not null)
            {
                var payload = JsonSerializer.Deserialize<JsonElement>(scopedFrame.Data);
                var draft = new SessionEventDraft(
                    EventType: scopedFrame.Event,
                    SchemaVersion: 1,
                    CommandId: null,
                    TurnId: null,
                    MessageId: request.MessageId,
                    AgentId: null,
                    Payload: payload,
                    Trace: null,
                    ToolCallId: TryReadToolCallId(payload));
                await eventWriter.AppendAsync(
                    request.SessionId,
                    request.WorkspaceId ?? "",
                    draft,
                    CancellationToken.None);
            }
            else if (sessionOutputWriter is not null)
            {
                await sessionOutputWriter.WriteFrameAsync(
                    request.SessionId,
                    request.WorkspaceId ?? "",
                    scopedFrame,
                    trace: null,
                    component: RuntimeActivityComponents.AgentExecution,
                    operation: $"chat.stream.{scopedFrame.Event}",
                    ct: CancellationToken.None);
            }
            else if (sessionState is not null)
            {
                logger.LogWarning("[AgentExec:Append] No event writer, falling back to SSM direct — session={Session}", request.SessionId);
                await sessionState.AppendAsync(request.SessionId, request.WorkspaceId ?? "", scopedFrame, CancellationToken.None);
            }
            else
            {
                logger.LogWarning("[AgentExec:Append] No output writer available, cannot push frame type={Type} session={Session}", frame.Event, request.SessionId);
            }
            pipelineDiagnostics.ObserveSsmAppend(
                ElapsedMilliseconds(appendStartedAt),
                scopedFrame.Event,
                scopedFrame.Data.Length);
        }
        catch (Exception ex) { logger.LogWarning(ex, "[AgentExec:Append] AppendAsync failed session={Session}", request.SessionId); }
    }

    // T00/T05: 从 tool_call/tool_result 帧 payload 提取 toolCallId，回填统一事件信封。
    private static string? TryReadToolCallId(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;
        if (payload.TryGetProperty("toolCallId", out var toolCallId)
            && toolCallId.ValueKind == JsonValueKind.String)
            return toolCallId.GetString();
        return null;
    }

    // 展示投影（presentation）：读工具自己声明的 Present，把 wire JSON 写进事件 payload，
    // 前端据此选卡片族（未命中/失败 ⇒ generic，永不阻断工具执行与事件产出）。
    internal JsonElement ProjectPresentation(string toolId, string? argumentsJson, string? resultJson)
    {
        try
        {
            return (toolPresentationProjector ?? ToolPresentationProjector.Default)
                .Project(toolId, argumentsJson, resultJson);
        }
        catch (Exception ex)
        {
            // fail-open 硬要求：展示失败不得阻断工具调用，也不得丢掉事件。
            logger.LogWarning(
                ex,
                "[AgentExec:Presentation] projection failed tool={Tool} session={Session}",
                toolId,
                request.SessionId);
            return ToolPresentationProjector.Generic;
        }
    }

    private static ServerSentEventFrame EnsureFrameMessageId(ServerSentEventFrame frame, string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return frame;
        if (string.IsNullOrWhiteSpace(frame.Data))
            return frame with { Data = JsonSerializer.Serialize(new { messageId }) };

        try
        {
            var node = JsonNode.Parse(frame.Data);
            if (node is JsonObject obj)
            {
                obj["messageId"] ??= messageId;
                return frame with { Data = obj.ToJsonString() };
            }
        }
        catch
        {
            return frame;
        }

        return frame;
    }

    private static long ElapsedMilliseconds(long startedAt)
        => (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
}
