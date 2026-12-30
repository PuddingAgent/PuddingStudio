using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using System.Text;

namespace PuddingRuntime.Services;

internal static class StreamingRequest
{
    internal static async IAsyncEnumerable<ServerSentEventFrame> RunAsync(AgentTurnOrchestrator services, StreamingTurnState turn)
    {
        turn.CompactionFailureReason = null;
        turn.CompactionEvidence = null;
        // Usage is per provider invocation. Never carry a previous round's usage
        // into a round whose provider omitted usage.
        turn.Usage = null;
        turn.RoundSw = System.Diagnostics.Stopwatch.StartNew();
        turn.RoundDeltaFrames = 0;
        turn.RoundThinkingFrames = 0;

        // ── 检查点：取消 / 最大耗时 / 最大工具调用 ──
        if (turn.Ct.IsCancellationRequested)
        {
            var deadlineReached =
                turn.Request.ExecutionDeadlineUtc is { } deadline &&
                DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
            turn.TerminalStreamStatus = deadlineReached ? "timed_out" : "cancelled";
            services._logger.LogInformation(
                "[AgentExec:Stream] {Termination} session={Session}",
                deadlineReached ? "Timed out" : "Cancelled",
                turn.Request.SessionId);
            var cancelledFrame = deadlineReached
                ? ServerSentEventFrame.Json(
                    SseEventTypes.Error,
                    new
                    {
                        code = TerminalErrorCodes.ExecutionTimeout,
                        message = $"执行超时 ({turn.MaxElapsed.TotalSeconds}s)",
                        status = turn.TerminalStreamStatus,
                    })
                : ServerSentEventFrame.Json(
                    SseEventTypes.Cancelled,
                    new { message = "已取消", status = turn.TerminalStreamStatus });
            await turn.StreamOutput.AppendAsync(cancelledFrame);
            yield return cancelledFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }
        if (turn.PerfTotalSw.Elapsed > turn.MaxElapsed)
        {
            turn.TerminalStreamStatus = "timed_out";
            turn.Reply = $"Execution exceeded max elapsed time ({turn.MaxElapsed.TotalSeconds}s).";
            services._logger.LogWarning("[AgentExec:Stream] MaxElapsed={Max} exceeded", turn.MaxElapsed);
            var timeoutFrame = ServerSentEventFrame.Json(
                SseEventTypes.Error,
                new
                {
                    code = TerminalErrorCodes.ExecutionTimeout,
                    message = $"执行超时 ({turn.MaxElapsed.TotalSeconds}s)",
                    status = turn.TerminalStreamStatus,
                });
            await turn.StreamOutput.AppendAsync(timeoutFrame);
            yield return timeoutFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }
        var budgetBeforeRound = turn.UsageBudgetTracker.EvaluateBeforeRound();
        turn.LoopCtx.Audit?.Guard("usage_budget", budgetBeforeRound.ShouldStop, turn.TurnTimings.ModelCalls + 1);
        if (budgetBeforeRound.ShouldStop)
        {
            turn.TerminalStreamStatus = "budget_exhausted";
            turn.Reply = budgetBeforeRound.Message ?? "WorkUnit usage budget exhausted.";
            services._logger.LogError(
                "[AgentExec:WorkUnitBudget] Refused streaming LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cost={Cost}",
                turn.Request.SessionId,
                turn.Round + 1,
                budgetBeforeRound.ErrorCode,
                budgetBeforeRound.InputTokens,
                budgetBeforeRound.OutputTokens,
                budgetBeforeRound.Cost);
            var budgetFrame = ServerSentEventFrame.Json(
                SseEventTypes.Error,
                new
                {
                    code = budgetBeforeRound.ErrorCode,
                    message = turn.Reply,
                    status = turn.TerminalStreamStatus,
                });
            await turn.StreamOutput.AppendAsync(budgetFrame);
            yield return budgetFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }
        turn.LoopCtx.Audit?.Guard("max_tool_calls", turn.TotalToolCalls >= turn.MaxToolCallsTotal);
        if (turn.Ptc is null && turn.TotalToolCalls >= turn.MaxToolCallsTotal)
        {
            turn.HitToolLimit = true;
            services._logger.LogWarning(
                "[AgentExec:Stream] MaxToolCallsTotal={Max} reached",
                turn.MaxToolCallsTotal);
            var maxToolFrame = ServerSentEventFrame.Json(
                SseEventTypes.Error,
                new { message = $"工具调用次数已达上限 ({turn.MaxToolCallsTotal})" });
            await turn.StreamOutput.AppendAsync(maxToolFrame);
            yield return maxToolFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        turn.StreamRoundsStarted = turn.Round + 1;
        if (turn.Ptc is { ToolsClosed: true } && turn.LlmTools.Count != 0)
        {
            turn.LlmTools.Clear();
            turn.ToolSpecChangedForNextRound = true;
        }
        turn.ToolSpecChangedForNextRound |= services.ToolCatalog.RefreshDynamicToolCatalog(turn.EffectiveCapability, turn.Template, turn.CatalogRequest,
            turn.LoadedToolIds, ref turn.ToolCatalogRevision, ref turn.FrozenTools, turn.LlmTools, turn.Ptc);
        turn.AllLlmTools = turn.FrozenTools.AllLlmTools;
        turn.ExposedToolIds = turn.LlmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 发送 context 帧（仅第1轮）
        if (turn.Round == 0)
        {
            // 命名修正：此处只代表「上下文就绪」（模型尚未调用），
            // 供应商 TTFT 由后面的 PROVIDER_TTFT 记录，二者不可混用。
            services._logger.LogInformation(
                "[AgentExec:Perf] CONTEXT_READY session={Session} totalElapsed={Ms}ms historyLoad={HistoryMs}ms contextBuild={ContextMs}ms slowestStages={Stages}",
                turn.Request.SessionId, turn.PerfTotalSw.ElapsedMilliseconds,
                turn.PerfHistorySw.ElapsedMilliseconds, turn.PerfContextSw.ElapsedMilliseconds,
                turn.SlowestContextStages);
            turn.TurnTimings.MarkContextReady();
            services._logger.LogDebug("[Diag] Stream round={Round} session={Session} tools={ToolCount} maxRounds={MaxRounds}",
                turn.Round, turn.Request.SessionId, turn.LlmTools.Count, turn.MaxRounds);
            var contextFrame = services.ToolProtocol.BuildStreamContextFrame(turn.History, turn.Template, turn.EffectiveCapability);
            yield return ServerSentEventFrame.Json(SseEventTypes.Context, contextFrame);
        }

        turn.HasToolCalls = false;
        turn.AccumulatedToolCalls = new List<AccumulatedToolCall>();
        turn.InvalidPtcDelta = false;
        turn.SynthesizedToolCallIndexes = new HashSet<int>();
        turn.ContinuationState = null;
        turn.LlmFinishReason = null;
        turn.ReplyBuf = new StringBuilder();
        turn.ReasoningBuf = new StringBuilder();

        turn.LlmPrepareStartedAt = DateTimeOffset.UtcNow;
        turn.TurnTimings.BeginPrepare();
        turn.LlmPrepareSw = System.Diagnostics.Stopwatch.StartNew();
        var injectStartedAt = DateTimeOffset.UtcNow;
        var injectSw = System.Diagnostics.Stopwatch.StartNew();
        var steeringCount = await services.Steering.TryInjectSteeringMessageAsync(
            turn.Request,
            turn.Instance.AgentInstanceId,
            turn.History,
            turn.Round,
            turn.StreamTrace,
            turn.Ct);
        turn.LoopCtx.Audit?.Steering(steeringCount);
        var correction = turn.Ptc?.CorrectionFor(turn.Round);
        turn.InjectedHistory = (await services.Input.BuildInjectedHistoryAsync(turn.History, turn.Ct, correction)).ToList();
        injectSw.Stop();
        await services.Telemetry.RecordActivityAsync(
            turn.StreamTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "agent.history.inject_secrets",
            status: RuntimeActivityStatuses.Succeeded,
            injectStartedAt,
            endedAt: DateTimeOffset.UtcNow,
            durationMs: injectSw.ElapsedMilliseconds,
            summary: "Injected KeyVault placeholders into outbound LLM history.",
            metadata: new Dictionary<string, string>
            {
                ["round"] = (turn.Round + 1).ToString(),
                ["message_count"] = turn.InjectedHistory.Count.ToString(),
                ["system_user_message_count"] = turn.InjectedHistory.Count(m => m.Role is ChatRole.System or ChatRole.User).ToString(),
            },
            error: null,
            ct: CancellationToken.None);

        turn.ContextUsageSnapshot = null;
        var toolSpecChangedThisRound = turn.ToolSpecChangedForNextRound;
        turn.ToolSpecChangedForNextRound = false;
        turn.RoundPrefixChangeReason = turn.RehydratedFromDbThisDispatch && turn.Round == 0
            ? PrefixChangeReasons.SessionRehydrated
            : turn.SystemPromptEpochChanged && turn.Round == 0
                ? PrefixChangeReasons.SystemPromptChanged
                : toolSpecChangedThisRound
                    ? PrefixChangeReasons.ToolSpecChanged
                    : null;
        // R1：本轮请求身份。Prepare 会**发布**当前准备请求，因此身份必须先算出来带上；
        // 主调用与流式 usage 落账也共用它。放在轮次作用域（不是 if 块内），
        // 因为 done 帧前的 usage 落账在块外。
        turn.AgentInvocationId = TurnTelemetry.BuildLlmInvocationId(turn.Request, turn.Round, "agent");
        turn.AgentAttemptId = turn.AgentInvocationId + ":a" + (turn.ProviderInputRecoveryAttempted ? 1 : 0);
        if (services._contextUsageSnapshotStore is not null)
        {
            // 与 Buffered 共用 warm-prefix checkpoint；失败保留原历史，不再静默驱逐。
            // ADR-095 D2：候选只来自软阈值且请求仍安全时，摘要生成不进入发送关键路径
            // （outcome.Disposition = DeferredSoft），此处只做归因，不产生等待。
            // Evaluate every request boundary; even a few large records can exceed capacity.
            {
                var compaction = await services.CompactionCoordinator.TryWarmPrefixCompactionAsync(
                    turn.Request,
                    turn.Instance.AgentInstanceId,
                    turn.History,
                    turn.InjectedHistory,
                    turn.LlmTools,
                    turn.EffectiveLlmConfig,
                    turn.Round,
                    turn.Ct, turn.WarmPrefixMaintenance);
                turn.CompactionFailureReason = compaction.SkipReason;
                turn.CompactionEvidence = compaction.DiagnosticEvidence;
                turn.TurnTimings.RegisterCompactionAttempt(
                    compaction.DurationMs,
                    compaction.Compacted,
                    compaction.DeferredSoft);
                turn.RequestBudget.RecordAttempt(compaction);
                if (compaction.Compacted)
                {
                    turn.RoundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                    turn.InjectedHistory = (await services.Input.BuildInjectedHistoryAsync(turn.History, turn.Ct, correction)).ToList();
                }
            }

            // F3 逐轮硬保护：未裁剪的 outbound 必须在 Prepare 之前留存
            // （Prepare 只返回新列表，不改动输入列表）。
            var untrimmedOutbound = turn.InjectedHistory;
            var budgetedRequest = turn.RequestBudget.PrepareInitial(
                services._contextUsageSnapshotStore, untrimmedOutbound, turn.Round, turn.AgentInvocationId, turn.AgentAttemptId);

            turn.InjectedHistory = budgetedRequest.Messages.ToList();
            turn.ContextUsageSnapshot = budgetedRequest.Snapshot;
            if (budgetedRequest.RemovedMessageCount > 0)
            {
                await turn.RequestBudget.ReportTrimAsync(budgetedRequest, turn.Round);

                // F3：`RemovedMessageCount > 0` 就是「未裁剪请求已越过有效上限」的证据
                // （无需额外计量）。此时同步压缩比每轮裁剪请求副本更能保住会话记忆连续性；
                // 软维护的「每 dispatch 一次」封顶**不得**屏蔽硬保护。
                if (turn.RequestBudget.ShouldAttemptHardProtection(turn.History.Count))
                {
                    var hard = await services.CompactionCoordinator.TryWarmPrefixCompactionAsync(
                        turn.Request,
                        turn.Instance.AgentInstanceId,
                        turn.History,
                        untrimmedOutbound,
                        turn.LlmTools,
                        turn.EffectiveLlmConfig,
                        turn.Round,
                        turn.Ct, turn.WarmPrefixMaintenance);
                    turn.CompactionFailureReason = hard.SkipReason;
                    turn.CompactionEvidence = hard.DiagnosticEvidence;
                    turn.TurnTimings.RegisterCompactionAttempt(hard.DurationMs, hard.Compacted, hard.DeferredSoft);
                    turn.RequestBudget.RecordHardProtection(hard);
                    if (hard.Compacted)
                    {
                        turn.RoundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                        turn.InjectedHistory = (await services.Input.BuildInjectedHistoryAsync(turn.History, turn.Ct, correction)).ToList();
                        var rePrepared = turn.RequestBudget.Prepare(
                            services._contextUsageSnapshotStore, turn.InjectedHistory, turn.AgentInvocationId, turn.AgentAttemptId);
                        turn.InjectedHistory = rePrepared.Messages.ToList();
                        turn.ContextUsageSnapshot = rePrepared.Snapshot;
                        services._logger.LogInformation(
                            "[AgentExec:ContextBudget] Hard-protection compaction applied mid-turn session={Session} round={Round} remainingTrim={RemainingTrim}",
                            turn.Request.SessionId,
                            turn.Round + 1,
                            rePrepared.RemovedMessageCount);
                    }
                }
            }
        }

        // S01-B：请求准备边界——冻结本请求的上下文层归因与 usage 估算。
        // 此后同 session 的后续请求覆盖 store 不会改写本次落账的 shape。
        turn.RequestContext = services.Telemetry.FreezeRequestContext(turn.Request.SessionId);
        // R1：复用本轮开始时算好的身份（Prepare 已按同一身份冻结记录）。
        turn.LlmInvocationId = turn.AgentInvocationId;
        turn.LlmAttemptId = turn.AgentAttemptId;

        await TurnInput.EnsureCurrentTurnInputPresentWithRecoveryAsync(
    turn.InjectedHistory,
    turn.Request,
    recoveryCt => services._contextManager.TryFindCurrentTurnMessageByInputHashAsync(
        turn.Request.SessionId,
        TurnInput.ComputeCurrentTurnInputHash(turn.Request),
        recoveryCt),
    services._logger,
    turn.Ct);
        turn.InjectedHistory = turn.VisionContinuation.Prepare(turn.InjectedHistory);
        turn.InjectedHistory = turn.LoopCtx.CostFeedback?.Prepare(turn.InjectedHistory, turn.LlmTools, turn.EffectiveLlmConfig?.ModelId,
            turn.VisionContinuation.Active || turn.ContextUsageSnapshot?.MessageCount != turn.InjectedHistory.Count ? null : turn.ContextUsageSnapshot,
            turn.Request) ?? turn.InjectedHistory;

        // 只在续跑请求末尾追加固定提示，不改系统前缀或持久历史。重整上下文后再次核对结果。
        turn.ResumeFailure = turn.PendingRecovery is not null && !turn.Recovery!.HasLastResult(turn.InjectedHistory)
            ? turn.PendingRecovery : null;
    }
}
