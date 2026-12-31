using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingContextPolicy;
using System.Text.Json;

namespace PuddingRuntime.Services;

internal sealed class TurnCompactionCoordinator(AgentTurnOrchestrator services)
{
    // The singleton retains accepted segments across turns, partitioned by session and route.
    internal readonly CompactionSummaryCheckpointStore _compactionCheckpoints = new();
    // Preserves in-flight or prepared background candidates across normal turn completion so
    // short multi-turn sessions do not repeatedly cancel and restart compaction preparation.
    internal readonly WarmPrefixCandidateRegistry<WarmPrefixCommitBoundary, WarmPrefixCompactionOutcome> _warmPrefixCandidates = services._contextManager.Candidates;
    internal sealed record WarmPrefixCommitBoundary(
        RuntimeDispatchRequest Request, int Round,
        List<ChatMessage> History, IReadOnlyList<ChatMessage> Outbound,
        IReadOnlyList<LlmToolDefinition> Tools, LlmConfig? Config,
        CancellationToken CommitCancellationToken);

    internal sealed class WarmPrefixMaintenance(
        string sessionId,
        WarmPrefixCandidateRegistry<WarmPrefixCommitBoundary, WarmPrefixCompactionOutcome> registry,
        CancellationToken turnCt) : IAsyncDisposable
    {
        internal BackgroundCompactionCandidate<WarmPrefixCommitBoundary, WarmPrefixCompactionOutcome>? Candidate;
        internal string? CompactionId;
        internal int LastAttemptRound = -100;
        internal int LastBoundaryRound = -1;
        internal long PreviousTokens, PreviousBytes;
        internal bool ProtectionRequired;
        internal bool CheckedOutParked;
        internal WarmPrefixCompactionOutcome LastResult = WarmPrefixCompactionOutcome.NotNeeded;
        public async ValueTask DisposeAsync()
        {
            if (Candidate is null) return;
            if (!turnCt.IsCancellationRequested && !Candidate.Completion.IsCompleted && CompactionId is not null)
                await registry.ParkAsync(sessionId, CompactionId, Candidate);
            else
                await Candidate.DisposeAsync();
            Candidate = null;
        }
    }

    internal async Task<WarmPrefixCompactionOutcome> TryWarmPrefixCompactionAsync(
        RuntimeDispatchRequest request, string agentInstanceId, List<ChatMessage> durableHistory,
        IReadOnlyList<ChatMessage> exactOutboundHistory, IReadOnlyList<LlmToolDefinition> llmTools,
        LlmConfig? effectiveLlmConfig, int round, CancellationToken ct, WarmPrefixMaintenance maintenance)
    {
        if (services._contextUsageSnapshotStore is null) return WarmPrefixCompactionOutcome.NotNeeded;
        if (maintenance.LastBoundaryRound == round) return maintenance.LastResult;
        maintenance.LastBoundaryRound = round;
        var measured = services._contextUsageSnapshotStore.MeasureLlmRequest(request.SessionId, exactOutboundHistory, llmTools, effectiveLlmConfig?.ModelId, effectiveLlmConfig?.Protocol);
        var toolBytes = LlmRequestTextBudget.MeasureTools(llmTools);
        var bytes = LlmRequestTextBudget.MeasureWithToolBytes(exactOutboundHistory, toolBytes);
        var durableBytesBefore = ReferenceEquals(durableHistory, exactOutboundHistory)
            ? bytes : LlmRequestTextBudget.MeasureWithToolBytes(durableHistory, toolBytes);
        var options = services._runtimeExecutionConfig?.GetOptions().ContextCompaction ?? new ContextMaintenanceOptions();
        var thresholds = new PrefixCompactionThresholds(options.PrepareRatio, options.CommitRatio,
            options.BlockingRatio, options.TargetRatio, options.MinimumEpochRounds, options.UploadBlockingRatio);
        var gc = GC.GetGCMemoryInfo();
        thresholds = PrefixCompactionPolicy.ForMemoryPressure(thresholds,
            durableBytesBefore - toolBytes - LlmRequestTextBudget.EnvelopeReserve,
            gc.MemoryLoadBytes, gc.HighMemoryLoadThresholdBytes);
        var inputLimit = LlmRequestBudgetGuard.ResolveEffectiveInputLimit(effectiveLlmConfig, workUnitInputCapacity: request.UsageBudget?.MaxInputTokens);
        var registeredWindow = effectiveLlmConfig?.MaxContextTokens ?? inputLimit;
        var growthTokens = maintenance.PreviousTokens > 0 ? measured.UsedTokens - maintenance.PreviousTokens : 0;
        var growthBytes = maintenance.PreviousBytes > 0 ? bytes - maintenance.PreviousBytes : 0;
        var decision = PrefixCompactionPolicy.Decide(measured.UsedTokens, registeredWindow,
            bytes, LlmRequestTextBudget.ResolveLimit(request),
            growthTokens, growthBytes,
            round - maintenance.LastAttemptRound, thresholds, inputLimit);
        maintenance.ProtectionRequired = decision.WaitForCandidate;
        maintenance.PreviousTokens = measured.UsedTokens;
        maintenance.PreviousBytes = bytes;
        // 2026-10-25：只在**真的准备压缩**时提到 Information。
        // 理由：压缩是本仓最大的缓存杀手（占缺失 token 近六成），而“为什么现在压”
        // 取决于 pressure / window / limit 三个入参；写在 Debug 上等于生产环境看不见，
        // 排查时只能反推。未触发时仍走 Debug，不污染常规日志。
        if (decision.Prepare)
            services._logger.LogInformation(
                "[AgentExec:Compaction] Boundary decision session={Session} round={Round} prepare={Prepare} commit={Commit} wait={Wait} pressure={Pressure} tokens={Tokens} window={Window} bytes={Bytes} limit={Limit} inputLimit={InputLimit} workUnitCapacity={WorkUnit} growthTokens={GrowthTokens} growthBytes={GrowthBytes} reason={Reason} hasCandidate={HasCandidate} ready={Ready}",
                request.SessionId, round + 1, decision.Prepare, decision.CommitReady, decision.WaitForCandidate,
                decision.Pressure.ToString("F4", System.Globalization.CultureInfo.InvariantCulture),
                measured.UsedTokens, registeredWindow, bytes, LlmRequestTextBudget.ResolveLimit(request),
                inputLimit, request.UsageBudget?.MaxInputTokens,
                growthTokens, growthBytes, decision.Reason,
                maintenance.Candidate is not null, maintenance.Candidate?.IsReady);
        else
            services._logger.LogDebug(
            "[AgentExec:Compaction] Boundary decision session={Session} round={Round} prepare={Prepare} commit={Commit} wait={Wait} pressure={Pressure} tokens={Tokens} window={Window} bytes={Bytes} limit={Limit} growthTokens={GrowthTokens} growthBytes={GrowthBytes} hasCandidate={HasCandidate} ready={Ready}",
            request.SessionId, round + 1, decision.Prepare, decision.CommitReady, decision.WaitForCandidate,
            decision.Pressure.ToString("F4", System.Globalization.CultureInfo.InvariantCulture),
            measured.UsedTokens, registeredWindow, bytes, LlmRequestTextBudget.ResolveLimit(request),
            growthTokens, growthBytes, maintenance.Candidate is not null,
            maintenance.Candidate?.IsReady);
        if (maintenance.Candidate is null && !maintenance.CheckedOutParked)
        {
            maintenance.CheckedOutParked = true;
            var parked = await _warmPrefixCandidates.TryTakeAsync(request.SessionId);
            if (parked is { } existing)
            {
                if (!decision.Prepare && decision.Reason == "stable_prefix")
                {
                    await existing.Candidate.DisposeAsync();
                }
                else
                {
                    maintenance.CompactionId = existing.CompactionId;
                    maintenance.Candidate = existing.Candidate;
                }
            }
        }
        // At most one fresh recovery after an obsolete prepared candidate, never duplicate a summary per round.
        for (var recovery = 0; recovery < 2; recovery++)
        {
            if (maintenance.Candidate is null)
            {
                if (!decision.Prepare) return maintenance.LastResult = WarmPrefixCompactionOutcome.NotNeeded;
                var frozenHistory = durableHistory.ToList();
                var frozenOutbound = exactOutboundHistory.ToArray();
                var frozenTools = llmTools.ToArray();
                var id = $"warm-prefix:{request.ExecutionIdentity?.RunId ?? request.SessionId}:r{round + 1}:{Guid.NewGuid():N}";
                if (services._contextCompactionService?.TryBeginPreparedCompaction(request.SessionId, id, !decision.WaitForCandidate) == false)
                    return maintenance.LastResult = new(false, null, thresholds.Prepare, thresholds.Target, null,
                        WarmPrefixCompactionDisposition.DeferredSoft, SkipReason: "compaction_in_progress");
                maintenance.CompactionId = id;
                // Background preparation is bounded by PreparationIdleTimeoutSeconds and explicit disposal
                // (turn cancellation, eviction, or shutdown), not by normal turn completion.
                maintenance.Candidate = new(async (preparation, token) =>
                {
                    var trace = new Diagnostics.CompactionDiagnosticJournal.SnapshotId(request.WorkspaceId, request.SessionId, id);
                    try
                    {
                        var outcome = await services.WarmPrefixCandidateGenerator.GenerateWarmPrefixCandidateAsync(request, agentInstanceId,
                            frozenHistory, frozenOutbound, frozenTools, effectiveLlmConfig, round,
                            token, !decision.WaitForCandidate, id, preparation, thresholds, decision.WaitForCandidate);
                        if (!outcome.Compacted && outcome.Disposition != WarmPrefixCompactionDisposition.NotNeeded
                            && services._compactionDiagnostics is { } journal)
                            await journal.RecordAsync(trace, "outcome", new
                            {
                                applied = false, outcome = outcome.Disposition.ToString(), reason = outcome.SkipReason,
                                outcome.DurationMs, beforeTokens = outcome.Plan?.InitialUsedTokens,
                            });
                        return outcome;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        var reason = preparation.CancellationReason;
                        var timedOut = reason == "candidate_preparation_idle_timeout";
                        var evidence = preparation.GetEvidence();
                        if (services._compactionDiagnostics is { } journal)
                            await journal.RecordAsync(trace, "interrupted", new { reason, evidence });
                        services._logger.LogWarning("[AgentExec:Compaction] Candidate interrupted session={Session} compactionId={Id} reason={Reason} progress={Progress}",
                            request.SessionId, id, reason, JsonSerializer.Serialize(evidence));
                        await EmitCandidateStageAsync(request, id, timedOut ? "failed" : "cancelled",
                            timedOut ? SseEventTypes.ContextCompactionFailed : SseEventTypes.ContextCompactionSkipped,
                            reason, maintenance.ProtectionRequired);
                        return new(false, null, thresholds.Prepare, thresholds.Target, null,
                            timedOut ? WarmPrefixCompactionDisposition.Failed : WarmPrefixCompactionDisposition.DeferredSoft,
                            SkipReason: reason, DiagnosticEvidence: evidence);
                    }
                    catch (Exception ex)
                    {
                        if (services._compactionDiagnostics is { } journal)
                            await journal.RecordAsync(trace, "interrupted", new { errorType = ex.GetType().Name });
                        services._logger.LogWarning(ex, "[AgentExec:Compaction] Candidate preparation failed session={Session} compactionId={Id}", request.SessionId, id);
                        await EmitCandidateStageAsync(request, id, "failed", SseEventTypes.ContextCompactionFailed,
                            "candidate_preparation_failed", false);
                        return new(false, null, thresholds.Prepare, thresholds.Target, null, WarmPrefixCompactionDisposition.Failed,
                            SkipReason: "candidate_preparation_failed");
                    }
                    finally { services._contextCompactionService?.EndPreparedCompaction(request.SessionId, id); }
                }, CancellationToken.None, TimeSpan.FromSeconds(options.PreparationIdleTimeoutSeconds));
            }
            var candidate = maintenance.Candidate;
            if (decision.WaitForCandidate && !candidate.IsReady && !candidate.Completion.IsCompleted)
            {
                await EmitCandidateStageAsync(request, maintenance.CompactionId!, "waiting", SseEventTypes.ContextCompactionStarted,
                    decision.Reason, true);
                await candidate.WaitUntilReadyAsync(ct);
            }
            if (!candidate.Completion.IsCompleted && (!decision.CommitReady || !candidate.IsReady))
                return maintenance.LastResult = new(false, null, thresholds.Prepare, thresholds.Target, null,
                    WarmPrefixCompactionDisposition.DeferredSoft, SkipReason: "candidate_preparing_prefix_unchanged");

            if (candidate.IsReady && !candidate.Completion.IsCompleted)
            {
                await EmitCandidateStageAsync(request, maintenance.CompactionId!, "applying", SseEventTypes.ContextCompactionStarted,
                    decision.Reason, true);
                await candidate.CommitAtBoundaryAsync(new(request, round, durableHistory, exactOutboundHistory, llmTools, effectiveLlmConfig, ct));
            }
            var result = await candidate.Completion;
            await candidate.DisposeAsync();
            maintenance.Candidate = null;
            maintenance.LastAttemptRound = round;
            maintenance.LastResult = result;
            if (result.Compacted)
            {
                var afterBytes = bytes - durableBytesBefore + LlmRequestTextBudget.Measure(durableHistory, llmTools);
                maintenance.ProtectionRequired = PrefixCompactionPolicy.Decide(result.AppliedAfterUsedTokens ?? measured.UsedTokens,
                    registeredWindow, afterBytes, LlmRequestTextBudget.ResolveLimit(request),
                    thresholds: thresholds, effectiveInputLimit: inputLimit).WaitForCandidate;
                // Growth is measured within an epoch, never across its checkpoint switch.
                maintenance.PreviousTokens = 0;
                maintenance.PreviousBytes = 0;
            }
            if (recovery == 0 && decision.WaitForCandidate && result.SkipReason is
                "tool_spec_changed" or "route_changed" or "after_summary_exceeds_text_budget" or "after_summary_exceeds_hard_limit") continue;
            var evidence = new Dictionary<string, string>(result.DiagnosticEvidence ?? new Dictionary<string, string>())
            {
                ["registered_context_window_tokens"] = registeredWindow.ToString(),
                ["compaction_blocking_ratio"] = thresholds.Wait.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["compaction_trigger_tokens"] = Math.Floor(registeredWindow * thresholds.Wait).ToString(),
                ["estimated_request_tokens"] = measured.UsedTokens.ToString(),
                ["compaction_pressure"] = decision.Pressure.ToString("F4", System.Globalization.CultureInfo.InvariantCulture),
                ["compaction_upload_blocking_ratio"] = thresholds.UploadWait.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            return maintenance.LastResult = result with { DiagnosticEvidence = evidence };
        }
        return maintenance.LastResult;
    }

    internal Task EmitCandidateStageAsync(RuntimeDispatchRequest request, string id, string stage,
        string eventType, string reason, bool blocking)
    {
        if (eventType == SseEventTypes.ContextCompactionStarted)
            services._contextCompactionService?.UpdatePreparedCompaction(request.SessionId, id, stage, !blocking);
        return services._contextManager.EmitWarmPrefixCompactionLifecycleAsync(
            request.SessionId, request.WorkspaceId, eventType,
            new { compactionId = id, sessionId = request.SessionId, mode = "WarmPrefix", stage, reason,
                error = reason == "candidate_preparation_idle_timeout" ? "压缩长时间未取得有效进展，已停止准备；原会话保持完整。" : null,
                background = !blocking, requiresSynchronousProtection = blocking, applied = false,
                prefixUnchanged = stage != "applied", historyPreserved = true, durableCheckpoint = false },
            request.ExecutionIdentity?.TraceId, CancellationToken.None);
    }
}
