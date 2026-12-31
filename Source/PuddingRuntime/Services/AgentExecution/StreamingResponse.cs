using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services;

internal static class StreamingResponse
{
    internal static async IAsyncEnumerable<ServerSentEventFrame> RunAsync(AgentTurnOrchestrator services, StreamingTurnState turn)
    {
        if (turn.PendingRecovery is not null && turn.ResumeFailure is null)
            turn.InjectedHistory.Add(new ChatMessage(ChatRole.User, UpstreamRecovery.Notice));
        turn.PendingRecovery = null;

        var prefixStartedAt = DateTimeOffset.UtcNow;
        var prefixSw = System.Diagnostics.Stopwatch.StartNew();
        turn.PrefixSnapshot = PrefixCacheSnapshotBuilder.Build(
            turn.InjectedHistory,
            turn.LlmTools,
            prefixChangeReason: turn.RoundPrefixChangeReason);
        prefixSw.Stop();
        await services.Telemetry.RecordActivityAsync(
            turn.StreamTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "agent.prefix_snapshot.build",
            status: RuntimeActivityStatuses.Succeeded,
            prefixStartedAt,
            endedAt: DateTimeOffset.UtcNow,
            durationMs: prefixSw.ElapsedMilliseconds,
            summary: "Built prompt prefix snapshot for cache diagnostics.",
            metadata: new Dictionary<string, string>
            {
                ["round"] = (turn.Round + 1).ToString(),
                ["message_count"] = turn.InjectedHistory.Count.ToString(),
                ["tool_count"] = turn.LlmTools.Count.ToString(),
                ["prefix_hash"] = turn.PrefixSnapshot.PrefixHash ?? "",
                ["history_anchor_hash"] = turn.PrefixSnapshot.HistoryAnchorHash ?? "",
                ["prefix_change_reason"] = turn.PrefixSnapshot.PrefixChangeReason ?? "",
                ["serialization_version"] = turn.PrefixSnapshot.SerializationVersion,
            },
            error: null,
            ct: CancellationToken.None);
        turn.LastPrefixSnapshot = turn.PrefixSnapshot;
        IAsyncEnumerator<StreamDelta> llmEnumerator;
        services.Telemetry.ReportLiveness(turn.Request, "llm.started");
        // Managed Work executions carry a host-bound budget carrier and must go through the invocation facade.
        var budgetAttempt = WorkBudgetAttempt.Create(turn.Request.ExecutionIdentity);
        WorkBudgetAttempt.RequireInvocationFacade(turn.Request.ExecutionIdentity, services._llmInvocationService);
        if (budgetAttempt is not null)
        {
            WorkBudgetAttempt.EnsureIdentityMatches(turn.Request.ExecutionIdentity, turn.Request.WorkspaceId,
                turn.Instance.AgentInstanceId, turn.Request.SessionId);
        }
        if (services._llmInvocationService is not null)
        {
            llmEnumerator = services._llmInvocationService.InvokeStreamAsync(new PuddingCode.Runtime.LlmInvocationRequest
            {
                InvocationId = turn.AgentInvocationId,
                LocalEstimatedTokens = PuddingCode.Observability.LlmRequestCapture.Enabled
                    ? turn.ContextUsageSnapshot?.RawEstimatedTokens : null,
                WorkspaceId = turn.Request.WorkspaceId,
                SessionId = turn.Request.SessionId,
                AgentInstanceId = turn.Instance.AgentInstanceId,
                AgentTemplateId = turn.Request.AgentTemplateId,
                Profile = TurnModelSettings.RequireInvocationProfile(turn.Request),
                Messages = turn.InjectedHistory,
                Tools = turn.LlmTools,
                PrefixSnapshot = turn.PrefixSnapshot,
                ConfigOverride = turn.EffectiveLlmConfig,
                BudgetAttempt = budgetAttempt,
            }, turn.Ct).GetAsyncEnumerator(turn.Ct);
        }
        else
        {
            // ADR-027 legacy fallback for tests only (LLM client)
            services._logger.LogWarning("[AgentExec:Stream] LlmInvocationService not wired, falling back to direct LLM client — session={Session}", turn.Request.SessionId);
            llmEnumerator = services._llmClient.ChatStreamAsync(
                turn.Request.WorkspaceId,
                turn.Request.SessionId,
                turn.Request.AgentTemplateId,
                turn.InjectedHistory,
                tools: turn.LlmTools,
                llmConfig: turn.EffectiveLlmConfig,
                ct: turn.Ct).GetAsyncEnumerator(turn.Ct);
        }
        turn.LlmPrepareSw.Stop();
        turn.TurnTimings.EndPrepare(turn.LlmPrepareSw.ElapsedMilliseconds);
        turn.LoopCtx.Audit?.Request(turn.PrefixSnapshot, turn.FrozenTools.ExposurePlan.AvailableToolCount,
            turn.LlmTools.Count, turn.FrozenTools.ExposurePlan.EvictedToolCount);
        turn.TurnTimings.BeginModelCall();
        await services.Telemetry.RecordActivityAsync(
            turn.StreamTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "agent.llm.prepare",
            status: RuntimeActivityStatuses.Succeeded,
            turn.LlmPrepareStartedAt,
            endedAt: DateTimeOffset.UtcNow,
            durationMs: turn.LlmPrepareSw.ElapsedMilliseconds,
            summary: "Prepared streaming LLM invocation before provider read.",
            metadata: new Dictionary<string, string>
            {
                ["round"] = (turn.Round + 1).ToString(),
                ["message_count"] = turn.InjectedHistory.Count.ToString(),
                ["tool_count"] = turn.LlmTools.Count.ToString(),
                ["estimated_context_tokens"] = (turn.ContextUsageSnapshot?.UsedTokens ?? 0).ToString(),
                ["model_id"] = turn.EffectiveLlmConfig?.ModelId ?? "",
                ["endpoint_host"] = TurnStreamDiagnostics.SafeHost(turn.EffectiveLlmConfig?.Endpoint),
                ["path"] = services._llmInvocationService is not null ? "llm_invocation_service" : "direct_llm_client",
                ["current_message_id"] = turn.Request.MessageId ?? "",
                ["current_input_sha256"] = TurnInput.ComputeCurrentTurnInputHash(turn.Request),
            },
            error: null,
            ct: CancellationToken.None);
        // Final preflight also covers protected/current input and post-compaction injection.
        // Failed compaction must never fall through to another oversized upload.
        turn.ReceivedDelta = false;
        turn.LlmException = turn.ResumeFailure ?? LlmRequestTextBudget.Validate(turn.Request, turn.InjectedHistory, turn.LlmTools, turn.CompactionFailureReason, turn.CompactionEvidence, turn.WarmPrefixMaintenance.ProtectionRequired);
        turn.LoopCtx.Audit?.Guard("text_budget", turn.LlmException is not null);
        if (turn.LlmException is null && services._compactionDiagnostics is { } journal)
            await journal.FirstInputAsync(turn.Request.WorkspaceId, turn.Request.SessionId, turn.AgentInvocationId,
                turn.EffectiveLlmConfig?.ModelId, turn.InjectedHistory, turn.LlmTools);
        turn.ProviderStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (turn.LlmException is null)
            {
                StreamDelta delta;
                try
                {
                    var hasNext = services._frozenVisionContext is null
                        ? await llmEnumerator.MoveNextAsync()
                        : await services._frozenVisionContext.MoveNextAsync(
                            llmEnumerator, turn.Request.CallerLlmSnapshot);
                    if (!hasNext)
                        break;
                    delta = llmEnumerator.Current;
                    turn.ReceivedDelta = true;
                }
                catch (Exception ex)
                {
                    turn.LlmException = ex;
                    break;
                }

                if (turn.TurnTimings.ObserveProviderDelta(delta))
                {
                    services._logger.LogInformation(
                        "[AgentExec:Perf] PROVIDER_TTFT session={Session} round={Round} ttft={Ttft}ms headers={Headers}ms reasoning={Reasoning}ms content={Content}ms tool={Tool}ms source={Source}",
                        turn.Request.SessionId,
                        turn.Round + 1,
                        turn.TurnTimings.ProviderTtftMs,
                        turn.TurnTimings.ProviderHeadersMs,
                        turn.TurnTimings.ProviderFirstReasoningMs,
                        turn.TurnTimings.ProviderFirstContentMs,
                        turn.TurnTimings.ProviderFirstToolDeltaMs,
                        delta.ProviderDispatchElapsedMs is not null ? "provider_dispatch" : "local_model_call");
                }

                // 思维链增量 → thinking 事件
                if (!string.IsNullOrEmpty(delta.ReasoningDelta))
                {
                    turn.RoundThinkingFrames++;
                    turn.ReasoningBuf.Append(delta.ReasoningDelta);
                    services.Telemetry.ReportMeaningfulProgress(
                        turn.Request,
                        "llm.streaming.reasoning",
                        delta.ReasoningDelta);
                    var thinkingFrame = ServerSentEventFrame.Json(SseEventTypes.Thinking,
                        new { delta = delta.ReasoningDelta });
                    await turn.StreamOutput.AppendAsync(thinkingFrame);
                    yield return thinkingFrame;
                    _ = services._eventBus?.EmitAsync(new StreamingEvent
                    {
                        Type = StreamingEventTypes.AgentThinking,
                        Data = new { delta = delta.ReasoningDelta }
                    }, turn.Ct);
                }

                // 文本增量 → delta 事件
                if (!string.IsNullOrEmpty(delta.ContentDelta))
                {
                    turn.RoundDeltaFrames++;
                    turn.TurnTimings.MarkFirstContentFrame();
                    var originalDelta = delta.ContentDelta;
                    turn.ReplyBuf.Append(originalDelta);
                    services.Telemetry.ReportMeaningfulProgress(
                        turn.Request,
                        "llm.streaming.content",
                        originalDelta);
                    var deltaFrame = ServerSentEventFrame.Json(SseEventTypes.Delta,
                        new { delta = originalDelta });
                    await turn.StreamOutput.AppendAsync(deltaFrame);
                    yield return deltaFrame;
                    _ = services._eventBus?.EmitAsync(new StreamingEvent
                    {
                        Type = StreamingEventTypes.AgentDelta,
                        Data = new { delta = originalDelta }
                    }, turn.Ct);
                }

                // 工具调用增量 → 累积
                if (delta.ToolCallIndex != null)
                {
                    if (turn.Ptc is { Hybrid: false })
                    {
                        var first = turn.AccumulatedToolCalls.FirstOrDefault();
                        turn.InvalidPtcDelta |= delta.ToolCallIndex != 0 ||
                            (first?.Arguments.Length ?? 0) + (long)(delta.ToolCallArgsDelta?.Length ?? 0) > turn.Ptc.MaxArgumentChars ||
                            (first?.Name.Length ?? 0) + (long)(delta.ToolCallNameDelta?.Length ?? 0) > "run_code".Length ||
                            (first?.Id.Length > 0 && delta.ToolCallId is { } id && first.Id != id);
                        if (turn.InvalidPtcDelta)
                        {
                            turn.HasToolCalls = true;
                            continue;
                        }
                    }
                    TurnToolProtocol.AccumulateToolCall(turn.AccumulatedToolCalls, delta);
                    if (delta.ToolCallIdWasSynthesized)
                        turn.SynthesizedToolCallIndexes.Add(delta.ToolCallIndex.Value);
                    turn.HasToolCalls = true;
                    services.Telemetry.ReportMeaningfulProgress(
                        turn.Request,
                        "llm.streaming.tool_call",
                        $"{delta.ToolCallIndex}\u001f{delta.ToolCallId}\u001f" +
                        $"{delta.ToolCallNameDelta}\u001f{(turn.Ptc is null ? delta.ToolCallArgsDelta : null)}");
                }

                if (delta.Usage is not null)
                {
                    turn.Usage = TurnTelemetry.ApplyResolvedModelCapacity(delta.Usage, turn.EffectiveLlmConfig);
                    // R1：流式主调用按本轮身份落账，usage 才能配到上面冻结的准备记录。
                    TurnTelemetry.RecordProviderContextUsageSnapshot(
                        turn.Request.SessionId,
                        turn.Usage,
                        services._contextUsageSnapshotStore,
                        LlmCallPurposes.Agent,
                        turn.AgentInvocationId,
                        turn.AgentAttemptId);
                }

                if (delta.ContinuationState is not null)
                    turn.ContinuationState = delta.ContinuationState;

                if (!string.IsNullOrWhiteSpace(delta.FinishReason))
                    turn.LlmFinishReason = delta.FinishReason;

                if (string.IsNullOrEmpty(delta.ReasoningDelta)
                    && string.IsNullOrEmpty(delta.ContentDelta)
                    && delta.ToolCallIndex is null)
                    services.Telemetry.ReportLiveness(turn.Request, "llm.streaming.keepalive");
            }
        }
        finally
        {
            await llmEnumerator.DisposeAsync();
            turn.TurnTimings.EndModelCall();
            turn.LoopCtx.Audit?.Usage(turn.Usage);
        }
    }
}
