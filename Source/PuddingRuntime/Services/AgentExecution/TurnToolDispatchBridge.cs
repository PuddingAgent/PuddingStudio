using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.SubAgents;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

internal static class TurnToolDispatchBridge
{
    internal static async Task<TurnRoundAction> RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        // 优先走 function-call 闭环：Assistant(tool_calls) -> Tool(result) -> 下一轮
        if (turn.LlmResp.ToolCalls is { Count: > 0 })
        {
            var toolRoundMessages = new List<ChatMessage>
            {
                new(
                    ChatRole.Assistant,
                    turn.RawText,
                    ToolCalls: turn.LlmResp.ToolCalls,
                    ReasoningContent: turn.LlmResp.ReasoningContent,
                    ContinuationState: turn.LlmResp.ContinuationState),
            };

            turn.NoProgressCount = 0;
            foreach (var call in turn.LlmResp.ToolCalls)
            {
                turn.LoopCtx.Audit?.Guard("max_tool_calls", turn.TotalToolCalls >= turn.MaxToolCallsTotal);
                if (turn.TotalToolCalls >= turn.MaxToolCallsTotal)
                {
                    if (turn.SubAgentBudget is not null)
                    {
                        // 工具调用硬上限已用尽：与轮次/时间耗尽语义统一，进入收尾宽限窗口
                        // （可续跑 BudgetExhausted），而不是直接 Failed。阻止本次及剩余工具执行；
                        // 下一轮循环边界处 SubAgentBudgetLifecycle 会以 cause="tools" 注入收尾提示。
                        services._logger.LogWarning(
                            "[AgentExec] MaxToolCallsTotal={Max} reached session={Session} entering cleanup grace",
                            turn.MaxToolCallsTotal, turn.Request.SessionId);
                        toolRoundMessages.Add(new ChatMessage(
                            ChatRole.Tool,
                            $"[SYSTEM] 工具调用预算已用尽（{turn.MaxToolCallsTotal} 次）。" +
                            "系统已进入收尾宽限窗口，本工具及后续工具调用将不再执行。" +
                            "请立即停止扩展任务、保存可恢复现场，并输出阶段性报告（SUMMARY、CHANGES、EVIDENCE、RISKS、BLOCKERS）。",
                            ToolCallId: call.Id));
                        break;
                    }

                    services._logger.LogWarning(
                        "[AgentExec] MaxToolCallsTotal={Max} reached session={Session}",
                        turn.MaxToolCallsTotal, turn.Request.SessionId);
                    turn.ExecutionError ??= $"Maximum tool calls reached ({turn.MaxToolCallsTotal}) before a final response.";
                    turn.StopReason = AgentLoopStopReason.MaxRoundsReached;
                    turn.ExecState = AgentExecutionState.Failed;
                    break;
                }

                var toolArgsJson = ToolArgumentPolicy.ForDispatch(call.ArgumentsJson);
                var compatibility = HarnessToolCompatibilityAdapter.Normalize(call.Name, toolArgsJson);
                var canonicalCall = call with
                {
                    Name = compatibility.ToolName,
                    ArgumentsJson = compatibility.ArgumentsJson,
                };
                toolArgsJson = canonicalCall.ArgumentsJson;
                var safeToolArgs = await services._keyVaultService.StripAsync(toolArgsJson, turn.Ct);

                var repeatKey = $"{canonicalCall.Name}|{toolArgsJson}";
                turn.ToolRepeatMap.TryGetValue(repeatKey, out var repeatCount);
                turn.LoopCtx.Audit?.Guard("same_tool_repeat", repeatCount >= services._guardrails.MaxSameToolRepeat);
                if (repeatCount >= services._guardrails.MaxSameToolRepeat)
                {
                    toolRoundMessages.Add(new ChatMessage(ChatRole.Tool,
                        $"Tool '{canonicalCall.Name}' blocked: repeated identical arguments {repeatCount} times.",
                        ToolCallId: call.Id));
                    continue;
                }
                turn.ToolRepeatMap[repeatKey] = repeatCount + 1;

                if (turn.Ptc is null) turn.TotalToolCalls++;
                await services.FireHooksAsync(h => h.OnToolCallAsync(turn.LoopCtx, turn.Round, canonicalCall.Name, safeToolArgs, turn.Ct));
                services.Telemetry.ReportLiveness(turn.Request, $"tool.started:{canonicalCall.Name}");
                var subAgentToolSw = System.Diagnostics.Stopwatch.StartNew();
                turn.LoopCtx.Audit?.BeginTool(canonicalCall.Name);
                var subAgentToolArgsHash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? "");
                await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.tool.started", new
                {
                    sub_agent_id = turn.Request.SessionId,
                    round = turn.Round + 1,
                    tool_call_id = call.Id,
                    tool_name = canonicalCall.Name,
                    args_hash = subAgentToolArgsHash,
                    arguments_preview = AgentTurnOrchestrator.Truncate(safeToolArgs, 1024),
                    arguments_truncated = safeToolArgs.Length > 1024,
                    tool_call_index = turn.TotalToolCalls,
                });

                // 统一 Tool 执行服务已经按 CapabilityPolicy 做模板授权门控。
                // 仅 legacy fallback 保留旧的用户确认占位逻辑，避免非流式路径绕过新工具注册表。
                var skill = services._skillRuntime.TryGetSkill(canonicalCall.Name);
                SkillResult skillResult;
                TokenUsageDto? delegatedUsage = null;
                var delegatedBudgetShouldStop = false;
                string? delegatedBudgetMessage = null;
                var executionBlocked = TurnToolAccess.DenyGuestToolCall(
                        turn.Request.Origin,
                        canonicalCall.Name,
                        out skillResult,
                        turn.Request.ConfigurationAgentInstanceId ?? turn.Instance.AgentInstanceId)
                    || turn.FailedToolCallTracker.TryCreateBlockedResult(repeatKey, out skillResult);
                if (!executionBlocked
                    && services._toolInvocationService is null
                    && skill is not null
                    && !await services.ToolAccess.CheckToolPermissionAsync(skill, turn.Request.SessionId, turn.Ct))
                {
                    skillResult = new SkillResult
                    {
                        Success = false,
                        Output = "",
                        Error = $"Tool '{canonicalCall.Name}' requires user confirmation (High permission). Execution denied.",
                        ExitCode = 1,
                    };
                }
                else if (!executionBlocked)
                {
                    var toolStartedAt = DateTimeOffset.UtcNow;
                    var toolSw = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        if (services._toolInvocationService is not null)
                        {
                            var invocation = new PuddingCode.Runtime.ToolInvocationRequest
                            {
                                WorkspaceId = turn.Request.WorkspaceId,
                                SessionId = turn.Request.SessionId,
                                AgentInstanceId = turn.Instance.AgentInstanceId,
                                ConfigurationAgentInstanceId =
                                    turn.Request.ConfigurationAgentInstanceId ?? turn.Instance.AgentInstanceId,
                                WorkingDirectory = turn.Request.WorkingDirectory,
                                AgentTemplateId = turn.Request.AgentTemplateId,
                                InboundMessageId = turn.Request.MessageId,
                                ToolCallId = call.Id,
                                ToolName = canonicalCall.Name,
                                ArgumentsJson = toolArgsJson,
                                CapabilityPolicy = turn.EffectiveCapability,
                                DiscoverableToolIds = turn.FrozenTools.DiscoverableToolIds,
                                Trace = turn.ExecTrace,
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
                                : await turn.Ptc.InvokeAsync(invocation, turn.FailedToolCallTracker, turn.ToolRepeatMap,
                                    services._guardrails.MaxSameToolRepeat, turn.Ct);
                            if (turn.Ptc is not null) turn.TotalToolCalls = turn.Ptc.Used;
                            skillResult = new SkillResult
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
                        else
                        {
                            // ADR-027 legacy fallback for tests only (SkillRuntime)
                            skillResult = await services._skillRuntime.InvokeAsync(
                                canonicalCall.Name,
                                new SkillInvokeRequest
                                {
                                    AgentInstanceId = turn.Instance.AgentInstanceId,
                                    WorkspaceId = turn.Request.WorkspaceId,
                                    SessionId = turn.Request.SessionId,
                                    Input = TurnToolProtocol.ExtractInputFromJson(toolArgsJson),
                                    Parameters = TurnToolProtocol.ExtractParametersFromJson(toolArgsJson),
                                },
                                turn.EffectiveCapability,
                                turn.Ct);
                        }
                        toolSw.Stop();
                        var toolArgsHash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? "");
                        if (skillResult.Success)
                        {
                            await services.Telemetry.RecordActivityAsync(
                                turn.ExecTrace,
                                component: RuntimeActivityComponents.ToolRunner,
                                operation: "execute_tool",
                                status: RuntimeActivityStatuses.Succeeded,
                                toolStartedAt,
                                endedAt: DateTimeOffset.UtcNow,
                                durationMs: toolSw.ElapsedMilliseconds,
                                summary: $"Tool '{canonicalCall.Name}' executed successfully.",
                                metadata: new Dictionary<string, string>
                                {
                                    ["tool_name"] = canonicalCall.Name,
                                    ["tool_args_hash"] = toolArgsHash,
                                    ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                                    ["tool_duration_ms"] = toolSw.ElapsedMilliseconds.ToString(),
                                    ["tool_output_length"] = (skillResult.Output?.Length ?? 0).ToString(),
                                    ["session_id"] = turn.Request.SessionId,
                                },
                                error: null,
                                ct: CancellationToken.None);
                            await services.Telemetry.RecordToolMetricAsync(
                                turn.ExecTrace,
                                canonicalCall.Name,
                                call.Id,
                                turn.Instance.AgentInstanceId,
                                turn.Request.SessionId,
                                turn.Round,
                                turn.TotalToolCalls,
                                toolStartedAt,
                                toolSw.ElapsedMilliseconds,
                                RuntimeActivityStatuses.Succeeded,
                                toolArgsJson,
                                safeToolArgs,
                                skillResult,
                                error: null,
                                ct: CancellationToken.None);
                        }
                        else
                        {
                            await services.Telemetry.RecordActivityAsync(
                                turn.ExecTrace,
                                component: RuntimeActivityComponents.ToolRunner,
                                operation: "execute_tool",
                                status: RuntimeActivityStatuses.Failed,
                                toolStartedAt,
                                endedAt: DateTimeOffset.UtcNow,
                                durationMs: toolSw.ElapsedMilliseconds,
                                summary: $"Tool '{canonicalCall.Name}' execution failed.",
                                metadata: new Dictionary<string, string>
                                {
                                    ["tool_name"] = canonicalCall.Name,
                                    ["tool_args_hash"] = toolArgsHash,
                                    ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                                    ["tool_duration_ms"] = toolSw.ElapsedMilliseconds.ToString(),
                                    ["error_code"] = "tool_failed",
                                    ["error_message"] = AgentTurnOrchestrator.Truncate(skillResult.Error ?? "", 500),
                                    ["session_id"] = turn.Request.SessionId,
                                },
                                error: new Exception(skillResult.Error),
                                ct: CancellationToken.None);
                            await services.Telemetry.RecordToolMetricAsync(
                                turn.ExecTrace,
                                canonicalCall.Name,
                                call.Id,
                                turn.Instance.AgentInstanceId,
                                turn.Request.SessionId,
                                turn.Round,
                                turn.TotalToolCalls,
                                toolStartedAt,
                                toolSw.ElapsedMilliseconds,
                                RuntimeActivityStatuses.Failed,
                                toolArgsJson,
                                safeToolArgs,
                                skillResult,
                                error: null,
                                ct: CancellationToken.None);
                        }
                        services._logger.LogInformation(
                            "[AgentExec:ToolAudit] Tool={ToolName} Success={Success} DurationMs={DurationMs} ArgsHash={ArgsHash} OutputLen={OutputLen} Session={SessionId}",
                            canonicalCall.Name, skillResult.Success, toolSw.ElapsedMilliseconds, toolArgsHash,
                            skillResult.Output?.Length ?? 0, turn.Request.SessionId);
                    }
                    catch (Exception ex)
                    {
                        toolSw.Stop();
                        var toolArgsHash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? "");
                        await services.Telemetry.RecordActivityAsync(
                            turn.ExecTrace,
                            component: RuntimeActivityComponents.ToolRunner,
                            operation: "execute_tool",
                            status: RuntimeActivityStatuses.Failed,
                            toolStartedAt,
                            endedAt: DateTimeOffset.UtcNow,
                            durationMs: toolSw.ElapsedMilliseconds,
                            summary: $"Tool '{canonicalCall.Name}' threw exception.",
                            metadata: new Dictionary<string, string>
                            {
                                ["tool_name"] = canonicalCall.Name,
                                ["tool_args_hash"] = toolArgsHash,
                                ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                                ["tool_duration_ms"] = toolSw.ElapsedMilliseconds.ToString(),
                                ["error_code"] = ex.GetType().Name,
                                ["error_message"] = TurnToolFailures.BuildToolExceptionDetail(ex, 500),
                                ["session_id"] = turn.Request.SessionId,
                            },
                            error: ex,
                            ct: CancellationToken.None);
                        await services.Telemetry.RecordToolMetricAsync(
                            turn.ExecTrace,
                            canonicalCall.Name,
                            call.Id,
                            turn.Instance.AgentInstanceId,
                            turn.Request.SessionId,
                            turn.Round,
                            turn.TotalToolCalls,
                            toolStartedAt,
                            toolSw.ElapsedMilliseconds,
                            RuntimeActivityStatuses.Failed,
                            toolArgsJson,
                            safeToolArgs,
                            result: null,
                            error: ex,
                            ct: CancellationToken.None);
                        services._logger.LogError(ex,
                            "[AgentExec:ToolAudit] Tool={ToolName} Exception DurationMs={DurationMs} ArgsHash={ArgsHash} Session={SessionId}",
                            canonicalCall.Name, toolSw.ElapsedMilliseconds, toolArgsHash, turn.Request.SessionId);
                        turn.ToolFacts.Observe(
                            canonicalCall.Name,
                            success: false,
                            output: null,
                            error: TurnToolFailures.BuildExceptionError(ex));
                        subAgentToolSw.Stop();
                        await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.tool.failed", new
                        {
                            sub_agent_id = turn.Request.SessionId,
                            round = turn.Round + 1,
                            tool_call_id = call.Id,
                            tool_name = canonicalCall.Name,
                            success = false,
                            duration_ms = subAgentToolSw.ElapsedMilliseconds,
                            args_hash = subAgentToolArgsHash,
                            output_length = 0,
                            error = TurnToolFailures.BuildToolExceptionDetail(ex, 500),
                            tool_call_index = turn.TotalToolCalls,
                        });
                        if (services._subAgentRunStore is not null && turn.SubAgentRunId is not null)
                        {
                            await services._subAgentRunStore.AppendToolAuditAsync(
                                turn.SubAgentRunId,
                                new SubAgentToolAuditEntry
                                {
                                    ToolCallId = call.Id,
                                    ToolName = canonicalCall.Name,
                                    ArgsHash = subAgentToolArgsHash,
                                    Success = false,
                                    DurationMs = subAgentToolSw.ElapsedMilliseconds,
                                    OutputLength = 0,
                                    ErrorMessage = TurnToolFailures.BuildToolExceptionDetail(ex, 500),
                                },
                                CancellationToken.None);
                        }
                        throw;
                    }
                }
                if (!executionBlocked)
                    skillResult = turn.FailedToolCallTracker.Observe(repeatKey, skillResult);
                else
                    await services.Telemetry.RecordToolMetricAsync(
                        turn.ExecTrace,
                        canonicalCall.Name,
                        call.Id,
                        turn.Instance.AgentInstanceId,
                        turn.Request.SessionId,
                        turn.Round,
                        turn.TotalToolCalls,
                        DateTimeOffset.UtcNow,
                        0,
                        RuntimeActivityStatuses.Failed,
                        toolArgsJson,
                        safeToolArgs,
                        skillResult,
                        error: null,
                        ct: CancellationToken.None);

                if (delegatedUsage is not null)
                {
                    var delegatedBudget = turn.UsageBudgetTracker.RecordDelegatedUsage(delegatedUsage);
                    delegatedBudgetShouldStop = delegatedBudget.ShouldStop;
                    delegatedBudgetMessage = delegatedBudget.Message;
                }

                turn.ToolFacts.Observe(
                    canonicalCall.Name,
                    skillResult.Success,
                    skillResult.Output,
                    skillResult.Error);
                // 工具曝光预算的 LRU 依据：实际执行过的工具优先保留在下一轮可见集。
                services._sessionManager.TouchToolUsage(turn.Request.SessionId, canonicalCall.Name);
                subAgentToolSw.Stop();
                turn.TurnTimings.RegisterToolCall(subAgentToolSw.ElapsedMilliseconds);
                turn.LoopCtx.Audit?.Tool(canonicalCall.Name, toolArgsJson, skillResult, executionBlocked);
                var safeSubAgentToolOutput = string.IsNullOrEmpty(skillResult.Output)
                    ? skillResult.Output ?? ""
                    : await services._keyVaultService.StripAsync(skillResult.Output, turn.Ct);
                var safeToolError = string.IsNullOrWhiteSpace(skillResult.Error)
                    ? skillResult.Error
                    : await services._keyVaultService.StripAsync(skillResult.Error, turn.Ct);
                services.Telemetry.ReportMeaningfulProgress(
                    turn.Request,
                    $"tool.completed:{canonicalCall.Name}",
                    $"{canonicalCall.Name}\u001f{safeToolArgs}\u001f{safeSubAgentToolOutput}\u001f{safeToolError}");

                await services.SubAgentRuns.TryAppendSubAgentEventAsync(
                    turn.SubAgentRunId,
                    skillResult.Success
                        ? "subagent.tool.completed"
                        : "subagent.tool.failed",
                    new
                    {
                        sub_agent_id = turn.Request.SessionId,
                        round = turn.Round + 1,
                        tool_call_id = call.Id,
                        tool_name = canonicalCall.Name,
                        success = skillResult.Success,
                        duration_ms = subAgentToolSw.ElapsedMilliseconds,
                        args_hash = subAgentToolArgsHash,
                        output_length = skillResult.Output?.Length ?? 0,
                        output_preview = AgentTurnOrchestrator.Truncate(safeSubAgentToolOutput, 2048),
                        output_truncated = safeSubAgentToolOutput.Length > 2048,
                        error = string.IsNullOrWhiteSpace(safeToolError)
                            ? null
                            : AgentTurnOrchestrator.Truncate(safeToolError, 500),
                        tool_call_index = turn.TotalToolCalls,
                    });
                if (services._subAgentRunStore is not null && turn.SubAgentRunId is not null)
                {
                    await services._subAgentRunStore.AppendToolAuditAsync(
                        turn.SubAgentRunId,
                        new SubAgentToolAuditEntry
                        {
                            ToolCallId = call.Id,
                            ToolName = canonicalCall.Name,
                            ArgsHash = subAgentToolArgsHash,
                            Success = skillResult.Success,
                            DurationMs = subAgentToolSw.ElapsedMilliseconds,
                            OutputLength = skillResult.Output?.Length ?? 0,
                            ErrorMessage = string.IsNullOrWhiteSpace(safeToolError)
                                ? null
                                : AgentTurnOrchestrator.Truncate(safeToolError, 500),
                        },
                        CancellationToken.None);
                }

                await services.FireHooksAsync(h => h.OnToolResultAsync(turn.LoopCtx, turn.Round, canonicalCall.Name, skillResult, turn.Ct));
                // 变换链：Hook 可以改写结果（如追加用法提示）。只在此处生效，不改核心或工具实现。
                skillResult = await services.ToolProtocol.FireToolResultTransformersAsync(turn.LoopCtx, turn.Round, canonicalCall.Name, safeToolArgs, skillResult, turn.Ct);

                SearchToolsTelemetry.RecordToolCalled(turn.Request.SessionId, canonicalCall.Name, services._logger);
                var newlyLoadedToolCount = ToolExposurePlanner.RegisterSearchResult(
                    canonicalCall.Name,
                    skillResult.Success,
                    skillResult.Output,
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
                        "[AgentExec:ToolDiscovery] Loaded {AddedCount} and promoted {PromotedCount} tool definition(s) for next LLM round session={Session} visibleToolCount={VisibleToolCount} exposureRevision={ExposureRevision} changeReason={ChangeReason} loadedTools={LoadedTools}",
                        newlyLoadedToolCount,
                        promotion.PromotedToolCount,
                        turn.Request.SessionId,
                        turn.LlmTools.Count,
                        promotion.ExposureRevision,
                        promotion.ChangeReason,
                        TurnToolCatalog.SummarizeToolNames(turn.LoadedToolIds));
                }
                var toolDiscoveryStalled = turn.ToolDiscoveryLoopTracker.Observe(canonicalCall.Name);

                var toolPayloadRaw = skillResult.Success
                    ? $"✅ Tool '{canonicalCall.Name}' succeeded (exit={skillResult.ExitCode}):\n{skillResult.Output}"
                    : services.ToolFailures.BuildToolFailurePayload(canonicalCall.Name, skillResult, turn.Request.SessionId, isPermissionError:
                        skillResult.Error?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true ||
                        skillResult.Error?.Contains("not allowed", StringComparison.OrdinalIgnoreCase) == true ||
                        skillResult.Error?.Contains("rejected", StringComparison.OrdinalIgnoreCase) == true);
                var toolPayload = await ToolResultContextPolicy.MaterializeAsync(
                    toolPayloadRaw,
                    turn.Request.WorkingDirectory,
                    turn.Request.SessionId,
                    canonicalCall.Name,
                    call.Id,
                    services._logger,
                    turn.Ct, turn.LoopCtx.Audit);

                toolRoundMessages.Add(new ChatMessage(ChatRole.Tool, toolPayload, ToolCallId: call.Id,
                    ContentParts: skillResult.ContentParts));
                turn.LoopCtx.CostFeedback?.RecordTool(toolRoundMessages[^1], subAgentToolSw.Elapsed, delegatedUsage);

                services._journal.Record(turn.Request.SessionId, new TurnRecord
                {
                    Round = turn.Round,
                    StartedAt = turn.TurnStart,
                    CompletedAt = DateTimeOffset.UtcNow,
                    Status = "CONTINUE",
                    MessageSummary = AgentTurnOrchestrator.Truncate(turn.RawText, 512),
                    ToolName = canonicalCall.Name,
                    ToolArgs = safeToolArgs,
                    ToolSuccess = skillResult.Success,
                    ToolError = safeToolError,
                });
                turn.LoopCtx.Audit?.Guard("usage_budget", delegatedBudgetShouldStop);
                if (delegatedBudgetShouldStop)
                {
                    turn.ExecutionError = delegatedBudgetMessage
                        ?? "WorkUnit usage budget exhausted by delegated execution.";
                    turn.FinalMessage = turn.ExecutionError;
                    turn.StopReason = AgentLoopStopReason.BudgetExhausted;
                    turn.ExecState = AgentExecutionState.BudgetExhausted;
                    turn.SubAgentTerminalStatus = "budget_exhausted";
                    services._logger.LogWarning(
                        "[AgentExec:WorkUnitBudget] Stopped buffered execution after delegated tool session={Session} round={Round} input={InputTokens} output={OutputTokens}",
                        turn.Request.SessionId,
                        turn.Round + 1,
                        delegatedUsage?.PromptTokens,
                        delegatedUsage?.CompletionTokens);
                    break;
                }
                turn.LoopCtx.Audit?.Guard("tool_discovery", toolDiscoveryStalled);
                if (toolDiscoveryStalled)
                {
                    turn.ExecutionError = TurnToolCatalog.BuildToolDiscoveryStalledMessage(
                        turn.ToolDiscoveryLoopTracker.ConsecutiveCalls);
                    turn.FinalMessage = turn.ExecutionError;
                    turn.StopReason = AgentLoopStopReason.Failed;
                    turn.ExecState = AgentExecutionState.Failed;
                    turn.SubAgentTerminalStatus = "failed";
                    services._logger.LogError(
                        "[AgentExec:ToolDiscovery] {Error} session={Session} round={Round}",
                        turn.ExecutionError,
                        turn.Request.SessionId,
                        turn.Round + 1);
                    await services.SubAgentRuns.TryAppendSubAgentEventAsync(
                        turn.SubAgentRunId,
                        "subagent.tool_discovery.stalled",
                        new
                        {
                            sub_agent_id = turn.Request.SessionId,
                            round = turn.Round + 1,
                            consecutive_search_tools = turn.ToolDiscoveryLoopTracker.ConsecutiveCalls,
                            visible_tool_count = turn.LlmTools.Count,
                            loaded_tool_count = turn.LoadedToolIds.Count,
                        });
                    break;
                }
            }

            if (turn.ExecState != AgentExecutionState.Running)
                return TurnRoundAction.Stop;

            // History is a provider protocol document. Publish the
            // assistant tool-call batch and all matching results as one
            // atomic unit so cancellation/guardrail failures cannot
            // expose a half-written round to the next execution.
            turn.History.AddRange(toolRoundMessages);
            if (turn.Ptc?.StopMessage is { } stopMessage)
            {
                turn.ExecState = AgentExecutionState.Failed;
                turn.StopReason = AgentLoopStopReason.Failed;
                turn.ExecutionError = turn.FinalMessage = stopMessage;
                return TurnRoundAction.Stop;
            }
            await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.round.completed", new
            {
                sub_agent_id = turn.Request.SessionId,
                round = turn.Round + 1,
                status = "continue",
                tool_calls = turn.TotalToolCalls,
            });
            turn.ProgressReportState = await services.ProgressReports.TryPlanSubAgentProgressReportAsync(
                turn.SubAgentRunId, turn.Request.SessionId, turn.Round + 1, turn.TotalToolCalls, turn.ProgressReportState);
            return TurnRoundAction.Retry;
        }

        return TurnRoundAction.Next;
    }
}
