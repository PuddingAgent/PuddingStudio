using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

internal static class BufferedUsage
{
    internal static async Task<TurnRoundAction> RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        turn.LlmResp = turn.LlmResult.Response!;
        turn.Usage = turn.LlmResult.Usage;
        var callIssue = PtcTurn.CallIssue.None;
        if (turn.Ptc is not null && turn.LlmResp.ToolCalls is { Count: > 0 } calls)
        {
            callIssue = turn.Ptc.Capture(calls, turn.LlmResp.FinishReason, turn.LlmTools, turn.FrozenTools, out var safeCalls);
            turn.LlmResp = turn.LlmResp with { ToolCalls = safeCalls };
        }
        turn.LoopCtx.CostFeedback?.CompleteRound(System.Diagnostics.Stopwatch.GetElapsedTime(turn.ProviderStarted), turn.Usage,
            () => ContextUsageSnapshotStore.CountTokens(turn.LlmResp.Content, turn.EffectiveLlmConfig?.ModelId)
                + ContextUsageSnapshotStore.CountTokens(turn.LlmResp.ReasoningContent, turn.EffectiveLlmConfig?.ModelId)
                + (turn.LlmResp.ToolCalls?.Sum(call => ContextUsageSnapshotStore.CountTokens(call.Name + call.ArgumentsJson,
                    turn.EffectiveLlmConfig?.ModelId)) ?? 0));

        // ADR-043 Prefix Hash 数据流修复：LLM 调用成功后将本轮 prefix snapshot
        // 与 usage 一起写入 TokenUsageEvents，供 agent_diagnostics cache_health
        // 统计 distinct_prefix_hashes（此前快照只写入活动/遥测日志，从未落库）。
        if (turn.Usage is not null && services._tokenUsageRecorder is not null)
        {
            try
            {
                var canonicalToolNames = turn.LlmResp.ToolCalls?
                    .Select(call => HarnessToolCompatibilityAdapter
                        .Normalize(call.Name, call.ArgumentsJson)
                        .ToolName)
                    .ToArray() ?? [];
                if (canonicalToolNames.Length == 0 && callIssue == PtcTurn.CallIssue.None)
                {
                    var legacyLoopResponse = AgentLoopResponse.Parse(turn.LlmResp.Content ?? string.Empty);
                    if (legacyLoopResponse.IsStructured
                        && legacyLoopResponse.Status.Equals("CONTINUE", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(legacyLoopResponse.Tool?.Name))
                    {
                        canonicalToolNames =
                        [
                            HarnessToolCompatibilityAdapter.Normalize(
                                legacyLoopResponse.Tool.Name,
                                legacyLoopResponse.Tool.Args?.GetRawText() ?? "{}")
                            .ToolName,
                        ];
                    }
                }
                await services._tokenUsageRecorder.RecordAttributedRequiredAsync(
                    turn.Usage,
                    sourceType: "agent_llm",
                    // RunId 必须并入账本键：子代理运行的 TraceId 继承自父 Turn，同一父 Turn
                    // 内对同一池条目派发多次会得到相同 {Session}:{Trace}:{round}，撞
                    // UNIQUE(SourceType, SourceId) 导致第二次起的用量无法落库。
                    // 同一 run 的重试键不变（保留幂等），不同派发各自不同。
                    sourceId: $"{turn.Request.SessionId}:{turn.ExecTrace.TraceId}:{turn.Request.ExecutionIdentity?.RunId ?? "no-run"}:{turn.Round + 1}",
                    workspaceId: turn.Request.WorkspaceId,
                    sessionId: turn.Request.SessionId,
                    providerId: turn.Request.LlmProfile?.ProviderId ?? turn.Request.LlmConfig?.Endpoint,
                    modelId: turn.Request.LlmProfile?.ModelId ?? turn.Request.LlmConfig?.ModelId,
                    attribution: TurnTelemetry.BuildTokenUsageAttribution(
                        turn.Request,
                        turn.Round,
                        canonicalToolNames,
                        turn.RequestContext,
                        turn.LlmInvocationId,
                        turn.LlmAttemptId),
                    prefixSnapshot: turn.PrefixSnapshot,
                    occurredAtUtc: DateTimeOffset.UtcNow);
            }
            catch (Exception ex)
            {
                services._logger.LogWarning(ex,
                    "[AgentExec] Token usage recording deferred session={Session} round={Round}",
                    turn.Request.SessionId, turn.Round + 1);
            }
        }

        var budgetAfterRound = turn.UsageBudgetTracker.RecordInvocationUsage(turn.Usage);
        turn.LoopCtx.Audit?.Guard("usage_budget", budgetAfterRound.ShouldStop);
        if (budgetAfterRound.ShouldStop)
        {
            turn.StopReason = AgentLoopStopReason.BudgetExhausted;
            turn.ExecState = AgentExecutionState.BudgetExhausted;
            turn.SubAgentTerminalStatus = "budget_exhausted";
            turn.ExecutionError = budgetAfterRound.Message;
            turn.FinalMessage = budgetAfterRound.Message ?? "WorkUnit usage budget exhausted.";
            services._logger.LogWarning(
                "[AgentExec:WorkUnitBudget] Stopped after LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cacheHit={CacheHitTokens} cost={Cost}",
                turn.Request.SessionId,
                turn.Round + 1,
                budgetAfterRound.ErrorCode,
                budgetAfterRound.InputTokens,
                budgetAfterRound.OutputTokens,
                budgetAfterRound.CacheHitTokens,
                budgetAfterRound.Cost);
            await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, turn.Ct));
            return TurnRoundAction.Stop;
        }

        if (callIssue != PtcTurn.CallIssue.None)
        {
            if (turn.Ptc!.TryScheduleCorrection(callIssue, turn.Round, turn.MaxRounds, services._logger))
            {
                if (turn.Ptc.DeferredToolIds.Count > 0)
                    turn.ToolSpecChangedForNextRound |= services.ToolCatalog.CommitToolPromotion(turn.Request.SessionId, turn.FrozenTools,
                        turn.LoadedToolIds, turn.LlmTools, turn.Ptc.DeferredToolIds).IsExposureEpochChange;
                turn.LoopCtx.Audit?.Retry();
                return TurnRoundAction.Retry;
            }
            turn.ExecState = AgentExecutionState.Failed;
            turn.StopReason = AgentLoopStopReason.Failed;
            turn.ExecutionError = turn.FinalMessage = turn.Ptc.RejectionMessage(callIssue);
            return TurnRoundAction.Stop;
        }

        // Note: the LLM call (facade / legacy) and error handling
        // are now delegated to AgentExecutionLlmInvoker.
        turn.LlmSw.Stop();
        // Model output is execution data, not a diagnostic copy. Preserve it verbatim:
        // redaction here can corrupt JSON/tool decisions and prevents confidential tasks.
        turn.RawText = turn.LlmResp.Content ?? "{}";
        // The sub-agent inspector is an explicit execution-audit surface. Preserve the
        // provider's reasoning payload verbatim so operators can inspect what the model
        // actually returned; only bound the event size below.
        var rawReasoning = turn.LlmResp.ReasoningContent ?? "";
        services.Telemetry.ReportMeaningfulProgress(
            turn.Request,
            "llm.completed",
            turn.RawText + "\u001f" + string.Join(
                "\u001e",
                turn.LlmResp.ToolCalls?.Select(call => $"{call.Name}:{call.ArgumentsJson}") ?? []));
        const int subAgentMessagePreviewLimit = 2048;
        const int subAgentReasoningPreviewLimit = 4096;
        await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.llm.completed", new
        {
            sub_agent_id = turn.Request.SessionId,
            round = turn.Round + 1,
            duration_ms = turn.LlmSw.ElapsedMilliseconds,
            prompt_tokens = turn.Usage?.PromptTokens,
            completion_tokens = turn.Usage?.CompletionTokens,
            total_tokens = turn.Usage?.TotalTokens,
            cache_hit_tokens = turn.Usage?.PromptCacheHitTokens,
            cache_miss_tokens = turn.Usage?.PromptCacheMissTokens,
            tool_call_count = turn.LlmResp.ToolCalls?.Count ?? 0,
            message_preview = AgentTurnOrchestrator.Truncate(turn.RawText, subAgentMessagePreviewLimit),
            message_truncated = turn.RawText.Length > subAgentMessagePreviewLimit,
            reasoning_available = !string.IsNullOrWhiteSpace(rawReasoning),
            reasoning_chars = rawReasoning.Length,
            reasoning_preview = AgentTurnOrchestrator.Truncate(rawReasoning, subAgentReasoningPreviewLimit),
            reasoning_truncated = rawReasoning.Length > subAgentReasoningPreviewLimit,
        });

        services._logger.LogInformation(
            "[AgentExec] LLM round={Round}/{Max} session={Session} elapsed={Ms}ms",
            turn.Round + 1, turn.MaxRounds, turn.Request.SessionId, turn.LlmSw.ElapsedMilliseconds);

        return TurnRoundAction.Next;
    }
}
