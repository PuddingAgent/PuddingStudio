using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

internal static class StreamingToolDispatch
{
    internal static async IAsyncEnumerable<ServerSentEventFrame> RunAsync(AgentTurnOrchestrator services, StreamingTurnState turn)
    {
        turn.ConsecutiveShortReplies = 0;

        // 诊断：轮次帧统计
        services._logger.LogInformation(
            "[AgentExec:Stream:Round] session={Session} round={Round} deltaFrames={Deltas} thinkingFrames={Think} toolCalls={Tools} elapsedMs={Ms}",
            turn.Request.SessionId, turn.Round, turn.RoundDeltaFrames, turn.RoundThinkingFrames, turn.AccumulatedToolCalls.Count, turn.RoundSw.ElapsedMilliseconds);

        // 有工具调用 → 构建 Assistant 消息 + 发送 tool_call/tool_result 帧
        services._logger.LogDebug("[Diag] Tool calls found session={Session} round={Round} count={Count} names={Names}",
            turn.Request.SessionId, turn.Round, turn.AccumulatedToolCalls.Count,
            string.Join(",", turn.AccumulatedToolCalls.Select(t => t.Name)));
        if (turn.SynthesizedToolCallIndexes.Count > 0)
        {
            services._logger.LogWarning(
                "[LlmProtocolCompat] Synthesized tool call IDs session={Session} round={Round} count={Count} model={Model} endpointHost={EndpointHost}",
                turn.Request.SessionId,
                turn.Round,
                turn.SynthesizedToolCallIndexes.Count,
                turn.EffectiveLlmConfig?.ModelId ?? "",
                TurnStreamDiagnostics.SafeHost(turn.EffectiveLlmConfig?.Endpoint));
        }
        var assistantToolCalls = turn.AccumulatedToolCalls
            .Select(tc =>
            {
                var compatibility = HarnessToolCompatibilityAdapter.Normalize(tc.Name, tc.Arguments);
                return new ToolCall(tc.Id, compatibility.ToolName, compatibility.ArgumentsJson);
            })
            .ToList();
        var assistantContent = turn.ReplyBuf.Length > 0
            ? turn.ReplyBuf.ToString()
            : null;
        var toolRoundMessages = new List<ChatMessage>
        {
            new(
                ChatRole.Assistant,
                assistantContent,
                ToolCalls: assistantToolCalls,
                ReasoningContent: turn.ReasoningBuf.Length > 0 ? turn.ReasoningBuf.ToString() : null,
                ContinuationState: turn.ContinuationState),
        };

        // 逐个工具调用：发送 tool_call → 执行 → 发送 tool_result
        var stopAfterTool = false;
        foreach (var tc in assistantToolCalls)
        {
            var toolDecision = services._runtimeControl?.CanInvokeTool(turn.Request.SessionId, tc.Name);
            turn.LoopCtx.Audit?.Guard("tool_control", toolDecision is { Allowed: false });
            if (toolDecision is { Allowed: false })
            {
                var fuse = services._runtimeControl!.RecordError(
                    turn.Request.SessionId,
                    RuntimeErrorKind.Tool,
                    tc.Name,
                    toolDecision.Message);
                turn.FaultedByFuse = fuse.Triggered || services._runtimeControl.GetStatus(turn.Request.SessionId).Session?.State == SessionState.Faulted;
                turn.FaultSummary = fuse.Summary;
                turn.Reply = fuse.Summary;
                var blockedFrame = ServerSentEventFrame.Json(SseEventTypes.Error, new { message = fuse.Summary });
                await turn.StreamOutput.AppendAsync(blockedFrame);
                yield return blockedFrame;
                stopAfterTool = true;
                break;
            }

            var toolCallFrame = ServerSentEventFrame.Json(SseEventTypes.ToolCall,
                new
                {
                    name = tc.Name,
                    arguments = tc.ArgumentsJson,
                    toolCallId = tc.Id,
                    presentation = turn.StreamOutput.ProjectPresentation(tc.Name, tc.ArgumentsJson, null),
                });
            services.Telemetry.ReportLiveness(turn.Request, $"tool.started:{tc.Name}");
            await turn.StreamOutput.AppendAsync(toolCallFrame);
            yield return toolCallFrame;

            services._runtimeControl?.MarkSessionWaitingForTool(turn.Request.SessionId);
            _ = services._eventBus?.EmitAsync(new StreamingEvent
            {
                Type = StreamingEventTypes.AgentToolCall,
                Data = new { name = tc.Name, arguments = tc.ArgumentsJson, toolCallId = tc.Id }
            }, turn.Ct);

            var toolArgsJson = ToolArgumentPolicy.ForDispatch(tc.ArgumentsJson);
            var safeToolArgs = await services._keyVaultService.StripAsync(toolArgsJson, turn.Ct);
            var repeatKey = $"{tc.Name}|{toolArgsJson}";
            var toolStartedAt = DateTimeOffset.UtcNow;
            var toolSw = System.Diagnostics.Stopwatch.StartNew();
            turn.LoopCtx.Audit?.BeginTool(tc.Name);
            SkillResult result;
            TokenUsageDto? delegatedUsage = null;
            var executionBlocked = TurnToolAccess.DenyGuestToolCall(
                    turn.Request.Origin,
                    tc.Name,
                    out result,
                    turn.Request.ConfigurationAgentInstanceId ?? turn.Instance.AgentInstanceId)
                || (turn.Recovery is not null && turn.Recovery.BlockReplay(tc, out result))
                || turn.FailedToolCallTracker.TryCreateBlockedResult(repeatKey, out result);
            if (!executionBlocked && services._toolInvocationService is not null)
            {
                var invocation = new PuddingCode.Runtime.ToolInvocationRequest
                {
                    WorkspaceId = turn.Request.WorkspaceId ?? string.Empty,
                    SessionId = turn.Request.SessionId,
                    AgentInstanceId = turn.Instance.AgentInstanceId,
                    ConfigurationAgentInstanceId =
                        turn.Request.ConfigurationAgentInstanceId ?? turn.Instance.AgentInstanceId,
                    WorkingDirectory = turn.Request.WorkingDirectory,
                    AgentTemplateId = turn.Request.AgentTemplateId,
                    InboundMessageId = turn.Request.MessageId,
                    ToolCallId = tc.Id,
                    ToolName = tc.Name,
                    ArgumentsJson = toolArgsJson,
                    CapabilityPolicy = turn.EffectiveCapability,
                    DiscoverableToolIds = turn.FrozenTools.DiscoverableToolIds,
                    Trace = turn.StreamTrace,
                    ExecutionIdentity = turn.Request.ExecutionIdentity,
                    ExecutionDeadlineUtc = turn.Request.ExecutionDeadlineUtc,
                    DelegationDepth = turn.Request.DelegationDepth,
                    MaxDelegationDepth = turn.Request.MaxDelegationDepth,
                    AllowSubDelegation = turn.Request.AllowSubDelegation,
                    RoleInPlan = turn.Request.RoleInPlan,
                    UsageBudget = turn.UsageBudgetTracker.CreateRemainingBudget(),
                    ExecutionResources = turn.UsageBudgetTracker.Resources,
                    ActiveTask = turn.Request.ActiveTask,
                    CallerLlmSnapshot = turn.Request.CallerLlmSnapshot,
                };
                var toolResult = turn.Ptc is null
                    ? await services._toolInvocationService.InvokeAsync(invocation, turn.Ct)
                    : await turn.Ptc.InvokeAsync(invocation, turn.FailedToolCallTracker, turn.PtcRepeats!,
                        services._guardrails.MaxSameToolRepeat, turn.Ct);
                result = new SkillResult
                {
                    Success = toolResult.Success,
                    Output = toolResult.Output ?? "",
                    Error = toolResult.Error,
                    Status = toolResult.Status,
                    ExitCode = toolResult.ExitCode ?? (toolResult.Success ? 0 : 1),
                    ContentParts = toolResult.ToolContentParts,
                };
                delegatedUsage = toolResult.DelegatedUsage;
            }
            else if (!executionBlocked)
            {
                // ADR-027 legacy fallback for tests only (SkillRuntime streaming)
                result = await services._skillRuntime.InvokeAsync(
                    tc.Name,
                    new SkillInvokeRequest
                    {
                        AgentInstanceId = turn.Instance.AgentInstanceId,
                        WorkspaceId = turn.Request.WorkspaceId ?? string.Empty,
                        SessionId = turn.Request.SessionId,
                        Input = TurnToolProtocol.ExtractInputFromJson(toolArgsJson),
                        Parameters = TurnToolProtocol.ExtractParametersFromJson(toolArgsJson),
                    },
                    turn.EffectiveCapability,
                    turn.Ct);
            }
            if (!executionBlocked)
                result = turn.FailedToolCallTracker.Observe(repeatKey, result);
            toolSw.Stop();
            turn.TurnTimings.RegisterToolCall(toolSw.ElapsedMilliseconds);
            turn.LoopCtx.Audit?.Tool(tc.Name, toolArgsJson, result, executionBlocked);

            // 流式路径必须与 Buffered 路径产出同一份工具活动流：
            // tool_stats 读的是 runtime_activity 的 tool_runner，而本方法此前只写 telemetry 指标不写活动。
            // 2026-11-26 实测后果：主会话累计 72181 条 agent_execution / 47142 条 llm_gateway，
            // tool_runner 全表非子代理行为 0 条 —— 工具诊断对主循环完全失明，且会把「窗口内没有」
            // 渲染成「工具不存在」。
            var streamToolArgsHash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? "");
            if (result.Success)
            {
                await services.Telemetry.RecordActivityAsync(
                    turn.StreamTrace,
                    component: RuntimeActivityComponents.ToolRunner,
                    operation: "execute_tool",
                    status: RuntimeActivityStatuses.Succeeded,
                    toolStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: toolSw.ElapsedMilliseconds,
                    summary: $"Tool '{tc.Name}' executed successfully.",
                    metadata: new Dictionary<string, string>
                    {
                        ["tool_name"] = tc.Name,
                        ["tool_args_hash"] = streamToolArgsHash,
                        ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                        ["tool_duration_ms"] = toolSw.ElapsedMilliseconds.ToString(),
                        ["tool_output_length"] = (result.Output?.Length ?? 0).ToString(),
                        ["session_id"] = turn.Request.SessionId,
                    },
                    error: null,
                    ct: CancellationToken.None);
            }
            else
            {
                await services.Telemetry.RecordActivityAsync(
                    turn.StreamTrace,
                    component: RuntimeActivityComponents.ToolRunner,
                    operation: "execute_tool",
                    status: RuntimeActivityStatuses.Failed,
                    toolStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: toolSw.ElapsedMilliseconds,
                    summary: $"Tool '{tc.Name}' execution failed.",
                    metadata: new Dictionary<string, string>
                    {
                        ["tool_name"] = tc.Name,
                        ["tool_args_hash"] = streamToolArgsHash,
                        ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                        ["tool_duration_ms"] = toolSw.ElapsedMilliseconds.ToString(),
                        ["error_code"] = "tool_failed",
                        ["error_message"] = AgentTurnOrchestrator.Truncate(result.Error ?? "", 500),
                        ["session_id"] = turn.Request.SessionId,
                    },
                    error: new Exception(result.Error),
                    ct: CancellationToken.None);
            }

            await services.Telemetry.RecordToolMetricAsync(
                turn.StreamTrace,
                tc.Name,
                tc.Id,
                turn.Instance.AgentInstanceId,
                turn.Request.SessionId,
                turn.Round,
                turn.TotalToolCalls + 1,
                toolStartedAt,
                toolSw.ElapsedMilliseconds,
                result.Success
                    ? RuntimeActivityStatuses.Succeeded
                    : RuntimeActivityStatuses.Failed,
                toolArgsJson,
                safeToolArgs,
                result,
                error: null,
                ct: CancellationToken.None);

            turn.HasExecutedAnyTool = true;
            turn.TotalToolCalls = turn.Ptc?.Used ?? (turn.TotalToolCalls + 1);
            // 工具曝光预算的 LRU 依据：实际执行过的工具优先保留在下一轮可见集。
            services._sessionManager.TouchToolUsage(turn.Request.SessionId, tc.Name);
            turn.ToolFacts.Observe(
                tc.Name,
                result.Success,
                result.Output,
                result.Error);
            turn.LastToolResult = result.Success
                ? $"已完成: {(result.Output?.Length > 0 ? AgentTurnOrchestrator.Truncate(result.Output!, 200) : "(空输出)")}"
                : $"执行失败: {(result.Error?.Length > 0 ? AgentTurnOrchestrator.Truncate(result.Error!, 200) : "(未知错误)")}";
            services.Telemetry.ReportMeaningfulProgress(
                turn.Request,
                $"tool.completed:{tc.Name}",
                $"{tc.Name}\u001f{toolArgsJson}\u001f{result.Output}\u001f{result.Error}");

            var toolResultFrame = ServerSentEventFrame.Json(SseEventTypes.ToolResult, new
            {
                name = tc.Name,
                toolCallId = tc.Id,
                status = result.Status,
                exitCode = result.ExitCode,
                output = result.Output,
                error = result.Error,
                presentation = turn.StreamOutput.ProjectPresentation(tc.Name, tc.ArgumentsJson, result.Output),
            });
            await turn.StreamOutput.AppendAsync(toolResultFrame);
            yield return toolResultFrame;

            // The fuse has already cancelled ct. Report the failure before any more
            // token-dependent work and never project it as a successful assistant reply.
            if (services._runtimeControl?.GetStatus(turn.Request.SessionId).Session?.State == SessionState.Faulted)
            {
                var paused = ServerSentEventFrame.Json(SseEventTypes.Error, new
                {
                    errorCode = TerminalErrorCodes.ExecutionStalled,
                    message = RuntimeControlDecision.SessionFaulted.Message
                });
                await turn.StreamOutput.AppendAsync(paused);
                yield return paused;
                turn.Action = TurnRoundAction.Abort;
                yield break;
            }

            _ = services._eventBus?.EmitAsync(new StreamingEvent
            {
                Type = StreamingEventTypes.AgentToolResult,
                Data = new { name = tc.Name, toolCallId = tc.Id, status = result.Status, exitCode = result.ExitCode, output = result.Output, error = result.Error }
            }, turn.Ct);

            SearchToolsTelemetry.RecordToolCalled(turn.Request.SessionId, tc.Name, services._logger);
            var newlyLoadedToolCount = ToolExposurePlanner.RegisterSearchResult(
                tc.Name,
                result.Success,
                result.Output,
                turn.LoadedToolIds,
                turn.AllLlmTools,
                out var newlyLoadedToolIds,
                out var unavailableToolIds);
            if (newlyLoadedToolCount == 0 && unavailableToolIds.Count > 0)
            {
                // 目录里有、可曝光集里没有：不静默。这条日志是「加载了却看不见」的唯一线索。
                services._logger.LogWarning(
                    "[AgentExec:ToolDiscovery] Search matched but not exposable session={Session} unavailable={Unavailable} availableCount={AvailableCount}",
                    turn.Request.SessionId,
                    string.Join(",", unavailableToolIds),
                    turn.AllLlmTools.Count);
            }
            if (newlyLoadedToolCount > 0)
            {
                var promotion = services.ToolCatalog.CommitToolPromotion(turn.Request.SessionId, turn.FrozenTools,
                    turn.LoadedToolIds, turn.LlmTools, newlyLoadedToolIds);
                // C01-B AC6：轮边界提交 —— 曝光集合变化或一次性排序策略 epoch 都要求下一轮重建形状。
                turn.ToolSpecChangedForNextRound |= promotion.IsExposureEpochChange;
                services._logger.LogInformation(
                    "[AgentExec:ToolDiscovery] Stream loaded {AddedCount} and promoted {PromotedCount} tool definition(s) for next LLM round session={Session} visibleToolCount={VisibleToolCount} exposureRevision={ExposureRevision} changeReason={ChangeReason} loadedTools={LoadedTools}",
                    newlyLoadedToolCount,
                    promotion.PromotedToolCount,
                    turn.Request.SessionId,
                    turn.LlmTools.Count,
                    promotion.ExposureRevision,
                    promotion.ChangeReason,
                    TurnToolCatalog.SummarizeToolNames(turn.LoadedToolIds));
            }
            var toolDiscoveryStalled = turn.ToolDiscoveryLoopTracker.Observe(tc.Name);

            // ── terminal_execute 兼容入口：立即转为后台 terminal job ──
            if (tc.Name is "terminal_execute" && result.Success)
            {
                var pid = (result.Output ?? string.Empty).Trim();
                var finalInfo = services._terminalManager.ListProcesses(turn.Request.SessionId)
                    .FirstOrDefault(p => p.ProcessId == pid);
                var snapshot = await services._terminalManager.ReadOutputAsync(
                    pid,
                    offset: 0,
                    maxLines: 40,
                    maxChars: 4_000,
                    turn.Ct);
                yield return ServerSentEventFrame.Json(SseEventTypes.Terminal,
                    new
                    {
                        pid,
                        type = "background",
                        exitCode = finalInfo?.ExitCode,
                        status = finalInfo?.Status.ToString(),
                        nextOffset = snapshot?.NextOffset,
                    });

                // 工具结果追加到历史：只携带后台 job 摘要，后续由模型用 terminal_wait 轮询。
                var terminalPayload = TurnToolProtocol.BuildTerminalExecuteToolPayload(
                    pid,
                    finalInfo,
                    snapshot is null ? string.Empty : string.Join(Environment.NewLine, snapshot.Lines),
                    snapshot?.NextOffset ?? 0);
                var boundedTerminalPayload = await ToolResultContextPolicy.MaterializeAsync(
                    terminalPayload,
                    turn.Request.WorkingDirectory,
                    turn.Request.SessionId,
                    tc.Name,
                    tc.Id,
                    services._logger,
                    turn.Ct, turn.LoopCtx.Audit);
                toolRoundMessages.Add(new ChatMessage(ChatRole.Tool, boundedTerminalPayload, ToolCallId: tc.Id));
                turn.LoopCtx.CostFeedback?.RecordTool(toolRoundMessages[^1], toolSw.Elapsed, delegatedUsage);
                services._runtimeControl?.MarkSessionRunning(turn.Request.SessionId);
                continue;
            }

            // 工具结果追加到历史（非 terminal 工具）
            result = await services.ToolProtocol.FireToolResultTransformersAsync(turn.LoopCtx, turn.Round, tc.Name, toolArgsJson, result, turn.Ct);
            var toolPayloadRaw = result.Success
                ? $"✅ Tool '{tc.Name}' succeeded (exit={result.ExitCode}):\n{result.Output}"
                : services.ToolFailures.BuildToolFailurePayload(tc.Name, result, turn.Request.SessionId, isPermissionError:
                    result.Error?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true ||
                    result.Error?.Contains("not allowed", StringComparison.OrdinalIgnoreCase) == true ||
                    result.Error?.Contains("rejected", StringComparison.OrdinalIgnoreCase) == true);
            var toolPayload = await ToolResultContextPolicy.MaterializeAsync(
                toolPayloadRaw,
                turn.Request.WorkingDirectory,
                turn.Request.SessionId,
                tc.Name,
                tc.Id,
                services._logger,
                turn.Ct, turn.LoopCtx.Audit);
            toolRoundMessages.Add(new ChatMessage(ChatRole.Tool, toolPayload, ToolCallId: tc.Id,
                ContentParts: result.ContentParts));
            turn.LoopCtx.CostFeedback?.RecordTool(toolRoundMessages[^1], toolSw.Elapsed, delegatedUsage);
            if (delegatedUsage is not null)
            {
                var delegatedBudget = turn.UsageBudgetTracker.RecordDelegatedUsage(delegatedUsage);
                turn.LoopCtx.Audit?.Guard("usage_budget", delegatedBudget.ShouldStop);
                if (delegatedBudget.ShouldStop)
                {
                    turn.TerminalStreamStatus = "budget_exhausted";
                    turn.Reply = delegatedBudget.Message ?? "WorkUnit usage budget exhausted by delegated execution.";
                    stopAfterTool = true;
                    services._logger.LogWarning(
                        "[AgentExec:WorkUnitBudget] Stopped after delegated execution session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cacheHit={CacheHitTokens} cost={Cost}",
                        turn.Request.SessionId,
                        turn.Round + 1,
                        delegatedBudget.ErrorCode,
                        delegatedBudget.InputTokens,
                        delegatedBudget.OutputTokens,
                        delegatedBudget.CacheHitTokens,
                        delegatedBudget.Cost);
                    var delegatedBudgetFrame = ServerSentEventFrame.Json(
                        SseEventTypes.Error,
                        new
                        {
                            code = delegatedBudget.ErrorCode,
                            message = turn.Reply,
                            status = turn.TerminalStreamStatus,
                        });
                    await turn.StreamOutput.AppendAsync(delegatedBudgetFrame);
                    yield return delegatedBudgetFrame;
                    break;
                }
            }
            turn.LoopCtx.Audit?.Guard("tool_discovery", toolDiscoveryStalled);
            if (toolDiscoveryStalled)
            {
                turn.FaultedByFuse = true;
                turn.FaultSummary = TurnToolCatalog.BuildToolDiscoveryStalledMessage(
                    turn.ToolDiscoveryLoopTracker.ConsecutiveCalls);
                turn.Reply = turn.FaultSummary;
                turn.TerminalStreamStatus = "failed";
                stopAfterTool = true;
                services._logger.LogError(
                    "[AgentExec:ToolDiscovery] {Error} session={Session} round={Round}",
                    turn.FaultSummary,
                    turn.Request.SessionId,
                    turn.Round + 1);
                var stalledFrame = ServerSentEventFrame.Json(
                    SseEventTypes.Error,
                    new
                    {
                        code = TerminalErrorCodes.ExecutionStalled,
                        message = turn.FaultSummary,
                        status = turn.TerminalStreamStatus,
                    });
                await turn.StreamOutput.AppendAsync(stalledFrame);
                yield return stalledFrame;
                break;
            }
            services._runtimeControl?.MarkSessionRunning(turn.Request.SessionId);
        }
        if (stopAfterTool)
        {
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }

        // Commit the tool protocol round only after every advertised
        // tool call has a matching result. Frames may already have been
        // emitted, but incomplete provider history is never published.
        turn.History.AddRange(toolRoundMessages);
        turn.Recovery?.Committed(assistantToolCalls);
        if (turn.Ptc?.StopMessage is { } stopMessage)
        {
            turn.TerminalStreamStatus = "failed";
            turn.Reply = stopMessage;
            var stopped = ServerSentEventFrame.Json(SseEventTypes.Error, new { message = turn.Reply });
            await turn.StreamOutput.AppendAsync(stopped);
            yield return stopped;
            turn.Action = TurnRoundAction.Stop;
            yield break;
        }
        // 下一轮 LLM 调用，模型可根据工具结果继续生成
    }
}
