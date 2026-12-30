using PuddingCode.Models;
using PuddingCode.Platform;

namespace PuddingRuntime.Services;

public sealed partial class AgentExecutionService
{
    /// <summary>一次派发共用的请求预算。软维护和硬保护分别记账，裁剪事件只发布一次。</summary>
    private sealed class TurnRequestBudget(
        RuntimeDispatchRequest request,
        IReadOnlyList<LlmToolDefinition> llmTools,
        LlmConfig? effectiveLlmConfig,
        AgentTurnTimingCollector turnTimings,
        ContextWindowManager contextManager,
        ILogger logger)
    {
        private bool _softAttempted;
        private bool _hardProtectionAttempted;
        private bool _requestTrimEventEmitted;

        public void RecordAttempt(WarmPrefixCompactionOutcome compaction)
        {
            // F3：软维护若已执行过同步硬保护（RequiresSynchronousProtection），必须同时
            // 关闭本 dispatch 的硬保护准入，避免同一 round 再发一次字节级相同的摘要请求。
            var attemptFlags = WarmPrefixMaintenanceAdmission.RecordAttempt(
                planCreated: compaction.Plan is not null,
                requiresSynchronousProtection: compaction.Plan?.RequiresSynchronousProtection == true,
                softAttempted: _softAttempted,
                hardProtectionAttempted: _hardProtectionAttempted);
            _softAttempted = attemptFlags.SoftAttempted;
            _hardProtectionAttempted = attemptFlags.HardProtectionAttempted;
        }

        public bool ShouldAttemptHardProtection(int count)
            => WarmPrefixMaintenanceAdmission.ShouldAttemptHardProtection(count, _hardProtectionAttempted);

        public void RecordHardProtection(WarmPrefixCompactionOutcome hard)
            => _hardProtectionAttempted = hard.Plan is not null;

        public LlmRequestBudgetResult Prepare(ContextUsageSnapshotStore store, List<ChatMessage> outbound,
            string agentInvocationId, string agentAttemptId)
            => LlmRequestBudgetGuard.Prepare(
                store,
                request.SessionId,
                outbound,
                llmTools,
                effectiveLlmConfig,
                workUnitInputCapacity: request.UsageBudget?.MaxInputTokens,
                logger: logger,
                purpose: LlmCallPurposes.Agent,
                invocationId: agentInvocationId,
                attemptId: agentAttemptId);

        public LlmRequestBudgetResult PrepareInitial(ContextUsageSnapshotStore store, List<ChatMessage> untrimmedOutbound,
            int round, string agentInvocationId, string agentAttemptId)
        {
            try
            {
                return Prepare(store, untrimmedOutbound, agentInvocationId, agentAttemptId);
            }
            catch (LlmInputBudgetExceededException ex)
            {
                // **硬保护救不了这种请求**：warm-prefix 候选与 Prepare 共用同一个受保护尾部地板
                // （同一个 ComputeProtectedTailStart），而 Prepare 额外做了工具载荷驱逐（token 更少）。
                // 因此凡 Prepare 抛超限，压缩后的整请求只会比裁剪后**更大** ⇒ 不做无谓的摘要调用，
                // 直接保持 fail-closed（异常自带不可裁剪地板分解，便于归因）。
                logger.LogError(
                    "[AgentExec:ContextBudget] Outbound request exceeds input limit beyond the untrimmable floor; warm-prefix compaction cannot help session={Session} round={Round} error={Error}",
                    request.SessionId,
                    round + 1,
                    ex.Message);
                throw;
            }
        }

        public async Task ReportTrimAsync(LlmRequestBudgetResult budgetedRequest, int round)
        {
            // 请求副本裁剪是**独立事实**：完整会话记录仍在，只影响这一次出站副本。
            // 计时与事件都单独登记，不与「已压缩」混用。
            turnTimings.RegisterRequestTrim(budgetedRequest.RemovedMessageCount);
            logger.LogWarning(
                "[AgentExec:ContextBudget] Trimmed outbound history session={Session} round={Round} removed={Removed} estimated={Estimated} rawEstimated={RawEstimated} inputLimit={InputLimit} calibration={Calibration:F3}",
                request.SessionId,
                round + 1,
                budgetedRequest.RemovedMessageCount,
                budgetedRequest.Snapshot.UsedTokens,
                budgetedRequest.Snapshot.RawEstimatedTokens,
                budgetedRequest.EffectiveInputLimit,
                budgetedRequest.Snapshot.PromptCalibrationRatio);

            // 事件**每次 dispatch 只发一次**（有界）：后续轮次的裁剪计入计时聚合，
            // 不重复发 canonical 事件（诊断 §4.1 记录过连续 15+ 轮 removed=91 的噪声）。
            if (!_requestTrimEventEmitted)
            {
                _requestTrimEventEmitted = true;
                await contextManager.EmitRequestCopyTrimmedAsync(
                    request.SessionId,
                    request.WorkspaceId,
                    new
                    {
                        sessionId = request.SessionId,
                        round = round + 1,
                        invocationId = BuildLlmInvocationId(request, round, "agent"),
                        removedMessages = budgetedRequest.RemovedMessageCount,
                        estimatedAfterTokens = budgetedRequest.Snapshot.UsedTokens,
                        rawEstimatedTokens = budgetedRequest.Snapshot.RawEstimatedTokens,
                        effectiveInputLimit = budgetedRequest.EffectiveInputLimit,
                        calibration = budgetedRequest.Snapshot.PromptCalibrationRatio,
                        // 明确区分：这不是持久摘要压缩，完整会话记录仍然保留。
                        durableCompaction = false,
                        completeSessionHistoryRetained = true,
                    },
                    request.ExecutionIdentity?.TraceId,
                    CancellationToken.None);
            }
        }
    }
}
