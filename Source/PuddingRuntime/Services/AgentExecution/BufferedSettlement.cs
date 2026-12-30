using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

internal static class BufferedSettlement
{
    internal static async Task<RuntimeDispatchResult> RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        if (!turn.TerminatedByCancellationOrTimeout
            && (turn.Template.Memory?.EnableSessionMemory == true
             || turn.Template.Memory?.EnableWorkspaceMemory == true))
        {
            services._memory.WriteBack(
                turn.FinalMessage,
                turn.Request.SessionId,
                turn.Request.WorkspaceId,
                turn.Instance.AgentInstanceId,
                turn.Instance.AgentInstanceId);
        }

        if (!turn.TerminatedByCancellationOrTimeout
            && !turn.Request.SuppressContextAutoCompaction)
        {
            // T5：可选维护移到**终态之后**（ExecuteAsync 返回即终态，维护不得拖住它）。
            // 快照在此同步取，避免维护与后续 Turn 并发遍历同一个 List。
            var bufferedMaintenanceSnapshot = turn.History.ToList();
            var bufferedMaintenanceWindow =
                turn.EffectiveLlmConfig?.MaxContextTokens ?? turn.Template.Runtime?.MaxContextTokens ?? 8192;
            services._postTurnMaintenance.Schedule(
                turn.Request.WorkspaceId,
                turn.Request.SessionId,
                "buffered_post_turn_auto_compaction",
                maintenanceCt => services._contextManager.TrimHistoryAsync(
                    turn.Request.SessionId,
                    bufferedMaintenanceSnapshot,
                    bufferedMaintenanceWindow,
                    preferDbContextWindow: false,
                    turn.Request.WorkspaceId,
                    turn.Instance.AgentInstanceId,
                    maintenanceCt,
                    // 窗口预留必须等于「本轮真实申请的输出上限」，而不是资源池登记的模型最大输出能力
                    // （deepseek-flash 登记 393,216 ⇒ 1M 窗口只剩 605,760 可用输入，39% 被锁在输出侧）。
                    // LlmReplyBudget.ResolveRequestTokens 与请求侧同口径（共用 PerTurnOutputCapTokens），
                    // 且未登记时原样透传 null，交给下游的 2048 回落 —— 不能返回 0，否则会绕过回落。
                    maxOutputTokens: LlmReplyBudget.ResolveRequestTokens(turn.EffectiveLlmConfig?.MaxOutputTokens),
                    maxInputTokens: turn.EffectiveLlmConfig?.MaxInputTokens,
                    agentTemplateId: turn.Request.AgentTemplateId,
                    traceId: turn.Request.ExecutionIdentity?.TraceId,
                    query: turn.Request.MessageText,
                    currentMessageId: turn.Request.MessageId,
                    currentTurnId: turn.Request.ExecutionIdentity?.TurnId,
                    // R2：终态后维护 = 后台可选工作 ⇒ 提交前重验前台需求。
                    isBackground: true, autoTriggerRatio: (services._runtimeExecutionConfig?.GetOptions().ContextCompaction ?? new ContextMaintenanceOptions()).CommitRatio),
                // R2：候选身份 = 本轮终态时的历史形状 ⇒ 同一形状的重复调度直接合并。
                candidateKey: "buffered:" + WarmPrefixCompaction.ComputeRevisionHash(bufferedMaintenanceSnapshot));
        }
        services._contextManager.TouchHistoryAccess(turn.Request.SessionId, turn.SessionTimeout);
        services._sessionManager.Touch(turn.Request.SessionId);
        services._runtimeSessionStore.Touch(turn.Request.SessionId);

        // ExecuteAsync is a synchronous boundary: once it returns, the execution must be terminal.
        // Function-call rounds use `continue`, so the last tool call can otherwise leave state=Running
        // when the for-loop exhausts maxRounds.
        if (turn.ExecState == AgentExecutionState.Running)
        {
            if (turn.SubAgentBudget?.IsInGrace == true)
            {
                turn.ExecState = AgentExecutionState.BudgetExhausted;
                turn.StopReason = AgentLoopStopReason.BudgetExhausted;
                turn.SubAgentTerminalStatus = "budget_exhausted";
                turn.ExecutionError ??=
                    $"Sub-agent exhausted its cleanup grace ({turn.SubAgentBudget.GraceRounds} rounds); " +
                    "resume the preserved child session to continue with a fresh system budget.";
            }
            else
            {
                turn.ExecState = AgentExecutionState.Failed;
                turn.StopReason = AgentLoopStopReason.MaxRoundsReached;
                turn.ExecutionError ??=
                    $"Maximum agent rounds reached ({turn.MaxRounds}) before a final response.";
            }
            await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, turn.Ct));
        }

        var executeIsSuccess = turn.ExecState is AgentExecutionState.Completed or AgentExecutionState.WaitingEvent;
        if (AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(
                executeIsSuccess,
                turn.ToolFacts.FailureCount,
                turn.ToolFacts.TrailingFailureCount,
                turn.FinalMessage))
        {
            services._logger.LogWarning(
                "[AgentExec:OutcomePolicy] Downgraded {State} to Failed: final reply reports failure after {TrailingFailures} trailing tool failures. Session={Session}",
                turn.ExecState, turn.ToolFacts.TrailingFailureCount, turn.Request.SessionId);
            turn.ExecutionError = $"Outcome policy: {AgentTurnOrchestrator.Truncate(turn.FinalMessage.Trim(), 500)}";
            executeIsSuccess = false;
            turn.ExecState = AgentExecutionState.Failed;
            turn.StopReason = AgentLoopStopReason.Failed;
        }
        var finalErrorMessage = turn.ExecutionError
            ?? turn.ToolFacts.FirstFailureSummary
            ?? $"Execution ended with state={turn.ExecState}";

        turn.LoopCtx.Audit?.Guard("max_rounds", turn.StopReason == AgentLoopStopReason.MaxRoundsReached && turn.RoundsStarted >= turn.MaxRounds);
        turn.LoopCtx.Audit?.Guard("max_elapsed", turn.StopReason == AgentLoopStopReason.MaxElapsedReached);
        await services.FireHooksAsync(h => h.OnLoopCompleteAsync(
            turn.LoopCtx,
            turn.FinalMessage,
            turn.StopReason,
            turn.TerminatedByCancellationOrTimeout ? default : turn.Ct));
        if (!turn.TerminatedByCancellationOrTimeout)
            services.Journal.TryEnqueueSubconsciousConsolidationFallback(turn.Request, turn.Instance.AgentInstanceId, turn.FinalMessage);

        services._logger.LogInformation(
            "[AgentExec] End session={Session} state={State} reason={Reason} replyLen={Len}",
            turn.Request.SessionId, turn.ExecState, turn.StopReason, turn.FinalMessage.Length);

        // ── 记录终端状态 Activity ───────────────────────────────────
        turn.TotalSw.Stop();
        var terminalStatus = turn.ExecState switch
        {
            AgentExecutionState.Completed => RuntimeActivityStatuses.Succeeded,
            AgentExecutionState.WaitingEvent => RuntimeActivityStatuses.Deferred,
            AgentExecutionState.BudgetExhausted => RuntimeActivityStatuses.Deferred,
            AgentExecutionState.Cancelled => RuntimeActivityStatuses.Cancelled,
            _ => RuntimeActivityStatuses.Failed,
        };
        var terminalMetadata = new Dictionary<string, string>
        {
            ["agent_template_id"] = turn.Request.AgentTemplateId,
            ["session_id"] = turn.Request.SessionId,
            ["total_rounds"] = (services._journal.GetTurns(turn.Request.SessionId).Count - turn.JournalStartCount).ToString(),
            ["total_tool_calls"] = turn.TotalToolCalls.ToString(),
            ["total_elapsed_ms"] = turn.TotalSw.ElapsedMilliseconds.ToString(),
            ["stop_reason"] = turn.StopReason.ToString(),
        };
        if (turn.Usage is not null)
        {
            terminalMetadata["total_tokens"] = turn.Usage.TotalTokens?.ToString() ?? "0";
            terminalMetadata["prompt_tokens"] = turn.Usage.PromptTokens?.ToString() ?? "0";
            terminalMetadata["completion_tokens"] = turn.Usage.CompletionTokens?.ToString() ?? "0";
        }
        await services.Telemetry.RecordActivityAsync(
            turn.ExecTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "execute",
            status: terminalStatus,
            turn.ExecStartedAt,
            endedAt: DateTimeOffset.UtcNow,
            durationMs: turn.TotalSw.ElapsedMilliseconds,
            summary: $"Agent execution terminated with state: {turn.ExecState}",
            metadata: terminalMetadata,
            error: terminalStatus == RuntimeActivityStatuses.Failed
                ? new Exception(turn.ExecutionError ?? $"Execution {turn.ExecState}: {turn.StopReason}")
                : null,
            ct: CancellationToken.None);

        // 异步归档会话（不阻塞主流程）
        var archiver = services._sessionArchiver;
        if (archiver is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var msgs = turn.History.Select(h => (
                        Role: h.Role.ToString(),
                        Content: h.Content ?? "",
                        Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    )).ToList();
                    await archiver.ArchiveAsync(turn.Request.SessionId, turn.Request.WorkspaceId ?? "default",
                        turn.Template?.DisplayName ?? turn.Request.AgentTemplateId, msgs, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    services._logger.LogWarning(ex, "[AgentExec] Session archive failed");
                }
            });
        }

        // 完成子代理运行归档（ADR-021）
        await services.SubAgentRuns.TryCompleteSubAgentRunAsync(
            turn.SubAgentRunId, turn.Request.SessionId, executeIsSuccess,
            turn.FinalMessage, executeIsSuccess ? null : finalErrorMessage,
            turn.RoundsStarted, turn.TotalToolCalls, turn.TotalSw.ElapsedMilliseconds,
            turn.ToolFacts.FailureCount, turn.ToolFacts.OutputTruncatedCount, turn.ToolFacts.OutputChars, turn.ToolFacts.FirstFailureSummary,
            turn.SubAgentTerminalStatus,
            turn.Request.ExecutionIdentity,
            CancellationToken.None);

        var isSuccess = executeIsSuccess;
        return new RuntimeDispatchResult
        {
            SessionId       = turn.Request.SessionId,
            AgentInstanceId = turn.Instance.AgentInstanceId,
            ReplyText       = turn.FinalMessage,
            IsSuccess       = isSuccess,
            ExecutionState  = turn.ExecState,
            StopReason      = turn.StopReason.ToString(),
            ResumeAnchorId  = turn.ResumeAnchorId,
            ErrorMessage    = isSuccess ? null : finalErrorMessage,
            Usage           = turn.UsageBudgetTracker.CreateUsageSnapshot() ?? turn.Usage,
            PrefixSnapshot  = turn.LastPrefixSnapshot,
            TurnSteps       = services.Journal.CollectNewTurnSteps(turn.Request.SessionId, turn.JournalStartCount),
            ToolFailureCount = turn.ToolFacts.FailureCount,
            ToolOutputTruncatedCount = turn.ToolFacts.OutputTruncatedCount,
            ToolOutputChars = turn.ToolFacts.OutputChars,
            ToolFailureSummary = turn.ToolFacts.FirstFailureSummary,
        };
    }
}
