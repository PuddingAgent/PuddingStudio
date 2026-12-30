using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.Skills;
using System.Text.Json;

namespace PuddingRuntime.Services;

internal sealed class TurnTelemetry(AgentTurnOrchestrator services)
{
    /// <summary>
    /// 将 RuntimeActivity 记录到可观测性管道。当 _activitySink 为 null 时静默跳过。
    /// 异常会被吞掉（不阻断主执行链），但会记录警告日志。
    /// </summary>
    internal async Task RecordActivityAsync(
        RuntimeTraceContext? trace,
        string component,
        string operation,
        string status,
        DateTimeOffset startedAt,
        DateTimeOffset? endedAt,
        long? durationMs,
        string? summary,
        IReadOnlyDictionary<string, string>? metadata,
        Exception? error,
        CancellationToken ct)
    {
        if (services._activitySink is null) return;

        try
        {
            await services._activitySink.RecordAsync(new RuntimeActivity
            {
                Trace = trace ?? RuntimeTraceContext.CreateNew(),
                Component = component,
                Operation = operation,
                Status = status,
                StartedAtUtc = startedAt,
                EndedAtUtc = endedAt,
                DurationMs = durationMs,
                Severity = error is null ? "info" : "error",
                Summary = summary,
                Metadata = metadata ?? new Dictionary<string, string>(),
                ErrorCode = error?.GetType().Name,
                ErrorMessage = error?.Message,
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            services._logger.LogWarning(ex, "[AgentExec:Activity] Record failed component={Comp} op={Op}", component, operation);
        }
    }

    internal async Task RecordToolMetricAsync(
        RuntimeTraceContext? trace,
        string toolName,
        string? toolCallId,
        string agentInstanceId,
        string sessionId,
        int round,
        int totalToolCalls,
        DateTimeOffset occurredAtUtc,
        long durationMs,
        string status,
        string? argsJson,
        string? safeArgs,
        SkillResult? result,
        Exception? error,
        CancellationToken ct)
    {
        if (services._telemetrySink is null)
            return;

        try
        {
            var output = result?.Output ?? string.Empty;
            var errorText = error?.Message ?? result?.Error;
            var dimensions = new Dictionary<string, string>
            {
                ["tool_name"] = toolName,
                ["tool_call_id"] = toolCallId ?? "",
                ["agent_instance_id"] = agentInstanceId,
                ["session_id"] = sessionId,
                ["round"] = (round + 1).ToString(),
                ["total_tool_calls"] = totalToolCalls.ToString(),
                ["tool_args_hash"] = AgentTurnOrchestrator.ComputeSha256Hash(argsJson ?? ""),
                ["tool_args_length"] = (argsJson?.Length ?? 0).ToString(),
                ["tool_output_length"] = output.Length.ToString(),
                ["tool_error_length"] = (errorText?.Length ?? 0).ToString(),
                ["estimated_input_tokens"] = AgentTurnOrchestrator.EstimateTokenCount(argsJson ?? "").ToString(),
                ["estimated_output_tokens"] = AgentTurnOrchestrator.EstimateTokenCount(output).ToString(),
            };

            if (result is not null)
                dimensions["exit_code"] = result.ExitCode.ToString();

            await services._telemetrySink.RecordAsync(new TelemetryMetric
            {
                Trace = trace ?? RuntimeTraceContext.CreateNew(sessionId: sessionId),
                Source = "backend",
                Category = TelemetryMetricCategories.Tool,
                Name = "tool.call",
                Status = status,
                OccurredAtUtc = occurredAtUtc,
                DurationMs = durationMs,
                CountValue = 1,
                Unit = "call",
                Severity = error is null && status != RuntimeActivityStatuses.Failed ? "info" : "error",
                Summary = status == RuntimeActivityStatuses.Succeeded
                    ? $"Tool '{toolName}' executed successfully."
                    : $"Tool '{toolName}' execution failed.",
                Dimensions = dimensions,
                DebugJson = await BuildToolDebugJsonAsync(safeArgs, output, errorText, ct),
                ErrorCode = error?.GetType().Name ?? (status == RuntimeActivityStatuses.Failed ? "tool_failed" : null),
                ErrorMessage = AgentTurnOrchestrator.Truncate(errorText ?? "", 512),
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Telemetry is best-effort and must not alter cancellation behavior.
        }
        catch (Exception ex)
        {
            services._logger.LogWarning(ex, "[AgentExec:Telemetry] Tool metric failed tool={Tool}", toolName);
        }
    }

    internal async Task RecordStreamPipelineDiagnosticsAsync(
        RuntimeTraceContext trace,
        StreamPipelineDiagnosticsAccumulator diagnostics,
        string status,
        CancellationToken ct)
    {
        if (services._telemetrySink is null || diagnostics.IsEmpty)
            return;

        var metrics = diagnostics.ToMetrics(trace, status);
        foreach (var metric in metrics)
        {
            try
            {
                await services._telemetrySink.RecordAsync(metric, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Telemetry is best-effort and must not alter cancellation behavior.
            }
            catch (Exception ex)
            {
                services._logger.LogWarning(ex, "[AgentExec:Telemetry] Stream pipeline metric failed name={Name}", metric.Name);
            }
        }
    }

    internal async Task<string?> BuildToolDebugJsonAsync(
        string? safeArgs,
        string? output,
        string? error,
        CancellationToken ct)
    {
        if (!TelemetryDebugSwitch.IsEnabled())
            return null;

        var safeOutput = string.IsNullOrEmpty(output)
            ? output
            : await services._keyVaultService.StripAsync(output, ct);

        return JsonSerializer.Serialize(new
        {
            argsPreview = AgentTurnOrchestrator.Truncate(safeArgs ?? "", 4096),
            outputPreview = AgentTurnOrchestrator.Truncate(safeOutput ?? "", 4096),
            errorPreview = AgentTurnOrchestrator.Truncate(error ?? "", 2048),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    internal static RuntimeTraceContext CreateExecutionTrace(RuntimeDispatchRequest request)
    {
        var identity = request.ExecutionIdentity;
        var traceId = identity?.TraceId;
        var trace = (string.IsNullOrWhiteSpace(traceId)
            ? RuntimeTraceContext.CreateNew(
                sessionId: request.SessionId,
                workspaceId: request.WorkspaceId,
                userId: request.UserId)
            : new RuntimeTraceContext
            {
                TraceId = traceId,
                CorrelationId = traceId,
                SessionId = request.SessionId,
                WorkspaceId = request.WorkspaceId,
                UserId = request.UserId,
            })
            .WithAgent(request.AgentInstanceId, request.AgentTemplateId);

        return trace with
        {
            ExecutionId = identity?.RunId,
            ParentExecutionId = identity?.ParentRunId,
            SubAgentId = identity?.Kind == RuntimeExecutionKind.SubAgent
                ? request.SessionId
                : null,
        };
    }

    internal static TokenUsageAttribution BuildTokenUsageAttribution(
        RuntimeDispatchRequest request,
        int round,
        IEnumerable<string>? canonicalToolNames,
        RequestContextAttribution? requestContext = null,
        string? invocationId = null,
        string? attemptId = null)
    {
        var toolNames = canonicalToolNames?
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToArray() ?? [];
        var identity = request.ExecutionIdentity;
        var isSubAgent = identity?.Kind == RuntimeExecutionKind.SubAgent;

        return new TokenUsageAttribution
        {
            ParentSessionId = isSubAgent ? identity!.ConversationId : null,
            SubAgentId = isSubAgent ? request.SessionId : null,
            TurnRound = round,
            ToolCallCount = toolNames.Length,
            ToolNames = toolNames,
            InvocationId = invocationId,
            AttemptId = attemptId,
            Context = requestContext,
        };
    }

    /// <summary>
    /// S01-B：在请求准备边界冻结请求级上下文归因（上下文层 + usage 估算的深拷贝）。
    /// 冻结之后，同 session 的后续请求覆盖 ContextAssemblyStore / ContextUsageSnapshotStore
    /// 也不会改写本次调用落账所用的 shape。
    /// </summary>
    internal RequestContextAttribution? FreezeRequestContext(string? sessionId)
        => RequestContextAttribution.Capture(services._contextAssemblyStore, services._contextUsageSnapshotStore, sessionId);

    /// <summary>
    /// S01-B：一次逻辑 LLM 调用的稳定身份。provider input recovery 重试复用同一 InvocationId，
    /// 物理尝试由 AttemptId 区分（重试产生新 AttemptId）。
    /// </summary>
    internal static string BuildLlmInvocationId(RuntimeDispatchRequest request, int round, string purpose)
        => $"{request.SessionId}:{request.ExecutionIdentity?.TraceId ?? "no-trace"}:{round + 1}:{purpose}";

    internal void ReportLiveness(RuntimeDispatchRequest request, string stage)
        => ReportExecutionProgress(request, ExecutionProgressKind.Liveness, stage, null);

    internal void ReportMeaningfulProgress(
        RuntimeDispatchRequest request,
        string stage,
        string fingerprintMaterial)
        => ReportExecutionProgress(
            request,
            ExecutionProgressKind.Meaningful,
            stage,
            AgentTurnOrchestrator.ComputeSha256Hash(fingerprintMaterial));

    internal void ReportExecutionProgress(
        RuntimeDispatchRequest request,
        ExecutionProgressKind kind,
        string stage,
        string? fingerprint)
    {
        if (services._executionProgress is null || request.ExecutionIdentity is null)
            return;

        try
        {
            services._executionProgress.Report(new ExecutionProgressSignal
            {
                Identity = request.ExecutionIdentity,
                Kind = kind,
                Stage = stage,
                Fingerprint = fingerprint,
            });
        }
        catch (Exception ex)
        {
            services._logger.LogWarning(
                ex,
                "[AgentExec] Failed to report execution progress run={RunId} stage={Stage}",
                request.ExecutionIdentity.RunId,
                stage);
        }
    }

    internal static void RecordProviderContextUsageSnapshot(
        string sessionId,
        TokenUsageDto usage,
        ContextUsageSnapshotStore? store,
        string purpose = LlmCallPurposes.Agent,
        string? invocationId = null,
        string? attemptId = null)
    {
        // R1：身份必须一路带到落账，否则 usage 只能进未配对账本（不校准、不投影）。
        store?.RecordProviderUsage(sessionId, usage, purpose, invocationId, attemptId);
    }

    internal static TokenUsageDto ApplyResolvedModelCapacity(TokenUsageDto usage, LlmConfig? llmConfig)
    {
        // Token usage is an observation of a concrete LLM call. The capacity
        // attached to it must therefore come from the resolved model config
        // snapshot, not from Agent template runtime defaults.
        return usage with
        {
            ContextWindowTokens = llmConfig?.MaxContextTokens ?? 0,
        };
    }
}
