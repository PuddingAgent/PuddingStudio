using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

internal static class StreamingSettlement
{
    internal static async IAsyncEnumerable<ServerSentEventFrame> RunAsync(AgentTurnOrchestrator services, StreamingTurnState turn)
    {
        // ── 后处理：记忆写入 + JSONL + 历史裁剪 ─────────────────
        if (turn.FaultedByFuse && !string.IsNullOrWhiteSpace(turn.FaultSummary))
        {
            turn.History.Add(new ChatMessage(ChatRole.Assistant, turn.FaultSummary));
        }
        if (turn.TerminalStreamStatus is null)
            services.Journal.TryEnqueueStreamJsonl(turn.Request, turn.Instance.AgentInstanceId, turn.Reply, turn.Usage);

        if (turn.TerminalStreamStatus is null
            && (turn.Template.Memory?.EnableSessionMemory == true
             || turn.Template.Memory?.EnableWorkspaceMemory == true))
        {
            services._memory.WriteBack(
                turn.Reply,
                turn.Request.SessionId,
                turn.Request.WorkspaceId,
                turn.Instance.AgentInstanceId,
                turn.Instance.AgentInstanceId);
        }

        // Execution receipts belong in session diagnostics. AutoDream extracts durable, sourced notes.

        if (turn.TerminalStreamStatus is null
            && !turn.Request.SuppressContextAutoCompaction)
        {
            // T5：可选维护移到**终态之后** —— 不再让 done 帧与结果返回被维护耗时拖住
            // （事故实测最坏 20.760 s / 22.854 s 就发生在终态前的同步压缩上）。
            // 快照在此同步取（Turn 内），避免维护与后续 Turn 并发遍历同一个 List。
            var maintenanceSnapshot = turn.History.ToList();
            services._postTurnMaintenance.Schedule(
                turn.Request.WorkspaceId,
                turn.Request.SessionId,
                "stream_post_turn_auto_compaction",
                maintenanceCt => services._contextManager.TrimHistoryAsync(
                    turn.Request.SessionId,
                    maintenanceSnapshot,
                    turn.EffectiveLlmConfig?.MaxContextTokens ?? 0,
                    preferDbContextWindow: true,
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
                candidateKey: "stream:" + WarmPrefixCompaction.ComputeRevisionHash(maintenanceSnapshot));
        }
        services._contextManager.TouchHistoryAccess(turn.Request.SessionId, turn.SessionTimeout);
        services._sessionManager.Touch(turn.Request.SessionId);
        services._runtimeSessionStore.Touch(turn.Request.SessionId);

        // 子代理的 terminal 状态必须来自执行事实，而不是只看最终是否有文本。
        // 这能阻止 “工具超时/失败后 LLM 输出一段解释文本” 被上层误标为成功。
        var streamSuccess = turn.TerminalStreamStatus is null
            && turn.TerminalStreamError is null
            && (turn.Reply != "(no response)" || turn.HasExecutedAnyTool);
        if (AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(streamSuccess, turn.ToolFacts.FailureCount, turn.ToolFacts.TrailingFailureCount, turn.Reply))
        {
            services._logger.LogWarning(
                "[AgentExec:OutcomePolicy] Downgraded stream completion to Failed after {TrailingFailures} trailing tool failures. Session={Session}",
                turn.ToolFacts.TrailingFailureCount, turn.Request.SessionId);
            turn.TerminalStreamStatus = "failed";
            streamSuccess = false;
        }
        var exhausted = turn.EndedWithTools && turn.StreamRoundsStarted >= turn.MaxRounds && !turn.FaultedByFuse
            && turn.TerminalStreamStatus is null && turn.TerminalStreamError is null;
        turn.LoopCtx.Audit?.Guard("max_rounds", exhausted);
        turn.LoopCtx.Audit?.Guard("max_elapsed", turn.TerminalStreamStatus == "timed_out");
        var stopReason = turn.TerminalStreamStatus switch
        {
            "cancelled" => AgentLoopStopReason.Cancelled,
            "timed_out" => AgentLoopStopReason.MaxElapsedReached,
            "budget_exhausted" => AgentLoopStopReason.BudgetExhausted,
            _ when exhausted || turn.HitToolLimit => AgentLoopStopReason.MaxRoundsReached,
            _ when !streamSuccess || turn.FaultedByFuse => AgentLoopStopReason.Failed,
            _ => AgentLoopStopReason.Done
        };
        // Hook 与审计共享最终结论，失败降级前不能发送成功通知。
        var postLoopCt = stopReason == AgentLoopStopReason.Done ? turn.Ct : CancellationToken.None;
        if (stopReason == AgentLoopStopReason.Done)
            await services.FireHooksAsync(h => h.OnCompletedAsync(turn.LoopCtx, turn.Reply, postLoopCt));
        await services.FireHooksAsync(h => h.OnLoopCompleteAsync(turn.LoopCtx, turn.Reply, stopReason, postLoopCt));
        if (stopReason == AgentLoopStopReason.Done)
            services.Journal.TryEnqueueSubconsciousConsolidationFallback(turn.Request, turn.Instance.AgentInstanceId, turn.Reply);

        services._logger.LogInformation(
            "[AgentExec] STREAM end session={Session} replyLen={Len} usage={Usage}",
            turn.Request.SessionId, turn.Reply.Length, turn.Usage?.TotalTokens);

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
                    services._logger.LogWarning(ex, "[AgentExec] Stream session archive failed");
                }
            });
        }

        var finalUsage = turn.UsageBudgetTracker.CreateUsageSnapshot() ?? turn.Usage
            ?? new TokenUsageDto { ContextWindowTokens = turn.EffectiveLlmConfig?.MaxContextTokens ?? 0 };
        finalUsage = finalUsage with { ContextWindowTokens = turn.Usage?.ContextWindowTokens ?? turn.EffectiveLlmConfig?.MaxContextTokens };
        // 如果 LLM 未产生有效回复，但工具已执行，用最后工具结果作为回复
        if (turn.Reply == "(no response)" && turn.HasExecutedAnyTool)
        {
            turn.Reply = turn.LastToolResult;
        }
        services._logger.LogDebug("[Diag] Stream done session={Session} replyLen={Len} totalToolCalls={Ttc}",
            turn.Request.SessionId, turn.Reply.Length, turn.TotalToolCalls);

        // 完成子代理运行归档（ADR-021）
        var streamError = streamSuccess
            ? null
            : turn.TerminalStreamError?.Message
              ?? (turn.TerminalStreamStatus == "failed" ? turn.Reply : turn.ToolFacts.FirstFailureSummary)
              ?? "No response generated";
        await services.SubAgentRuns.TryCompleteSubAgentRunAsync(
            turn.StreamSubAgentRunId, turn.Request.SessionId, streamSuccess,
            turn.Reply, streamError,
            turn.StreamRoundsStarted, turn.TotalToolCalls, turn.PerfTotalSw.ElapsedMilliseconds,
            turn.ToolFacts.FailureCount, turn.ToolFacts.OutputTruncatedCount, turn.ToolFacts.OutputChars, turn.ToolFacts.FirstFailureSummary,
            turn.TerminalStreamStatus,
            turn.Request.ExecutionIdentity,
            CancellationToken.None);

                    // T-301: voice.enabled — 从 Agent 配置中读取。
        // 当 Agent 在消息中设置 voice 标记时自动触发 TTS 朗读。
        var voiceEnabled = true;
        var voiceTtsText = (string?)null;

        turn.LoopCtx.Audit?.Stop(stopReason);
        turn.TurnTimings.MarkCompleted();
        services._logger.LogInformation(
            "[AgentExec:Perf] TURN_COMPLETE session={Session} total={Total}ms contextReady={ContextReady}ms providerTtft={Ttft}ms firstContent={FirstContent}ms model={Model}ms tools={Tool}ms rounds={Rounds} toolCalls={ToolCalls}",
            turn.Request.SessionId,
            turn.TurnTimings.ElapsedMs,
            turn.TurnTimings.ContextReadyMs,
            turn.TurnTimings.ProviderTtftMs,
            turn.TurnTimings.FirstContentFrameMs,
            turn.TurnTimings.ModelMs,
            turn.TurnTimings.ToolMs,
            turn.StreamRoundsStarted,
            turn.TotalToolCalls);

        var doneFrame = ServerSentEventFrame.Json(SseEventTypes.Done, new
        {
            reply = turn.Reply,
            usage = finalUsage,
            prefixSnapshot = turn.LastPrefixSnapshot,
            timings = turn.TurnTimings.ToPayload(),
            traceId = turn.StreamTrace.TraceId,
            sessionId = turn.Request.SessionId,
            messageId = turn.Request.MessageId,
            isError = turn.TerminalStreamError is not null || turn.TerminalStreamStatus is not null,
            error = turn.TerminalStreamError,
            errorId = turn.TerminalStreamError?.ErrorId,
            errorMessage = turn.TerminalStreamError?.Message
                ?? (turn.TerminalStreamStatus is null ? null : turn.Reply),
            terminalStatus = turn.TerminalStreamStatus,
            errorLocation = turn.TerminalStreamError?.Location,
            errorTimestampUtc = turn.TerminalStreamError?.TimestampUtc,
            errorCode = turn.TerminalStreamError?.ErrorCode,
            // 界面按因果码本地化（标题/大概原因/建议动作），并可直接取 error.reportText / error.reportJson
            // 作为「复制诊断信息」「下载 JSON」的载荷（可诊断基础设施设计 §12）。
            causeCode = turn.TerminalStreamError?.CauseCode,
            causeTitle = turn.TerminalStreamError?.CauseTitle,
            causeShortCause = turn.TerminalStreamError?.CauseShortCause,
            remediationHint = turn.TerminalStreamError?.RemediationHint,
            retryable = turn.TerminalStreamError?.Retryable,
            causePhase = turn.TerminalStreamError?.CausePhase,
            errorReportVersion = turn.TerminalStreamError?.ReportVersion,
            errorEvidence = turn.TerminalStreamError?.EvidenceJson,
            toolFailureCount = turn.ToolFacts.FailureCount,
            trailingToolFailureCount = turn.ToolFacts.TrailingFailureCount,
            toolOutputTruncatedCount = turn.ToolFacts.OutputTruncatedCount,
            toolOutputChars = turn.ToolFacts.OutputChars,
            toolFailureSummary = turn.ToolFacts.FirstFailureSummary,
            voice = voiceEnabled ? new { enabled = true, tts_text = voiceTtsText } : new { enabled = false, tts_text = (string?)null },
        });
        await turn.StreamOutput.AppendAsync(doneFrame);
        turn.StreamCompletedSuccessfully =
            turn.TerminalStreamError is null && turn.TerminalStreamStatus is null;
        if (!turn.FaultedByFuse
            && turn.TerminalStreamError is null
            && turn.TerminalStreamStatus is null)
            services._runtimeControl?.MarkSessionCompleted(turn.Request.SessionId);
        yield return doneFrame;
    }
}
