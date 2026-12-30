using PuddingCode.Abstractions;
using PuddingCode.Core;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.SubAgents;
using PuddingRuntime.Services.AgentLoop;
using Serilog.Context;

namespace PuddingRuntime.Services;

internal sealed class BufferedTurnRunner(AgentTurnOrchestrator services)
{
    /// <summary>
    /// 执行 Agent Loop：
    ///   User Message → LLM → [CompletionPolicy → 工具调用 → LLM] × N → 终止
    /// </summary>
    internal async Task<RuntimeDispatchResult> ExecuteAsync(
        RuntimeDispatchRequest request,
        CancellationToken external = default)
    {
        var turn = new BufferedTurnState { Request = services.BindWorkingDirectory(request) };
        // V5：把 Run 启动冻结的路由快照推入异步流，DirectLlmClient 据此单源判定视觉能力/策略。
        using var frozenVisionScope = services._frozenVisionContext?.Push(turn.Request.CallerLlmSnapshot);
        await using var executionLease = await services._sessionExecutionGate.EnterAsync(
            turn.Request.SessionId,
            executionSource: "agent_execute",
            external);

        if (services._runtimeControl?.CanStartAgent(turn.Request.SessionId) is { Allowed: false } denied)
        {
            return new RuntimeDispatchResult
            {
                SessionId = turn.Request.SessionId, AgentInstanceId = turn.Request.AgentInstanceId ?? "",
                ErrorMessage = denied.Message, ExecutionState = AgentExecutionState.Failed,
                StopReason = AgentLoopStopReason.Failed.ToString(), IsSuccess = false
            };
        }

        services._logger.LogInformation(
            "[AgentExec] session={Session} template={Template} msgLen={Len} hasLlmConfig={HasCfg}",
            turn.Request.SessionId, turn.Request.AgentTemplateId,
            turn.Request.MessageText.Length, turn.Request.LlmConfig is not null);
        services._idleDetector?.RecordUserMessage();
        services.Telemetry.ReportMeaningfulProgress(turn.Request, "run.started", turn.Request.MessageText);

        using var logScope = LogContext.PushProperty("SessionId", turn.Request.SessionId);

        // 前端给全局模板附加了 "global:" 前缀（用于在 UI 中区分工作区模板），
        // Runtime 侧通过 ResolveBest 统一处理各种模板 ID 格式。
        turn.Template = BuiltInAgentTemplates.ResolveBest(turn.Request.AgentTemplateId)
                       ?? BuiltInAgentTemplates.WorkspaceServiceAgent;
        turn.EffectiveCapability = turn.Request.CapabilityPolicy ?? turn.Template.Capability ?? new CapabilityPolicy();
        turn.SessionTimeout = AgentTurnOrchestrator.ResolveSessionTimeout(turn.Template);
        turn.MaxElapsed = services.ResolveMaxElapsed(turn.Request);
        turn.MaxToolCallsTotal = AgentTurnOrchestrator.ResolveMaxToolCallsTotal(turn.Request.MaxToolCallsTotal, services._guardrails);
        var admission = await PtcTurn.OpenAsync(services._ptcBridge, services._toolInvocationService, services._runtimeExecutionConfig,
            services._keyVaultService, services._sessionManager, turn.Request, turn.MaxToolCallsTotal, external);
        using var ptc = turn.Ptc = admission.Turn;
        if (admission.Error is { } admissionError)
        {
            return new RuntimeDispatchResult
            {
                SessionId = turn.Request.SessionId, AgentInstanceId = turn.Request.AgentInstanceId ?? "",
                ErrorMessage = admissionError, ExecutionState = AgentExecutionState.Failed,
                StopReason = AgentLoopStopReason.Failed.ToString(), IsSuccess = false
            };
        }

        turn.ExecTrace = TurnTelemetry.CreateExecutionTrace(turn.Request);
        turn.ExecStartedAt = DateTimeOffset.UtcNow;
                var maxRoundsForActivity = AgentTurnOrchestrator.ResolveMaxRounds(turn.Request.MaxRounds, services._guardrails);
        await services.Telemetry.RecordActivityAsync(
            turn.ExecTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "execute",
            status: RuntimeActivityStatuses.Started,
            turn.ExecStartedAt,
            endedAt: null,
            durationMs: null,
            summary: "Agent execution started.",
            metadata: new Dictionary<string, string>
            {
                ["agent_template_id"] = turn.Request.AgentTemplateId,
                ["session_id"] = turn.Request.SessionId,
                ["max_rounds"] = maxRoundsForActivity.ToString(),
            },
            error: null,
            ct: CancellationToken.None);

        services._contextManager.CleanupExpiredSessions(turn.Request.SessionId);

        // ── 获取/创建 Agent 实例 ──────────────────────────────────────
        turn.Instance = services._sessionManager.GetOrCreate(
            turn.Request.SessionId,
            turn.Request.AgentTemplateId,
            turn.SessionTimeout,
            turn.Request.AgentInstanceId);
        services._sessionManager.MarkRunning(turn.Request.SessionId);
        services._contextManager.TouchHistoryAccess(turn.Request.SessionId, turn.SessionTimeout);

        // P0-5 步骤 5 / C01-A：跨 1h 超时 / Core 重启后从持久化 Composition 水合工具集合（append-only）。
        // 恢复为 per-session single-flight，且取消随调用方传播（不再用 CancellationToken.None）；
        // 失败以显式状态返回，不阻断执行。
        if (services._compositionRecovery is not null)
            await services._compositionRecovery.RecoverAsync(turn.Request.SessionId, external);

        services._runtimeSessionStore.GetOrCreate(
            turn.Request.SessionId, turn.Instance.AgentInstanceId,
            turn.Request.WorkspaceId, turn.Request.AgentTemplateId);

        // ── 子代理运行归档（ADR-021）───────────────────────────────
        turn.SubAgentRunId = await services.SubAgentRuns.TryCreateSubAgentRunAndEmitStartedAsync(
            turn.Request, turn.Instance.AgentInstanceId, CancellationToken.None);

        // ── 注册并预下载 Skill 包────────────────────────────────────
        var skillPackages = turn.Request.SkillPackages ?? [];
        services._skillPackageRegistry.Register(turn.Instance.AgentInstanceId, skillPackages);
        if (skillPackages.Count > 0)
            await services._skillPackageDownloader.EnsureDownloadedAsync(skillPackages);

        // ── 创建与外部令牌联结的执行控制令牌 ─────────────────────────
        turn.Ct = services._controlRegistry.CreateLinkedToken(turn.Request.SessionId, external);

        // ── 构建对话历史 ─────────────────────────────────────────────
        using var turnTimings = turn.TurnTimings = new AgentTurnTimingCollector();
        turn.History = services._contextManager.GetOrCreateHistory(turn.Request.SessionId);
        turn.RehydratedFromDbThisDispatch = false;
        turn.SystemPromptEpochChanged = false;
        turn.UserContextPrefix = null;

        // ── 入站消息去重：同一 message_id 因 Ack 丢失/重试被重复 dispatch 时，
        //     不再重复进入 LLM 历史、不再重复执行。
        if (!string.IsNullOrWhiteSpace(turn.Request.MessageId)
            && !services._contextManager.TryMarkMessageDispatched(turn.Request.SessionId, turn.Request.MessageId))
        {
            services._logger.LogInformation(
                "[AgentExec] Duplicate message detected session={Session} messageId={MessageId} — skipping execution",
                turn.Request.SessionId, turn.Request.MessageId);
            return new RuntimeDispatchResult
            {
                SessionId = turn.Request.SessionId,
                AgentInstanceId = turn.Instance.AgentInstanceId,
                ReplyText = null,
                IsSuccess = true,
                ExecutionState = AgentExecutionState.Completed,
                StopReason = RuntimeDispatchMarkers.DuplicateMessageStopReason,
            };
        }

        // ── 工具清单与有界可见集：在 dispatch 边界冻结，供上下文装配与整个 loop 复用 ──
        // 预算只在 turn 边界重算；同一 dispatch 内的 round 边界仍保持 append-only（见 PromoteLoadedToolsForNextRound）。
        turn.TurnTimings.HistoryLoadMs = turn.TurnTimings.ElapsedMs;
        turn.LoadedToolIds = services.ToolCatalog.LoadTurnToolIds(turn.Request, turn.Ptc);

        turn.ToolCatalogRevision = services._toolSchemaService?.CatalogRevision ?? 0;
        turn.CatalogRequest = turn.Request with { AgentInstanceId = turn.Instance.AgentInstanceId };
        turn.FrozenTools = services.ToolCatalog.BuildFrozenToolManifest(turn.EffectiveCapability, turn.Template, turn.CatalogRequest, turn.LoadedToolIds, turn.Ptc);
        turn.AllLlmTools = turn.FrozenTools.AllLlmTools;
        turn.LlmTools = PuddingCode.Platform.ContextUsageSnapshotStore.CreateTurnToolList(turn.FrozenTools.VisibleTools);
        turn.ExposedToolIds = turn.LlmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        services._logger.LogDebug(
            "[AgentExec:Tools] Prepared LLM tools (frozen at dispatch) session={Session} agent={Agent} template={Template} requestToolCount={RequestToolCount} runtimeToolCount={RuntimeToolCount} filteredRequestToolCount={FilteredRequestToolCount} runtimeMergedToolCount={RuntimeMergedToolCount} availableToolCount={AvailableToolCount} finalToolCount={FinalToolCount} visibleSchemaBytes={VisibleSchemaBytes} evictedToolCount={EvictedToolCount} deferredLoading={DeferredLoading} deferredToolCount={DeferredToolCount} requestTools={RequestTools} runtimeTools={RuntimeTools} mergedTools={MergedTools} finalTools={FinalTools}",
            turn.Request.SessionId,
            turn.Instance.AgentInstanceId,
            turn.Request.AgentTemplateId,
            turn.Request.ToolDefinitions?.Count ?? 0,
            turn.FrozenTools.RuntimeTools.Count,
            turn.Request.ToolDefinitions is { Count: > 0 } ? turn.FrozenTools.AllLlmTools.Count - turn.FrozenTools.RuntimeMergedToolNames.Count : 0,
            turn.FrozenTools.RuntimeMergedToolNames.Count,
            turn.FrozenTools.ExposurePlan.AvailableToolCount,
            turn.LlmTools.Count,
            turn.FrozenTools.ExposurePlan.VisibleToolBytes,
            turn.FrozenTools.ExposurePlan.EvictedToolCount,
            turn.FrozenTools.ExposurePlan.DeferredLoadingEnabled,
            turn.FrozenTools.ExposurePlan.DeferredToolCount,
            TurnToolCatalog.SummarizeToolDefinitions(turn.Request.ToolDefinitions),
            TurnToolCatalog.SummarizeToolDefinitions(turn.FrozenTools.RuntimeTools),
            TurnToolCatalog.SummarizeToolNames(turn.FrozenTools.RuntimeMergedToolNames),
            TurnToolCatalog.SummarizeToolDefinitions(turn.LlmTools));

        await BufferedHistory.RunAsync(services, turn);
        turn.CurrentUserIndex = turn.History.Count;
        turn.History.Add(TurnInput.BuildCurrentUserChatMessage(turn.Request, turn.UserContextPrefix));

        // ── 初始化 Loop 上下文 ────────────────────────────────────────
        // N00：显式请求轮次已在上游按系统护栏校验（超限显式拒绝），此处忠实采纳；
        // 未显式请求时回退系统 profile 默认。不做隐式钳制。
        turn.MaxRounds = AgentTurnOrchestrator.ResolveMaxRounds(turn.Request.MaxRounds, services._guardrails);
        var isSubAgentExecution = turn.Request.ExecutionIdentity?.Kind == RuntimeExecutionKind.SubAgent;
        turn.SubAgentBudget = isSubAgentExecution
            ? new SubAgentBudgetLifecycle(
                turn.MaxRounds,
                turn.Request.BudgetGraceRounds > 0
                    ? turn.Request.BudgetGraceRounds
                    : SubAgentExecutionOptions.DefaultBudgetGraceRounds,
                turn.MaxElapsed,
                turn.Request.BudgetGraceTimeoutSeconds > 0
                    ? turn.Request.BudgetGraceTimeoutSeconds
                    : SubAgentExecutionOptions.DefaultBudgetGraceTimeoutSeconds,
                turn.MaxToolCallsTotal,
                turn.Request.IsResumedSubAgentRun)
            : null;
        var hardLoopRounds = turn.SubAgentBudget is null
            ? turn.MaxRounds
            // The final iteration performs only the grace-exhaustion check. It does not
            // start another LLM round, so the child still receives exactly GraceRounds
            // cleanup rounds and reaches BudgetExhausted before terminal post-processing.
            : checked(turn.MaxRounds + turn.SubAgentBudget.GraceRounds + 1);

        turn.EffectiveLlmConfig = await services.ModelSettings.ResolveLlmConfigAsync(turn.Request.LlmConfig, turn.Ct);
        turn.EffectiveLlmConfig = TurnModelSettings.ApplyTurnModelSettings(turn.Request, turn.Template, turn.EffectiveLlmConfig);

        turn.LoopCtx = new AgentLoopContext
        {
            Timings = turn.TurnTimings,
            ProviderId = turn.Request.CallerLlmSnapshot?.ProviderId ?? turn.Request.LlmProfile?.ProviderId,
            ModelId = turn.EffectiveLlmConfig?.ModelId ?? turn.Request.CallerLlmSnapshot?.ModelId ?? turn.Request.LlmProfile?.ModelId,
            HistoryRestored = turn.RehydratedFromDbThisDispatch,
            IsUnboundChannelSender = turn.Request.Origin?.IsUnboundChannelSender == true,
            SessionId = turn.Request.SessionId,
            AgentInstanceId = turn.Instance.AgentInstanceId,
            WorkspaceId = turn.Request.WorkspaceId,
            AgentTemplateId = turn.Request.AgentTemplateId,
            UserMessage = turn.Request.MessageText,
            MaxRounds = turn.MaxRounds,
            EffectiveInputLimit = LlmRequestBudgetGuard.ResolveEffectiveInputLimit(turn.EffectiveLlmConfig,
                workUnitInputCapacity: turn.Request.UsageBudget?.MaxInputTokens),
        };

        turn.FinalMessage   = "(no response)";
        turn.StopReason     = AgentLoopStopReason.MaxRoundsReached;
        turn.ExecState      = AgentExecutionState.Running;
        turn.ExecutionError = null;
        turn.SubAgentTerminalStatus = null;
        turn.ResumeAnchorId = null;
        var                runtimeFuseFaulted = false;
        turn.Usage          = null;
        turn.LastPrefixSnapshot = null;
        turn.ExpectedOutputTracker =
            new ExpectedOutputCandidateTracker(turn.Request.ExpectedOutputContract);
        using var usageBudgetTracker = turn.UsageBudgetTracker = new ExecutionUsageBudgetTracker(turn.Request.UsageBudget,
            new(turn.Request.WorkspaceId!, turn.Instance.AgentInstanceId, turn.Request.SessionId, turn.Request.ExecutionIdentity?.RunId ?? Guid.NewGuid().ToString("N")),
            turn.Request.ExecutionDeadlineUtc, turn.Ct);
        turn.LoopCtx.UsageBudget = turn.UsageBudgetTracker;

        // 记录本次 dispatch 前已有的 journal 条数，用于在结束时截取本次新增的 turns
        turn.JournalStartCount = services._journal.GetTurns(turn.Request.SessionId).Count;

        // 护栏状态
        turn.TotalSw          = System.Diagnostics.Stopwatch.StartNew();
        turn.TotalToolCalls   = 0;
        turn.RoundsStarted    = 0;
        // 子→主汇报的判定游标（本 run 内有效）。判定规则是纯函数 SubAgentProgressReportPolicy，
        // 这里只保存「已判定应投递到哪一步」；投递通道属宿主消息系统，尚未接入。
        turn.ProgressReportState = SubAgentProgressReportState.Empty;
        turn.NoProgressCount  = 0;   // 连续无工具调用进展的轮次计数
        turn.ToolRepeatMap    = new Dictionary<string, int>(StringComparer.Ordinal);
        turn.FailedToolCallTracker = new FailedToolCallTracker();
        turn.ToolDiscoveryLoopTracker = new ToolDiscoveryLoopTracker(
            services._guardrails.MaxConsecutiveToolDiscoveryCalls);
        turn.ToolFacts = new TurnToolFailures.ToolExecutionFacts();
        turn.ProviderInputRecoveryAttempted = false;
        turn.VisionContinuation = new VisionTextContinuation(
            TurnInput.BuildCurrentUserChatMessage(turn.Request, null).SourceContentHash,
            turn.Request.CallerLlmSnapshot?.VisionPolicy?.MaxImagesPerRequest ?? VisionRequestPolicy.Default.MaxImagesPerRequest);
        await using var warmPrefixMaintenance = turn.WarmPrefixMaintenance = new TurnCompactionCoordinator.WarmPrefixMaintenance(turn.Request.SessionId, services.CompactionCoordinator._warmPrefixCandidates, turn.Ct);
        turn.RequestBudget = new TurnRequestBudget(
            turn.Request, turn.LlmTools, turn.EffectiveLlmConfig, turn.TurnTimings, services._contextManager, services._logger);
        turn.ToolSpecChangedForNextRound = false;
        turn.TurnSkills = null;

        try
        {
            services._contextManager.MarkSessionExecuting(turn.Request.SessionId);
            await services.FireHooksAsync(h => h.OnLoopStartAsync(turn.LoopCtx, turn.Ct));

            for (turn.Round = 0; turn.Round < hardLoopRounds; turn.Round++)
            {
                if (await RunRoundAsync(services, turn) == TurnRoundAction.Stop)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            var runtimeControlState = services._runtimeControl?.GetStatus(turn.Request.SessionId).Session;
            if (runtimeControlState?.State == SessionState.Faulted)
            {
                runtimeFuseFaulted = true;
                turn.StopReason = AgentLoopStopReason.Failed;
                turn.ExecState = AgentExecutionState.Failed;
                turn.SubAgentTerminalStatus = "failed";
                turn.ExecutionError = runtimeControlState.FaultSummary ?? "Session fuse triggered.";
                turn.FinalMessage = turn.ExecutionError;
                services._logger.LogWarning(
                    "[AgentExec] Runtime fuse stopped buffered execution session={Session}",
                    turn.Request.SessionId);
                await services.FireHooksAsync(h => h.OnFailedAsync(turn.LoopCtx, turn.ExecutionError, null, default));
            }
            else
            {
                var deadlineReached =
                    turn.Request.ExecutionDeadlineUtc is { } deadline &&
                    DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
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
                    : deadlineReached ? "timed_out" : "cancelled";
                turn.ExecutionError = subAgentDeadlineReached
                    ? "Sub-agent cleanup grace reached the hard execution deadline; the preserved session can be resumed with a fresh system budget."
                    : deadlineReached
                        ? $"Execution timed out at {turn.Request.ExecutionDeadlineUtc:O}."
                        : "Cancelled";
                services._logger.LogInformation(
                    "[AgentExec] {Termination} session={Session}",
                    deadlineReached ? "Timed out" : "Cancelled",
                    turn.Request.SessionId);
                await services.FireHooksAsync(h => h.OnCancelledAsync(turn.LoopCtx, default));
                // Do not write a terminal run here. The common terminal path below computes the
                // real round/tool totals and performs the single first-writer-wins commit.
            }
        }
        catch (Exception ex)
        {
            turn.StopReason = AgentLoopStopReason.Failed;
            turn.ExecState  = AgentExecutionState.Failed;
            services._logger.LogError(ex, "[AgentExec] Error session={Session}", turn.Request.SessionId);
            await services.FireHooksAsync(h => h.OnLoopErrorAsync(turn.LoopCtx, ex, default));
            await services.FireHooksAsync(h => h.OnFailedAsync(turn.LoopCtx, ex.Message, ex, default));

            // 完成子代理运行归档（ADR-021）
            await services.SubAgentRuns.TryCompleteSubAgentRunAsync(
                turn.SubAgentRunId, turn.Request.SessionId, false,
                turn.FinalMessage, ex.Message, turn.RoundsStarted, turn.TotalToolCalls, turn.TotalSw.ElapsedMilliseconds,
                turn.ToolFacts.FailureCount, turn.ToolFacts.OutputTruncatedCount, turn.ToolFacts.OutputChars, turn.ToolFacts.FirstFailureSummary,
                "failed",
                turn.Request.ExecutionIdentity,
                CancellationToken.None);

                        return new RuntimeDispatchResult
            {
                SessionId       = turn.Request.SessionId,
                AgentInstanceId = turn.Instance.AgentInstanceId,
                ReplyText       = turn.FinalMessage,
                IsSuccess       = false,
                ExecutionState  = AgentExecutionState.Failed,
                StopReason      = AgentLoopStopReason.Failed.ToString(),
                ErrorMessage    = "Agent 执行失败，请稍后重试。",
                Usage           = turn.Usage,
                PrefixSnapshot  = turn.LastPrefixSnapshot,
                TurnSteps       = services.Journal.CollectNewTurnSteps(turn.Request.SessionId, turn.JournalStartCount),
                ToolFailureCount = turn.ToolFacts.FailureCount,
                ToolOutputTruncatedCount = turn.ToolFacts.OutputTruncatedCount,
                ToolOutputChars = turn.ToolFacts.OutputChars,
                ToolFailureSummary = turn.ToolFacts.FirstFailureSummary,
            };
        }
        finally
        {
            // Compaction can move the prefix. Remove only this dispatch's system messages,
            // keeping all user inputs and completed tool batches for the next dispatch.
            if (turn.TurnSkills is { Length: > 0 })
            {
                var injected = new HashSet<ChatMessage>(turn.TurnSkills, ReferenceEqualityComparer.Instance);
                turn.History.RemoveAll(injected.Contains);
            }
            // WAIT 态：保留控制注册条目，等待唤醒后 CreateLinkedToken 时再清理
            if (turn.ExecState != AgentExecutionState.WaitingEvent)
                services._controlRegistry.Remove(turn.Request.SessionId);
            if (turn.ExecState != AgentExecutionState.WaitingEvent)
                services._skillPackageRegistry.Remove(turn.Instance.AgentInstanceId);
            services._contextManager.MarkSessionExecutionCompleted(turn.Request.SessionId);
        }

        turn.TerminatedByCancellationOrTimeout =
            runtimeFuseFaulted
            || turn.SubAgentTerminalStatus is "cancelled" or "timed_out" or "budget_exhausted";

        // ── 记忆写回 ──────────────────────────────────────────────────
        // A cancelled/timed-out run must not start new post-loop work with an already cancelled token.
        return await BufferedSettlement.RunAsync(services, turn);
    }

    private static async Task<TurnRoundAction> RunRoundAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        var action = await BufferedModelRound.RunAsync(services, turn);
        if (action != TurnRoundAction.Next) return action;

        action = await BufferedUsage.RunAsync(services, turn);
        if (action != TurnRoundAction.Next) return action;

        action = await TurnToolDispatchBridge.RunAsync(services, turn);
        if (action != TurnRoundAction.Next) return action;

        action = await BufferedCompletion.RunAsync(services, turn);
        if (action != TurnRoundAction.Next) return action;

        return await BufferedAction.RunAsync(services, turn);
    }
}
