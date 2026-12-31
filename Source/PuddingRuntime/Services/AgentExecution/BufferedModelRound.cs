using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using System.Text.Json;

namespace PuddingRuntime.Services;

internal static class BufferedModelRound
{
    internal static async Task<TurnRoundAction> RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        string? compactionFailureReason = null;
        IReadOnlyDictionary<string, string>? compactionEvidence = null;
        // ── 检查点 A：取消 / 冻结 ─────────────────────────────
        if (turn.Ct.IsCancellationRequested || services._controlRegistry.IsFrozen(turn.Request.SessionId))
        {
            var deadlineReached =
                turn.Request.ExecutionDeadlineUtc is { } deadline &&
                DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
            // A child that reaches its absolute deadline is still a resumable budget
            // checkpoint even if one long provider/tool operation consumed the reserved
            // cleanup window before the next loop boundary could inject the grace notice.
            var subAgentDeadlineReached = deadlineReached && turn.SubAgentBudget is not null;
            turn.StopReason = subAgentDeadlineReached
                ? AgentLoopStopReason.BudgetExhausted
                : deadlineReached
                    ? AgentLoopStopReason.MaxElapsedReached
                : AgentLoopStopReason.Cancelled;
            turn.ExecState = subAgentDeadlineReached
                ? AgentExecutionState.BudgetExhausted
                : deadlineReached
                    ? AgentExecutionState.Failed
                : AgentExecutionState.Cancelled;
            turn.SubAgentTerminalStatus = subAgentDeadlineReached
                ? "budget_exhausted"
                : deadlineReached
                    ? "timed_out"
                : "cancelled";
            turn.ExecutionError = subAgentDeadlineReached
                ? "Sub-agent cleanup grace reached the hard execution deadline; the preserved session can be resumed with a fresh system budget."
                : deadlineReached
                    ? $"Execution timed out at {turn.Request.ExecutionDeadlineUtc:O}."
                : "Execution cancelled.";
            if (turn.FinalMessage == "(no response)")
                turn.FinalMessage = turn.ExecutionError;
            await services.FireHooksAsync(h => h.OnCancelledAsync(turn.LoopCtx, default));
            return TurnRoundAction.Stop;
        }

        // ── 检查点 B：最大总耗时 ──────────────────────────────
        if (turn.SubAgentBudget is not null)
        {
            var budgetDecision = turn.SubAgentBudget.EvaluateBeforeRound(turn.Round, turn.TotalSw.Elapsed, turn.TotalToolCalls);
            foreach (var notice in budgetDecision.Notices)
            {
                turn.History.Add(new ChatMessage(ChatRole.System, notice.Message));
                await services.SubAgentRuns.TryAppendSubAgentEventAsync(
                    turn.SubAgentRunId,
                    ConversationEventTypes.SubAgentBudgetNotice,
                    new
                    {
                        sub_agent_id = turn.Request.SessionId,
                        kind = notice.Kind,
                        round = turn.Round + 1,
                        primary_max_rounds = turn.SubAgentBudget.PrimaryMaxRounds,
                        grace_rounds = turn.SubAgentBudget.GraceRounds,
                        remaining_grace_rounds = budgetDecision.RemainingGraceRounds,
                        elapsed_ms = turn.TotalSw.ElapsedMilliseconds,
                    });
            }

            if (budgetDecision.ShouldStop)
            {
                turn.StopReason = AgentLoopStopReason.BudgetExhausted;
                turn.ExecState = AgentExecutionState.BudgetExhausted;
                turn.SubAgentTerminalStatus = "budget_exhausted";
                turn.ExecutionError =
                    $"Sub-agent exhausted its cleanup grace ({turn.SubAgentBudget.GraceRounds} rounds); " +
                    "resume the preserved child session to continue with a fresh system budget.";
                if (turn.FinalMessage == "(no response)")
                    turn.FinalMessage = turn.ExecutionError;
                await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, default));
                return TurnRoundAction.Stop;
            }
        }
        else if (turn.TotalSw.Elapsed > turn.MaxElapsed)
        {
            services._logger.LogWarning(
                "[AgentExec] MaxElapsed={Max} exceeded session={Session}",
                turn.MaxElapsed, turn.Request.SessionId);
            turn.StopReason = AgentLoopStopReason.MaxElapsedReached;
            turn.ExecState  = AgentExecutionState.Failed;
            turn.SubAgentTerminalStatus = "timed_out";
            turn.ExecutionError = $"Execution exceeded max elapsed time ({turn.MaxElapsed.TotalSeconds}s).";
            turn.FinalMessage = turn.ExecutionError;
            await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, turn.Ct));
            return TurnRoundAction.Stop;
        }

        var budgetBeforeRound = turn.UsageBudgetTracker.EvaluateBeforeRound();
        turn.LoopCtx.Audit?.Guard("usage_budget", budgetBeforeRound.ShouldStop, turn.TurnTimings.ModelCalls + 1);
        if (budgetBeforeRound.ShouldStop)
        {
            turn.StopReason = AgentLoopStopReason.BudgetExhausted;
            turn.ExecState = AgentExecutionState.BudgetExhausted;
            turn.SubAgentTerminalStatus = "budget_exhausted";
            turn.ExecutionError = budgetBeforeRound.Message;
            turn.FinalMessage = budgetBeforeRound.Message ?? "WorkUnit usage budget exhausted.";
            services._logger.LogError(
                "[AgentExec:WorkUnitBudget] Refused LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cost={Cost}",
                turn.Request.SessionId,
                turn.Round + 1,
                budgetBeforeRound.ErrorCode,
                budgetBeforeRound.InputTokens,
                budgetBeforeRound.OutputTokens,
                budgetBeforeRound.Cost);
            await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, turn.Ct));
            return TurnRoundAction.Stop;
        }

        turn.RoundsStarted = turn.Round + 1;
        if (turn.Ptc is { ToolsClosed: true } && turn.LlmTools.Count != 0)
        {
            turn.LlmTools.Clear();
            turn.ToolSpecChangedForNextRound = true;
        }
        turn.ToolSpecChangedForNextRound |= services.ToolCatalog.RefreshDynamicToolCatalog(turn.EffectiveCapability, turn.Template, turn.CatalogRequest,
            turn.LoadedToolIds, ref turn.ToolCatalogRevision, ref turn.FrozenTools, turn.LlmTools, turn.Ptc);
        turn.AllLlmTools = turn.FrozenTools.AllLlmTools;
        turn.ExposedToolIds = turn.LlmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await services.FireHooksAsync(h => h.OnRoundStartAsync(turn.LoopCtx, turn.Round, turn.Ct));
        turn.TurnStart = DateTimeOffset.UtcNow;
        await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.round.started", new
        {
            sub_agent_id = turn.Request.SessionId,
            round = turn.Round + 1,
            max_rounds = turn.MaxRounds,
            grace_rounds = turn.SubAgentBudget?.GraceRounds ?? 0,
            in_grace = turn.SubAgentBudget?.IsInGrace == true,
            tool_calls = turn.TotalToolCalls,
        });

        // ── LLM 调用 ──────────────────────────────────────────
        turn.TurnTimings.BeginPrepare();
        turn.LlmSw = System.Diagnostics.Stopwatch.StartNew();
        services.Telemetry.ReportLiveness(turn.Request, "llm.started");
        // 当前 provider request 的工具定义已冻结；上轮 search_tools 的单调追加从本轮生效。

        var steeringCount = await services.Steering.TryInjectSteeringMessageAsync(
            turn.Request,
            turn.Instance.AgentInstanceId,
            turn.History,
            turn.Round,
            turn.ExecTrace,
            turn.Ct);
        turn.LoopCtx.Audit?.Steering(steeringCount);
        var correction = turn.Ptc?.CorrectionFor(turn.Round);
        // Match the original input once per dispatch, even on a round-zero retry.
        // Steering and tool results can change the tail, so anchor at the original user.
        if (services._skillEnforcer is not null && turn.TurnSkills is null)
        {
            turn.TurnSkills = [];
            var skillOwnerId = !string.IsNullOrWhiteSpace(turn.Request.ConfigurationAgentInstanceId)
                ? turn.Request.ConfigurationAgentInstanceId
                : turn.Request.AgentInstanceId;
            IReadOnlyList<SkillEnforcementResult>? enforced = null;
            try
            {
                enforced = await services._skillEnforcer.EnforceAsync(
                    skillOwnerId, turn.Request.MessageText, turn.Ct);
            }
            catch (OperationCanceledException) when (turn.Ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                services._logger.LogWarning(
                    ex,
                    "[AgentExec:SkillEnforcer] Skill enforcement skipped for owner={Owner} session={Session}.",
                    skillOwnerId,
                    turn.Request.SessionId);
            }
            if (enforced is { Count: > 0 })
            {
                turn.LoopCtx.Audit?.Change("skill_injection");
                turn.TurnSkills = enforced.Select(result => new ChatMessage(ChatRole.System,
                    $"[AUTO-LOADED SKILL: {result.SkillId}]\n{result.MarkdownContent}")).ToArray();
                turn.History.InsertRange(turn.CurrentUserIndex, turn.TurnSkills);
            }
        }
        var injectedHistory = (await services.Input.BuildInjectedHistoryAsync(turn.History, turn.Ct, correction)).ToList();
        ContextUsageSnapshot? contextUsageSnapshot = null;
        var toolSpecChangedThisRound = turn.ToolSpecChangedForNextRound;
        turn.ToolSpecChangedForNextRound = false;
        string? roundPrefixChangeReason = turn.RehydratedFromDbThisDispatch && turn.Round == 0
            ? PrefixChangeReasons.SessionRehydrated
            : turn.SystemPromptEpochChanged && turn.Round == 0
                ? PrefixChangeReasons.SystemPromptChanged
                : toolSpecChangedThisRound
                    ? PrefixChangeReasons.ToolSpecChanged
                    : null;
        // R1：本轮请求身份（Prepare 发布 / 主调用 usage 落账共用；轮次作用域）。
        var agentInvocationId = TurnTelemetry.BuildLlmInvocationId(turn.Request, turn.Round, "agent");
        var agentAttemptId = agentInvocationId + ":a" + (turn.ProviderInputRecoveryAttempted ? 1 : 0);
        if (services._contextUsageSnapshotStore is not null)
        {
            // Warm-prefix checkpoint：原样重放当前 provider 请求并只在尾部追加固定摘要
            // 指令；摘要成功且确实缩小时才一次性替换旧历史。失败保留原 surface，
            // 禁止旧实现直接逐轮删除历史头部造成语义丢失和全前缀 miss。
            // Evaluate every request boundary; even a few large records can exceed capacity.
            {
                var compaction = await services.CompactionCoordinator.TryWarmPrefixCompactionAsync(
                    turn.Request,
                    turn.Instance.AgentInstanceId,
                    turn.History,
                    injectedHistory,
                    turn.LlmTools,
                    turn.EffectiveLlmConfig,
                    turn.Round,
                    turn.Ct, turn.WarmPrefixMaintenance);
                compactionFailureReason = compaction.SkipReason;
                turn.TurnTimings.RegisterCompactionAttempt(compaction.DurationMs, compaction.Compacted, compaction.DeferredSoft);
                compactionEvidence = compaction.DiagnosticEvidence;
                turn.RequestBudget.RecordAttempt(compaction);
                if (compaction.Compacted && compaction.Plan is not null)
                {
                    roundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                    injectedHistory = (await services.Input.BuildInjectedHistoryAsync(turn.History, turn.Ct, correction)).ToList();
                    await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.context.compacted", new
                    {
                        sub_agent_id = turn.Request.SessionId,
                        round = turn.Round + 1,
                        mode = "warm_prefix_checkpoint",
                        removed_messages = compaction.Plan.RemovedMessageCount,
                        messages_before = compaction.Plan.InitialMessageCount,
                        messages_after = turn.History.Count,
                        estimated_tokens_before = compaction.Plan.InitialUsedTokens,
                        // 必须用**加入真实摘要后重新计量**的 after；计划估算另字段标注。
                        measured_tokens_after = compaction.AppliedAfterUsedTokens,
                        plan_estimate_excluding_summary_tokens = compaction.Plan.EstimatedRetainedSnapshot.UsedTokens,
                        effective_input_limit = compaction.Plan.EffectiveInputLimit,
                        trigger_ratio = compaction.TriggerRatio,
                        target_ratio = compaction.TargetRatio,
                    });
                }
            }

            // F3 逐轮硬保护：未裁剪的 outbound 必须在 Prepare 之前留存。
            var untrimmedOutbound = injectedHistory;
            var budgetedRequest = turn.RequestBudget.PrepareInitial(
                services._contextUsageSnapshotStore, untrimmedOutbound, turn.Round, agentInvocationId, agentAttemptId);

            injectedHistory = budgetedRequest.Messages.ToList();
            contextUsageSnapshot = budgetedRequest.Snapshot;
            if (budgetedRequest.RemovedMessageCount > 0)
            {
                await turn.RequestBudget.ReportTrimAsync(budgetedRequest, turn.Round);

                // F3：`RemovedMessageCount > 0` 即「未裁剪请求已越过有效上限」的证据；
                // 软维护的每 dispatch 一次封顶不得屏蔽硬保护。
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
                    compactionFailureReason = hard.SkipReason;
                    turn.TurnTimings.RegisterCompactionAttempt(hard.DurationMs, hard.Compacted, hard.DeferredSoft);
                    compactionEvidence = hard.DiagnosticEvidence;
                    turn.RequestBudget.RecordHardProtection(hard);
                    if (hard.Compacted)
                    {
                        roundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                        injectedHistory = (await services.Input.BuildInjectedHistoryAsync(turn.History, turn.Ct, correction)).ToList();
                        var rePrepared = turn.RequestBudget.Prepare(
                            services._contextUsageSnapshotStore, injectedHistory, agentInvocationId, agentAttemptId);
                        injectedHistory = rePrepared.Messages.ToList();
                        contextUsageSnapshot = rePrepared.Snapshot;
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
        turn.RequestContext = services.Telemetry.FreezeRequestContext(turn.Request.SessionId);
        // R1：复用本轮开始时算好的身份（Prepare 已按同一身份冻结记录）。
        turn.LlmInvocationId = agentInvocationId;
        turn.LlmAttemptId = agentAttemptId;

        await TurnInput.EnsureCurrentTurnInputPresentWithRecoveryAsync(
    injectedHistory,
    turn.Request,
    recoveryCt => services._contextManager.TryFindCurrentTurnMessageByInputHashAsync(
        turn.Request.SessionId,
        TurnInput.ComputeCurrentTurnInputHash(turn.Request),
        recoveryCt),
    services._logger,
    turn.Ct);
        injectedHistory = turn.VisionContinuation.Prepare(injectedHistory);
        injectedHistory = turn.LoopCtx.CostFeedback?.Prepare(injectedHistory, turn.LlmTools, turn.EffectiveLlmConfig?.ModelId,
            turn.VisionContinuation.Active || contextUsageSnapshot?.MessageCount != injectedHistory.Count ? null : contextUsageSnapshot,
            turn.Request) ?? injectedHistory;

        turn.PrefixSnapshot = PrefixCacheSnapshotBuilder.Build(
            injectedHistory,
            turn.LlmTools,
            prefixChangeReason: roundPrefixChangeReason);
        turn.LastPrefixSnapshot = turn.PrefixSnapshot;
        await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.llm.started", new
        {
            sub_agent_id = turn.Request.SessionId,
            round = turn.Round + 1,
            provider_id = turn.Request.LlmProfile?.ProviderId,
            profile_id = turn.Request.LlmProfile?.ProfileId,
            model_id = turn.Request.LlmProfile?.ModelId,
            message_count = injectedHistory.Count,
            tool_count = turn.LlmTools.Count,
            prefix_hash = turn.PrefixSnapshot.PrefixHash,
            history_anchor_hash = turn.PrefixSnapshot.HistoryAnchorHash,
            prefix_change_reason = turn.PrefixSnapshot.PrefixChangeReason,
            serialization_version = turn.PrefixSnapshot.SerializationVersion,
            estimated_context_tokens = contextUsageSnapshot?.UsedTokens,
            current_message_id = turn.Request.MessageId,
            current_input_sha256 = TurnInput.ComputeCurrentTurnInputHash(turn.Request),
        });
        var textBudgetError = LlmRequestTextBudget.Validate(turn.Request, injectedHistory, turn.LlmTools, compactionFailureReason, compactionEvidence, turn.WarmPrefixMaintenance.ProtectionRequired);
        if (textBudgetError is not null)
            services._logger.LogWarning("[AgentExec:ContextBudget] {Code} session={Session} evidence={Evidence}",
                "local.context_compaction_required", turn.Request.SessionId,
                LlmFailureDiagnostics.TryGet(textBudgetError, out var cause) ? JsonSerializer.Serialize(cause.Evidence) : "{}");
        turn.LoopCtx.Audit?.Guard("text_budget", textBudgetError is not null, turn.TurnTimings.ModelCalls + 1);
        if (textBudgetError is null && services._compactionDiagnostics is { } journal)
            await journal.FirstInputAsync(turn.Request.WorkspaceId, turn.Request.SessionId, agentInvocationId,
                turn.EffectiveLlmConfig?.ModelId, injectedHistory, turn.LlmTools);
        turn.TurnTimings.EndPrepare(turn.LlmSw.ElapsedMilliseconds);
        turn.LoopCtx.Audit?.Request(turn.PrefixSnapshot, turn.FrozenTools.ExposurePlan.AvailableToolCount,
            turn.LlmTools.Count, turn.FrozenTools.ExposurePlan.EvictedToolCount);
        turn.TurnTimings.BeginModelCall();
        turn.ProviderStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        turn.LlmResult = textBudgetError is not null
            ? AgentExecutionLlmInvocationResult.CreateFatal(textBudgetError.Message)
            : await services.LlmInvoker.InvokeAsync(
            turn.Request,
            turn.Instance.AgentInstanceId,
            injectedHistory,
            turn.LlmTools,
            turn.EffectiveLlmConfig,
            turn.PrefixSnapshot,
            turn.ProviderInputRecoveryAttempted,
            turn.Round,
            turn.Ct,
            purpose: LlmCallPurposes.Agent,
            // R1：usage 按身份配对到上面的准备记录。
            invocationId: agentInvocationId,
            attemptId: agentAttemptId);

        turn.TurnTimings.EndModelCall();
        turn.LoopCtx.Audit?.Usage(turn.LlmResult.Usage);
        if (turn.LlmResult.ShouldRetryRound)
        {
            turn.ProviderInputRecoveryAttempted = true;
            turn.LoopCtx.Audit?.Retry();
            turn.Round--;
            return TurnRoundAction.Retry;
        }

        if (!turn.LlmResult.Success)
        {
            if (turn.LlmResult.IsVisionError && turn.VisionContinuation.TryActivate(injectedHistory))
            {
                services._logger.LogWarning("[VisionTextContinuation] Retrying text turn with historical image references session={Session}", turn.Request.SessionId);
                turn.LoopCtx.Audit?.Retry();
                turn.Round--;
                return TurnRoundAction.Retry;
            }
            turn.ExecutionError = turn.LlmResult.ExecutionError!;
            turn.FinalMessage = turn.LlmResult.FinalMessage!;
            turn.StopReason = AgentLoopStopReason.Failed;
            turn.ExecState = AgentExecutionState.Failed;
            services._journal.Record(turn.Request.SessionId, new TurnRecord
            {
                Round = turn.Round,
                StartedAt = turn.TurnStart,
                CompletedAt = DateTimeOffset.UtcNow,
                Status = "FAILED",
                MessageSummary = AgentTurnOrchestrator.Truncate(turn.ExecutionError, 512),
                ToolError = turn.ExecutionError,
            });
            await services.FireHooksAsync(h => h.OnFailedAsync(turn.LoopCtx, turn.ExecutionError, null, turn.Ct));
            await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.llm.failed", new
            {
                sub_agent_id = turn.Request.SessionId,
                round = turn.Round + 1,
                duration_ms = turn.LlmSw.ElapsedMilliseconds,
                error = AgentTurnOrchestrator.Truncate(turn.LlmResult.ExecutionError ?? "LLM invocation failed.", 500),
            });
            return TurnRoundAction.Stop;
        }

        return TurnRoundAction.Next;
    }
}
