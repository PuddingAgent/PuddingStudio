using PuddingCode.Core;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;
using Serilog.Context;
using System.Runtime.CompilerServices;

namespace PuddingRuntime.Services;

internal sealed class StreamingTurnRunner(AgentTurnOrchestrator services)
{
    /// <summary>
    /// 面向 Chat UI 的流式执行路径。
    /// 它沿用 Session/Memory/LLM 配置链路，但刻意使用直接 Markdown 回复提示，
    /// 避免把结构化 Agent Loop JSON（status/tool/meta）逐 token 暴露给用户界面。
    /// </summary>
    internal async IAsyncEnumerable<ServerSentEventFrame> ExecuteStreamAsync(
        RuntimeDispatchRequest request,
        [EnumeratorCancellation] CancellationToken external = default)
    {
        var turn = new StreamingTurnState { Request = services.BindWorkingDirectory(request) };
        // V5：把 Run 启动冻结的路由快照推入异步流，DirectLlmClient 据此单源判定视觉能力/策略。
        using var frozenVisionScope = services._frozenVisionContext?.Push(turn.Request.CallerLlmSnapshot);
        await using var executionLease = await services._sessionExecutionGate.EnterAsync(
            turn.Request.SessionId,
            executionSource: "agent_execute_stream",
            external);

        // Reject a paused session before opening a worker, marking it running or hydrating history.
        if (services._runtimeControl?.CanStartAgent(turn.Request.SessionId) is { Allowed: false } denied)
        {
            yield return ServerSentEventFrame.Json(SseEventTypes.Error,
                new { errorCode = TerminalErrorCodes.RuntimeStartRejected, message = denied.Message });
            yield break;
        }

        services._logger.LogInformation(
            "[AgentExec] STREAM session={Session} template={Template} msgLen={Len} hasLlmConfig={HasCfg}",
            turn.Request.SessionId, turn.Request.AgentTemplateId,
            turn.Request.MessageText.Length, turn.Request.LlmConfig is not null);
        services._idleDetector?.RecordUserMessage();
        services.Telemetry.ReportMeaningfulProgress(turn.Request, "run.started", turn.Request.MessageText);

        using var logScope = LogContext.PushProperty("SessionId", turn.Request.SessionId);

        const string globalPrefix = "global:";
        var canonicalTemplateId = turn.Request.AgentTemplateId.StartsWith(globalPrefix, StringComparison.OrdinalIgnoreCase)
            ? turn.Request.AgentTemplateId[globalPrefix.Length..]
            : turn.Request.AgentTemplateId;

        turn.Template = BuiltInAgentTemplates.FindById(canonicalTemplateId)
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
            yield return ServerSentEventFrame.Json(SseEventTypes.Error, new { message = admissionError });
            yield break;
        }

        services._contextManager.CleanupExpiredSessions(turn.Request.SessionId);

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

        // ── Streaming trace context ─────────────────────────────────
        turn.StreamTrace = TurnTelemetry.CreateExecutionTrace(turn.Request);

        // ── 子代理运行归档（ADR-021）───────────────────────────────
        turn.StreamSubAgentRunId = await services.SubAgentRuns.TryCreateSubAgentRunAndEmitStartedAsync(
            turn.Request, turn.Instance.AgentInstanceId, CancellationToken.None);

        var skillPackages = turn.Request.SkillPackages ?? [];
        services._skillPackageRegistry.Register(turn.Instance.AgentInstanceId, skillPackages);
        if (skillPackages.Count > 0)
            await services._skillPackageDownloader.EnsureDownloadedAsync(skillPackages);

        services._runtimeControl?.MarkSessionRunning(turn.Request.SessionId);
        var runtimeSessionToken = services._runtimeControl?.GetSessionCancellationToken(turn.Request.SessionId) ?? CancellationToken.None;
        using var runtimeLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(external, runtimeSessionToken);
        turn.Ct = services._controlRegistry.CreateLinkedToken(turn.Request.SessionId, runtimeLinkedCts.Token);

        // ── 全管道性能诊断 ──
        turn.PerfTotalSw = System.Diagnostics.Stopwatch.StartNew();
        // 精确计时：本 turn 的提交/上下文就绪/供应商 TTFT/模型/工具/首正文时点。
        // 与 perf* Stopwatch 并存：前者服务 UI 与会话统计，后者保持既有日志口径。
        using var turnTimings = turn.TurnTimings = new AgentTurnTimingCollector();
        turn.PerfHistorySw = System.Diagnostics.Stopwatch.StartNew();
        var perfHistoryStartedAt = DateTimeOffset.UtcNow;
        turn.History = services._contextManager.GetOrCreateHistory(turn.Request.SessionId);
        turn.RehydratedFromDbThisDispatch = false;

        // ── 入站消息去重：同一 message_id 因 Ack 丢失/重试被重复 dispatch 时，
        //     不再重复进入 LLM 历史、不再重复执行。
        if (!string.IsNullOrWhiteSpace(turn.Request.MessageId)
            && !services._contextManager.TryMarkMessageDispatched(turn.Request.SessionId, turn.Request.MessageId))
        {
            services._logger.LogInformation(
                "[AgentExec] STREAM duplicate message detected session={Session} messageId={MessageId} — skipping execution",
                turn.Request.SessionId, turn.Request.MessageId);
            services._contextManager.MarkSessionExecutionCompleted(turn.Request.SessionId);
            services._skillPackageRegistry.Remove(turn.Instance.AgentInstanceId);
            services._controlRegistry.Remove(turn.Request.SessionId);
            yield return ServerSentEventFrame.Json(SseEventTypes.Done, new
            {
                reply = (string?)null,
                sessionId = turn.Request.SessionId,
                messageId = turn.Request.MessageId,
                isError = false,
                duplicateMessage = true,
                stopReason = RuntimeDispatchMarkers.DuplicateMessageStopReason,
                toolFailureCount = 0,
                toolOutputTruncatedCount = 0,
                toolOutputChars = 0L,
            });
            yield break;
        }
        try
        {
            var hydration = await services._contextManager.TryHydrateStreamHistoryFromDbAsync(
                turn.Request.SessionId,
                turn.History,
                turn.Template.Runtime?.MaxContextTokens ?? 8000,
                turn.Ct,
                query: turn.Request.MessageText,
                currentMessageId: turn.Request.MessageId,
                currentTurnId: turn.Request.ExecutionIdentity?.TurnId);
            // 冷重水合（重启/内存会话过期后从 DB 回放）后的首轮请求显式归因，
            // 供缓存报表区分"重水合全量重传"与"前缀漂移"。
            turn.RehydratedFromDbThisDispatch = hydration.ReplacedHistory;
            turn.PerfHistorySw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.history.hydrate",
                status: hydration.Succeeded
                    ? RuntimeActivityStatuses.Succeeded
                    : RuntimeActivityStatuses.Failed,
                perfHistoryStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: turn.PerfHistorySw.ElapsedMilliseconds,
                summary: hydration.Succeeded
                    ? "Stream history evaluated before LLM preparation."
                    : "Canonical history hydration failed closed; retained in-memory history.",
                metadata: new Dictionary<string, string>
                {
                    ["history_count"] = turn.History.Count.ToString(),
                    ["max_context_tokens"] = (turn.Template.Runtime?.MaxContextTokens ?? 8000).ToString(),
                    ["hydration_source"] = hydration.Source,
                    ["history_replaced"] = hydration.ReplacedHistory.ToString(),
                },
                error: hydration.Error,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            turn.PerfHistorySw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.history.hydrate",
                status: RuntimeActivityStatuses.Failed,
                perfHistoryStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: turn.PerfHistorySw.ElapsedMilliseconds,
                summary: "Stream history hydration failed.",
                metadata: new Dictionary<string, string>
                {
                    ["max_context_tokens"] = (turn.Template.Runtime?.MaxContextTokens ?? 8000).ToString(),
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }
        services._logger.LogInformation(
            "[AgentExec:Perf] History loaded session={Session} elapsed={Ms}ms count={Count}",
            turn.Request.SessionId, turn.PerfHistorySw.ElapsedMilliseconds, turn.History.Count);
        turn.TurnTimings.HistoryLoadMs = turn.PerfHistorySw.ElapsedMilliseconds;

        // 构建工具定义：优先用上游下发的 ToolDefinitions，否则从 SkillRuntime 构建。
        // P0-6：在 dispatch 边界一次性冻结 catalog/capability/schema 与**有界可见集**（工具曝光预算）；
        // 同一 dispatch 内后续 round 只允许 append-only 追加（见 PromoteLoadedToolsForNextRound），
        // 不在轮内做预算收缩——预算只在 turn 边界重算，避免前缀每轮抖动。
        turn.ToolBuildStartedAt = DateTimeOffset.UtcNow;
        turn.ToolBuildSw = System.Diagnostics.Stopwatch.StartNew();
        turn.LoadedToolIds = services.ToolCatalog.LoadTurnToolIds(turn.Request, turn.Ptc);
        turn.ToolCatalogRevision = services._toolSchemaService?.CatalogRevision ?? 0;
        turn.CatalogRequest = turn.Request with { AgentInstanceId = turn.Instance.AgentInstanceId };
        await StreamingHistory.RunAsync(services, turn);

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
            MaxRounds = turn.Request.MaxRounds > 0 ? turn.Request.MaxRounds : 5,
            EffectiveInputLimit = LlmRequestBudgetGuard.ResolveEffectiveInputLimit(turn.EffectiveLlmConfig,
                workUnitInputCapacity: turn.Request.UsageBudget?.MaxInputTokens),
        };

        turn.StreamCompletedSuccessfully = false;
        var pipelineDiagnostics = new StreamPipelineDiagnosticsAccumulator();
        turn.TurnTimings.ToolBuildMs = turn.ToolBuildSw.ElapsedMilliseconds;

        try
        {
            services._contextManager.MarkSessionExecuting(turn.Request.SessionId);
            var hookStartedAt = DateTimeOffset.UtcNow;
            var hookSw = System.Diagnostics.Stopwatch.StartNew();
            await services.FireHooksAsync(h => h.OnLoopStartAsync(turn.LoopCtx, turn.Ct));
            hookSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.hooks.loop_start",
                status: RuntimeActivityStatuses.Succeeded,
                hookStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: hookSw.ElapsedMilliseconds,
                summary: "Executed stream loop start hooks.",
                metadata: new Dictionary<string, string>
                {
                    ["hook_count"] = services._hooks.Count.ToString(),
                },
                error: null,
                ct: CancellationToken.None);

            turn.StreamOutput = new AgentStreamOutput(
                turn.Request, pipelineDiagnostics, services._eventWriter, services._sessionOutputWriter,
                services._ssm, services._toolPresentationProjector, services._logger);

            // ── 流式 Agent Loop（与同步路径共享护栏参数）──────
            // N00：显式请求轮次忠实生效（超限拒绝归上游 SubAgentManager.NormalizeExecutionBudget），
            // 未显式请求时回退系统 profile 默认；不做隐式钳制（与 Buffered 路径一致）。
            turn.MaxRounds = AgentTurnOrchestrator.ResolveMaxRounds(turn.Request.MaxRounds, services._guardrails);
            turn.Reply = "(no response)";
            turn.Usage = null;
            using var usageBudgetTracker = turn.UsageBudgetTracker = new ExecutionUsageBudgetTracker(turn.Request.UsageBudget,
                new(turn.Request.WorkspaceId!, turn.Instance.AgentInstanceId, turn.Request.SessionId, turn.Request.ExecutionIdentity?.RunId ?? Guid.NewGuid().ToString("N")),
                turn.Request.ExecutionDeadlineUtc, turn.Ct);
            turn.LoopCtx.UsageBudget = turn.UsageBudgetTracker;
            turn.LastPrefixSnapshot = null;
            turn.HasExecutedAnyTool = false;
            turn.LastToolResult = "(未执行任何工具)";
            turn.ConsecutiveShortReplies = 0;
            turn.TotalToolCalls = 0;
            turn.FailedToolCallTracker = new FailedToolCallTracker();
            turn.PtcRepeats = turn.Ptc is null ? null : new Dictionary<string, int>(StringComparer.Ordinal);
            turn.ToolDiscoveryLoopTracker = new ToolDiscoveryLoopTracker(
                services._guardrails.MaxConsecutiveToolDiscoveryCalls);
            turn.FaultedByFuse = false;
            turn.FaultSummary = null;
            turn.ToolFacts = new TurnToolFailures.ToolExecutionFacts();
            // 连续 LLM 失败计数：外部 API 瞬时故障时，同一故障导致的多次重试只计 1 次 fuse 错误
            turn.ConsecutiveLlmFailures = 0;
            turn.TerminalStreamError = null;
            turn.TerminalStreamStatus = null;
            turn.StreamRoundsStarted = 0;
            turn.EndedWithTools = false;
            turn.HitToolLimit = false;
            turn.ProviderInputRecoveryAttempted = false;
            turn.Recovery = turn.Request.ExecutionIdentity is { Recovery: not null } identity
                ? new UpstreamRecovery(identity) : null;
            turn.PendingRecovery = null;
            turn.VisionContinuation = new VisionTextContinuation(
                TurnInput.BuildCurrentUserChatMessage(turn.Request, null).SourceContentHash,
                turn.Request.CallerLlmSnapshot?.VisionPolicy?.MaxImagesPerRequest ?? VisionRequestPolicy.Default.MaxImagesPerRequest);
            await using var warmPrefixMaintenance = turn.WarmPrefixMaintenance = new TurnCompactionCoordinator.WarmPrefixMaintenance(turn.Request.SessionId, services.CompactionCoordinator._warmPrefixCandidates, turn.Ct);
            turn.RequestBudget = new TurnRequestBudget(
                turn.Request, turn.LlmTools, turn.EffectiveLlmConfig, turn.TurnTimings, services._contextManager, services._logger);
            turn.ToolSpecChangedForNextRound = false;
            turn.OutputTruncationRecoveryAttempts = 0;

            for (turn.Round = 0; turn.Round < turn.MaxRounds; turn.Round++)
            {
                turn.Action = TurnRoundAction.Next;
                await foreach (var frame in StreamingRequest.RunAsync(services, turn))
                    yield return frame;
                if (turn.Action == TurnRoundAction.Stop) break;

                await foreach (var frame in StreamingResponse.RunAsync(services, turn))
                    yield return frame;

                await foreach (var frame in StreamingRecovery.RunAsync(services, turn))
                    yield return frame;
                if (turn.Action == TurnRoundAction.Stop) break;
                if (turn.Action == TurnRoundAction.Retry) continue;

                await foreach (var frame in StreamingToolDispatch.RunAsync(services, turn))
                    yield return frame;
                if (turn.Action == TurnRoundAction.Abort) yield break;
                if (turn.Action == TurnRoundAction.Stop) break;
            }

            await foreach (var frame in StreamingSettlement.RunAsync(services, turn))
                yield return frame;
        }
        finally
        {
            if (turn.Ct.IsCancellationRequested)
            {
                services._logger.LogInformation("[AgentExec] STREAM cancelled session={Session}", turn.Request.SessionId);
                await services.FireHooksAsync(h => h.OnCancelledAsync(turn.LoopCtx, CancellationToken.None));
            }

            services._controlRegistry.Remove(turn.Request.SessionId);
            services._skillPackageRegistry.Remove(turn.Instance.AgentInstanceId);
            services._contextManager.MarkSessionExecutionCompleted(turn.Request.SessionId);
            // 落库成本按轮观测：Append 在每个 yield 之前 await，若这里显著增长，才值得做有界批量写入。
            services._logger.LogInformation(
                "[AgentExec:Perf] STREAM_PERSIST session={Session} appendCount={Count} appendTotalMs={Total}ms totalElapsed={Elapsed}ms",
                turn.Request.SessionId, pipelineDiagnostics.AppendCount, pipelineDiagnostics.AppendTotalMs,
                turn.PerfTotalSw.ElapsedMilliseconds);
            await services.Telemetry.RecordStreamPipelineDiagnosticsAsync(
                turn.StreamTrace,
                pipelineDiagnostics,
                turn.StreamCompletedSuccessfully
                    ? TelemetryMetricStatuses.Succeeded
                    : turn.Ct.IsCancellationRequested
                        ? TelemetryMetricStatuses.Cancelled
                        : TelemetryMetricStatuses.Recorded,
                CancellationToken.None);
        }
    }
}
