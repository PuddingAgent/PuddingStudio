using PuddingCode.Abstractions;
using PuddingCode.Core;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

internal static class StreamingRecovery
{
    internal static async IAsyncEnumerable<ServerSentEventFrame> RunAsync(AgentTurnOrchestrator services, StreamingTurnState turn)
    {
        if (turn.LlmException is not null && !turn.ReceivedDelta && !turn.Ct.IsCancellationRequested
            && turn.Recovery is not null && turn.Recovery.TryStart(turn.LlmException, turn.InjectedHistory, out var causeCode))
        {
            var delay = turn.Request.ExecutionIdentity!.Recovery!.Backoff;
            services._logger.LogWarning(
                "[AgentExec] Upstream recovery command={CommandId} count=1 cause={Cause} delayMs={DelayMs}",
                turn.Request.ExecutionIdentity.CommandId, causeCode, delay.TotalMilliseconds);
            try
            {
                await Task.Delay(delay, turn.Ct);
                turn.PendingRecovery = turn.LlmException;
                turn.LoopCtx.Audit?.Retry();
                turn.Round--;
                turn.Action = TurnRoundAction.Retry;
                yield break;
            }
            catch (OperationCanceledException cancelled) when (turn.Ct.IsCancellationRequested)
            {
                turn.LlmException = cancelled;
            }
        }

        if (turn.LlmException is OperationCanceledException && turn.Ct.IsCancellationRequested)
        {
            var deadlineReached =
                turn.Request.ExecutionDeadlineUtc is { } deadline &&
                DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
            turn.TerminalStreamStatus = deadlineReached ? "timed_out" : "cancelled";
            turn.Reply = deadlineReached
                ? $"Execution timed out at {turn.Request.ExecutionDeadlineUtc:O}."
                : "Execution cancelled.";
            var terminationFrame = deadlineReached
                ? ServerSentEventFrame.Json(
                    SseEventTypes.Error,
                    new
                    {
                        code = TerminalErrorCodes.ExecutionTimeout,
                        message = turn.Reply,
                        status = turn.TerminalStreamStatus,
                    })
                : ServerSentEventFrame.Json(
                    SseEventTypes.Cancelled,
                    new { message = turn.Reply, status = turn.TerminalStreamStatus });
            await turn.StreamOutput.AppendAsync(terminationFrame);
            yield return terminationFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        // LLM API 出错 → 发送结构化 error，并将本 turn 标记为终止错误。
        if (turn.LlmException != null)
        {
            if (turn.LlmException is VisionPipelineException && turn.VisionContinuation.TryActivate(turn.InjectedHistory))
            {
                services._logger.LogWarning(turn.LlmException, "[VisionTextContinuation] Retrying text turn with explicit historical image references session={Session}", turn.Request.SessionId);
                turn.LoopCtx.Audit?.Retry();
                turn.Round--;
                turn.Action = TurnRoundAction.Retry;
                yield break;
            }
            if (!turn.ProviderInputRecoveryAttempted
                && LlmRequestBudgetGuard.TryGetProviderMaxInputTokens(turn.LlmException, out var providerMaxInputTokens))
            {
                turn.ProviderInputRecoveryAttempted = true;
                services._contextUsageSnapshotStore?.RecordProviderInputLimitFailure(
                    turn.Request.SessionId,
                    providerMaxInputTokens);
                services._logger.LogWarning(
                    turn.LlmException,
                    "[AgentExec:ContextBudget] Provider rejected input length; recalibrating and retrying once session={Session} round={Round} providerMaxInput={ProviderMaxInput}",
                    turn.Request.SessionId,
                    turn.Round + 1,
                    providerMaxInputTokens);
                turn.LoopCtx.Audit?.Retry();
                turn.Round--;
                turn.Action = TurnRoundAction.Retry;
                yield break;
            }

            turn.ConsecutiveLlmFailures++;
            var errorTimestampUtc = DateTimeOffset.UtcNow;
            services._logger.LogError(turn.LlmException,
                "[AgentExec] LLM API error in streaming loop, round={Round} consecutiveLlmFailures={ConsecutiveFailures}",
                turn.Round, turn.ConsecutiveLlmFailures);
            // 同一外部 API 瞬时故障导致的多次重试只计 1 次 fuse 错误
            RuntimeFuseResult? fuse = null;
            if (turn.LlmException is not VisionPipelineException && turn.ConsecutiveLlmFailures == 1)
            {
                fuse = services._runtimeControl?.RecordError(
                    turn.Request.SessionId,
                    RuntimeErrorKind.Api,
                    "llm",
                    turn.LlmException.Message);
            }
            else
            {
                // 后续连续失败仍检查 fuse 状态（可能被其他错误触发），但不重复计数
                var status = services._runtimeControl?.GetStatus(turn.Request.SessionId).Session;
                if (status?.State == SessionState.Faulted)
                {
                    fuse = new RuntimeFuseResult
                    {
                        Triggered = true,
                        Summary = status.FaultSummary ?? "Session faulted.",
                        RecentErrors = status.RecentErrors,
                        WarningLevel = FuseWarningLevel.Critical,
                        WindowErrorCount = status.WindowErrorCount,
                        SameFingerprintCount = status.SameFingerprintCount,
                    };
                }
            }
            string errMessage;
            if (turn.LlmException is VisionPipelineException visionError)
            {
                errMessage = visionError.UserMessage;
            }
            else if (fuse is { Triggered: true })
            {
                errMessage = fuse.Summary;
            }
            else if (turn.ConsecutiveLlmFailures > 1)
            {
                errMessage = $"LLM 调用失败（第 {turn.ConsecutiveLlmFailures} 次重试）: {turn.LlmException.Message}";
            }
            else
            {
                errMessage = fuse is { WarningLevel: not FuseWarningLevel.None }
                    ? $"{fuse.Summary}\n{turn.LlmException.Message}"
                    : $"LLM 调用失败: {turn.LlmException.Message}";
            }
            turn.TerminalStreamError = TurnStreamDiagnostics.BuildStreamErrorDiagnostic(
                turn.Request,
                traceId: turn.StreamTrace.TraceId,
                agentInstanceId: turn.Instance.AgentInstanceId,
                llmConfig: turn.EffectiveLlmConfig,
                round: turn.Round + 1,
                turn.MaxRounds,
                consecutiveFailures: turn.ConsecutiveLlmFailures,
                exception: turn.LlmException,
                message: errMessage,
                timestampUtc: errorTimestampUtc);
            services._logger.LogError(turn.LlmException,
                "[AgentExec] Terminal stream error errorId={ErrorId} session={Session} messageId={MessageId} traceId={TraceId} location={Location}",
                turn.TerminalStreamError.ErrorId,
                turn.TerminalStreamError.SessionId,
                turn.TerminalStreamError.MessageId ?? "",
                turn.TerminalStreamError.TraceId ?? "",
                turn.TerminalStreamError.Location);

            var errFrame = ServerSentEventFrame.Json(SseEventTypes.Error, turn.TerminalStreamError);
            await turn.StreamOutput.AppendAsync(errFrame);
            yield return errFrame;
            if (fuse is { Triggered: true })
            {
                turn.FaultedByFuse = true;
                turn.FaultSummary = fuse.Summary;
            }
            turn.Reply = TurnStreamDiagnostics.BuildStreamErrorDiagnosticMarkdown(turn.TerminalStreamError);
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        // LLM 调用成功 → 重置连续失败计数
        turn.ConsecutiveLlmFailures = 0;
        turn.LoopCtx.CostFeedback?.CompleteRound(System.Diagnostics.Stopwatch.GetElapsedTime(turn.ProviderStarted), turn.Usage,
            () => ContextUsageSnapshotStore.CountTokens(turn.ReplyBuf.ToString(), turn.EffectiveLlmConfig?.ModelId)
                + ContextUsageSnapshotStore.CountTokens(turn.ReasoningBuf.ToString(), turn.EffectiveLlmConfig?.ModelId)
                + turn.AccumulatedToolCalls.Sum(call => ContextUsageSnapshotStore.CountTokens(call.Name + call.Arguments,
                    turn.EffectiveLlmConfig?.ModelId)));
        var llmOutputTruncated = AgentOutputTruncationPolicy.IsTruncated(turn.LlmFinishReason);
        var callIssue = PtcTurn.CallIssue.None;
        if (turn.Ptc is not null && turn.HasToolCalls && !llmOutputTruncated)
        {
            var calls = turn.AccumulatedToolCalls.Select(t => new ToolCall(t.Id, t.Name, t.Arguments)).ToArray();
            if (turn.InvalidPtcDelta)
                callIssue = PtcTurn.CallIssue.Incomplete;
            else
            {
                callIssue = turn.Ptc.Capture(calls, turn.LlmFinishReason, turn.LlmTools, turn.FrozenTools, out var safeCalls);
                for (int i = 0; i < safeCalls.Count; i++)
                {
                    turn.AccumulatedToolCalls[i].Name = safeCalls[i].Name;
                    turn.AccumulatedToolCalls[i].Arguments = safeCalls[i].ArgumentsJson;
                }
            }
            if (callIssue != PtcTurn.CallIssue.None) turn.AccumulatedToolCalls.Clear();
        }
        if (llmOutputTruncated)
        {
            // Responses may finish while a function_call's JSON arguments are still
            // incomplete. Preserve the provider output for audit/replay, but never run
            // a truncated call in the current agent round.
            turn.HasToolCalls = false;
            turn.AccumulatedToolCalls.Clear();
            turn.SynthesizedToolCallIndexes.Clear();
            services._logger.LogWarning(
                "[AgentExec:Stream] LLM response truncated finishReason={FinishReason} session={Session} round={Round} contentChars={ContentChars} reasoningChars={ReasoningChars}",
                turn.LlmFinishReason,
                turn.Request.SessionId,
                turn.Round + 1,
                turn.ReplyBuf.Length,
                turn.ReasoningBuf.Length);
        }
        services.Telemetry.ReportMeaningfulProgress(
            turn.Request,
            "llm.completed",
            turn.ReplyBuf + "\u001f" + string.Join(
                "\u001e",
                turn.AccumulatedToolCalls.Select(call => $"{call.Name}:{call.Arguments}")));

        // ADR-043 Prefix Hash 数据流修复：LLM 流式调用完成后将本轮 prefix snapshot
        // 与 usage 一起写入 TokenUsageEvents，供 agent_diagnostics cache_health
        // 统计 distinct_prefix_hashes（此前快照只写入活动/遥测日志，从未落库）。必须先于
        // usage SSE 暴露给 ConversationProjector，避免投影 fallback 与 direct row 发生竞态双写。
        if (turn.Usage is not null && services._tokenUsageRecorder is not null)
        {
            try
            {
                var canonicalToolNames = turn.AccumulatedToolCalls
                    .Select(call => HarnessToolCompatibilityAdapter
                        .Normalize(call.Name, call.Arguments)
                        .ToolName);
                await services._tokenUsageRecorder.RecordAttributedRequiredAsync(
                    turn.Usage,
                    sourceType: "agent_llm",
                    // 同 Buffered 路径：并入 RunId，避免同父 Turn 多派发时账本键相撞。
                    sourceId: $"{turn.Request.SessionId}:{turn.StreamTrace.TraceId}:{turn.Request.ExecutionIdentity?.RunId ?? "no-run"}:{turn.Round + 1}",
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
                    "[AgentExec:Stream] Token usage recording deferred session={Session} round={Round}",
                    turn.Request.SessionId, turn.Round + 1);
            }
        }

        // direct attribution 已提交（或明确失败）后再发送 usage；失败时投影器仍可补记。
        if (turn.Usage is not null)
        {
            var usageFrame = ServerSentEventFrame.Json(SseEventTypes.Usage, turn.Usage);
            await turn.StreamOutput.AppendAsync(usageFrame);
            yield return usageFrame;
        }

        var budgetAfterRound = turn.UsageBudgetTracker.RecordInvocationUsage(turn.Usage);
        turn.LoopCtx.Audit?.Guard("usage_budget", budgetAfterRound.ShouldStop);
        if (budgetAfterRound.ShouldStop)
        {
            turn.TerminalStreamStatus = "budget_exhausted";
            turn.Reply = budgetAfterRound.Message ?? "WorkUnit usage budget exhausted.";
            services._logger.LogWarning(
                "[AgentExec:WorkUnitBudget] Stopped after streaming LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cacheHit={CacheHitTokens} cost={Cost}",
                turn.Request.SessionId,
                turn.Round + 1,
                budgetAfterRound.ErrorCode,
                budgetAfterRound.InputTokens,
                budgetAfterRound.OutputTokens,
                budgetAfterRound.CacheHitTokens,
                budgetAfterRound.Cost);
            var budgetFrame = ServerSentEventFrame.Json(
                SseEventTypes.Error,
                new
                {
                    code = budgetAfterRound.ErrorCode,
                    message = turn.Reply,
                    status = turn.TerminalStreamStatus,
                });
            await turn.StreamOutput.AppendAsync(budgetFrame);
            yield return budgetFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        if (callIssue != PtcTurn.CallIssue.None)
        {
            if (turn.Ptc!.TryScheduleCorrection(callIssue, turn.Round, turn.MaxRounds, services._logger))
            {
                if (turn.Ptc.DeferredToolIds.Count > 0)
                    turn.ToolSpecChangedForNextRound |= services.ToolCatalog.CommitToolPromotion(turn.Request.SessionId, turn.FrozenTools,
                        turn.LoadedToolIds, turn.LlmTools, turn.Ptc.DeferredToolIds).IsExposureEpochChange;
                turn.LoopCtx.Audit?.Retry();
                turn.Action = TurnRoundAction.Retry;
                yield break;
            }
            turn.TerminalStreamStatus = "failed";
            turn.Reply = turn.Ptc.RejectionMessage(callIssue);
            var invalid = ServerSentEventFrame.Json(SseEventTypes.Error, new { message = turn.Reply });
            await turn.StreamOutput.AppendAsync(invalid);
            yield return invalid;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        if (llmOutputTruncated)
        {
            if (AgentOutputTruncationPolicy.ShouldRetry(
                    turn.OutputTruncationRecoveryAttempts,
                    turn.Round,
                    turn.MaxRounds))
            {
                turn.LoopCtx.Audit?.Retry();
                turn.OutputTruncationRecoveryAttempts++;
                turn.History.Add(new ChatMessage(
                    ChatRole.User,
                    AgentOutputTruncationPolicy.RecoveryPrompt(turn.ReplyBuf.Length > 0)));
                services._logger.LogWarning(
                    "[AgentExec:Stream] Recovering truncated provider output session={Session} round={Round} attempt={Attempt} contentChars={ContentChars} reasoningChars={ReasoningChars}",
                    turn.Request.SessionId,
                    turn.Round + 1,
                    turn.OutputTruncationRecoveryAttempts,
                    turn.ReplyBuf.Length,
                    turn.ReasoningBuf.Length);
                turn.Action = TurnRoundAction.Retry;
                yield break;
            }

            turn.TerminalStreamStatus = "llm_output_truncated";
            turn.Reply = "Model output reached its limit before producing a complete action or answer.";
            var truncatedFrame = ServerSentEventFrame.Json(
                SseEventTypes.Error,
                new
                {
                    code = "llm_output_truncated",
                    message = turn.Reply,
                    status = turn.TerminalStreamStatus,
                });
            await turn.StreamOutput.AppendAsync(truncatedFrame);
            yield return truncatedFrame;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        // 无工具调用 → 终止循环，replyBuf 即为最终回复
        turn.EndedWithTools = turn.HasToolCalls;
        if (!turn.HasToolCalls)
        {
            turn.Reply = turn.ReplyBuf.Length > 0
                ? turn.ReplyBuf.ToString()
                : "（Agent 未返回可展示文本）";

            // 极短回复保护：如果已执行过工具但回复太短且未到达最后轮，继续Loop给LLM机会补充
            // A complete inspected result can legitimately be a number, filename or short JSON.
            var concisePtcAnswer = turn.Ptc is { HasCompleteOutput: true } && turn.ReplyBuf.Length > 0 &&
                !string.IsNullOrWhiteSpace(turn.Reply);
            if (turn.Ptc is not { AnswerOnly: true } && !concisePtcAnswer && turn.HasExecutedAnyTool &&
                turn.Reply.Length < 30 && turn.Round < turn.MaxRounds - 1)
            {
                turn.ConsecutiveShortReplies++;
                if (turn.ConsecutiveShortReplies <= 2)
                {
                    turn.LoopCtx.Audit?.Retry();
                    turn.LoopCtx.Audit?.Guard("short_reply", true);
                    services._logger.LogWarning("[AgentExec] Short reply={Len} chars, retrying round={Round}",
                        turn.Reply.Length, turn.Round);
                    turn.History.Add(new ChatMessage(ChatRole.User,
                        $"[SYSTEM] Your response was very short ({turn.Reply.Length} chars). " +
                        "Please provide a complete, helpful response summarizing the tool results."));
                    turn.Action = TurnRoundAction.Retry;
                    yield break;
                }
            }

            var assistantReasoningContent = turn.ReasoningBuf.Length > 0
                ? turn.ReasoningBuf.ToString()
                : null;
            turn.History.Add(new ChatMessage(ChatRole.Assistant, turn.Reply,
                ReasoningContent: assistantReasoningContent,
                ContinuationState: turn.ContinuationState) { SourceTurnId = turn.Request.ExecutionIdentity?.TurnId });
            if (turn.Round < turn.MaxRounds - 1)
            {
                var lateSteeringCount = await services.Steering.TryInjectSteeringMessageAsync(
                    turn.Request,
                    turn.Instance.AgentInstanceId,
                    turn.History,
                    turn.Round,
                    turn.StreamTrace,
                    turn.Ct);
                turn.LoopCtx.Audit?.Steering(lateSteeringCount);
                if (lateSteeringCount > 0)
                {
                    services._logger.LogInformation(
                        "[AgentExec:Steering] Continuing after {Count} late steering message(s) session={Session} round={Round}",
                        lateSteeringCount,
                        turn.Request.SessionId,
                        turn.Round + 1);
                    turn.Action = TurnRoundAction.Retry;
                    yield break;
                }
            }
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }
    }
}
