using PuddingCode.SubAgents;

namespace PuddingRuntime.Services;

/// <summary>判断子代理是否应向父代理汇报进度。</summary>
internal sealed class TurnProgressReports(AgentTurnOrchestrator services)
{
    /// <summary>
    /// 判定本轮结束是否应产生一条进度汇报，并在应投递时推进游标。
    /// </summary>
    /// <param name="subAgentRunId">run 目录句柄；非子代理运行为 null，此时直接返回原状态。</param>
    /// <param name="subSessionId">子会话 id，仅用于事件可读性。</param>
    /// <param name="round">已完成的轮次（1 基）。</param>
    /// <param name="toolCalls">累计工具调用数。</param>
    /// <param name="state">已投递游标。</param>
    /// <returns>推进后的游标；未判定为应投递时原样返回。</returns>
    internal async Task<SubAgentProgressReportState> TryPlanSubAgentProgressReportAsync(
        string? subAgentRunId,
        string subSessionId,
        int round,
        int toolCalls,
        SubAgentProgressReportState state)
    {
        if (subAgentRunId is null)
            return state;

        var snapshot = new SubAgentProgressSnapshot(round, toolCalls, SubAgentProgressKind.Progress);
        var plan = SubAgentProgressReportPolicy.Plan(state, snapshot);

        await services.SubAgentRuns.TryAppendSubAgentEventAsync(subAgentRunId, "subagent.progress.planned", new
        {
            sub_agent_id = subSessionId,
            round,
            tool_calls = toolCalls,
            decision = plan.Decision.ToString(),
            reason = plan.Reason,
            deliver = plan.ShouldDeliver,
        });

        return plan.ShouldDeliver
            ? SubAgentProgressReportPolicy.Record(state, snapshot)
            : state;
    }
}
