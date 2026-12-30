using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.SubAgents;

namespace PuddingRuntime.Services;

internal sealed class TurnSubAgentRuns(AgentTurnOrchestrator services)
{
    // ════════════════════════════════════════════════════════
    // 子代理运行归档辅助方法（ADR-021）
    // ════════════════════════════════════════════════════════

    /// <summary>
    /// 获取编排层已创建的子代理 Run，并发出 started 事件。
    /// Runtime 不再从 SessionId 推断父子关系，也不拥有 Run 创建职责。
    /// </summary>
    internal async Task<string?> TryCreateSubAgentRunAndEmitStartedAsync(
        RuntimeDispatchRequest request,
        string agentInstanceId,
        CancellationToken ct)
    {
        if (services._subAgentRunStore is null
            || request.ExecutionIdentity is not
            {
                Kind: RuntimeExecutionKind.SubAgent,
                RunId: { Length: > 0 } runId,
            })
            return null;

        await services._subAgentRunStore.AppendEventAsync(runId, "subagent.run.started", new
        {
            parent_session_id = request.ExecutionIdentity.ConversationId,
            sub_agent_id = request.SessionId,
            run_id = runId,
            invocation_id = request.ExecutionIdentity.InvocationId,
            origin_tool_id = request.ExecutionIdentity.OriginToolId,
            role = request.ExecutionIdentity.Role,
            provider_id = request.LlmProfile?.ProviderId,
            profile_id = request.LlmProfile?.ProfileId,
            model_id = request.LlmProfile?.ModelId,
            max_rounds = request.MaxRounds,
            budget_grace_rounds = request.BudgetGraceRounds,
            max_elapsed_seconds = request.MaxElapsedSeconds,
            budget_grace_timeout_seconds = request.BudgetGraceTimeoutSeconds,
            max_tool_calls = request.MaxToolCallsTotal,
            resumed = request.IsResumedSubAgentRun,
        }, CancellationToken.None);

        services._logger.LogInformation(
            "[AgentExec:SubAgent] Run started runId={RunId} sub={Sub} parent={Parent}",
            runId, request.SessionId, request.ExecutionIdentity.ConversationId);

        return runId;
    }

    /// <summary>
    /// 发出 subagent.run.context_assembled 事件（如果存在 runId）。
    /// </summary>
    internal async Task TryEmitContextAssembledAsync(
        string? runId,
        RuntimeDispatchRequest request,
        CancellationToken ct)
    {
        if (services._subAgentRunStore is null || runId is null)
            return;

        await TryAppendSubAgentEventAsync(runId, "subagent.run.context_assembled", new
        {
            parent_session_id = request.ExecutionIdentity?.ConversationId,
            sub_agent_id = request.SessionId,
            run_id = runId,
        });
    }

    internal async Task TryAppendSubAgentEventAsync(
        string? runId,
        string eventType,
        object payload)
    {
        if (services._subAgentRunStore is null || string.IsNullOrWhiteSpace(runId))
            return;

        try
        {
            await services._subAgentRunStore.AppendEventAsync(
                runId,
                eventType,
                payload,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // 运行事件是观测数据：归档写入失败（store 已重试并标记 archive_degraded）
            // 或其他存储异常都不得杀死正在执行的子代理。
            services._logger.LogError(ex,
                "[AgentExec:SubAgent] Run event append failed runId={RunId} eventType={EventType}",
                runId, eventType);
        }
    }

    /// <summary>
    /// 提交子代理终态。ISubAgentRunStore 负责唯一性、稳定终态事件与幂等投影；
    /// Runtime 和调度器都可在各自异常边界尝试提交。
    /// </summary>
    internal async Task TryCompleteSubAgentRunAsync(
        string? runId,
        string subSessionId,
        bool success,
        string? output,
        string? errorMessage,
        int totalRounds,
        int totalToolCalls,
        long totalDurationMs,
        int toolFailureCount,
        int toolOutputTruncatedCount,
        long toolOutputChars,
        string? toolFailureSummary,
        string? terminalStatusOverride,
        RuntimeExecutionIdentity? executionIdentity,
        CancellationToken ct)
    {
        if (services._subAgentRunStore is null || runId is null)
            return;

        var status = success
            ? "completed"
            : terminalStatusOverride ?? "failed";
        var result = await services._subAgentRunStore.CompleteRunAsync(runId, new SubAgentRunCompletion
        {
            Status = status,
            Output = output,
            ErrorMessage = errorMessage,
            TotalRounds = totalRounds,
            TotalToolCalls = totalToolCalls,
            TotalDurationMs = totalDurationMs,
            ToolFailureCount = toolFailureCount,
            ToolOutputTruncatedCount = toolOutputTruncatedCount,
            ToolOutputChars = toolOutputChars,
            ToolFailureSummary = toolFailureSummary,
        }, CancellationToken.None);

        if (result != SubAgentRunTerminalWriteResult.Applied)
        {
            services._logger.LogWarning(
                "[AgentExec:SubAgent] CompleteRunAsync returned {Result} for runId={RunId} sub={Sub} — skipping event emission",
                result, runId, subSessionId);
            return;
        }

        services._logger.LogInformation(
            "[AgentExec:SubAgent] Run completed runId={RunId} sub={Sub} status={Status} rounds={Rounds} tools={Tools}",
            runId, subSessionId, status, totalRounds, totalToolCalls);
    }
}
