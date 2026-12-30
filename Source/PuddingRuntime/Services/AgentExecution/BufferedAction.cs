using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.SubAgents;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

internal static class BufferedAction
{
    internal static async Task<TurnRoundAction> RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        // ── CONTINUE：执行工具调用（可选）────────────────────────
        string? toolName    = turn.LoopResp.Tool?.Name;
        string? toolArgs    = null;
        bool?   toolSuccess = null;
        string? toolError   = null;

        if (!string.IsNullOrEmpty(toolName))
        {
            if (turn.Ptc is not null)
            {
                turn.ExecState = AgentExecutionState.Failed;
                turn.StopReason = AgentLoopStopReason.Failed;
                turn.ExecutionError = turn.FinalMessage = PtcTurn.InvalidCall;
                return TurnRoundAction.Stop;
            }
            turn.NoProgressCount = 0; // 有工具调用，重置无进展计数
            // 检查点 C：总工具调用次数上限
            turn.LoopCtx.Audit?.Guard("max_tool_calls", turn.TotalToolCalls >= turn.MaxToolCallsTotal);
            if (turn.TotalToolCalls >= turn.MaxToolCallsTotal)
            {
                if (turn.SubAgentBudget is not null)
                {
                    // 工具调用硬上限已用尽：与轮次/时间耗尽语义统一，进入收尾宽限窗口
                    // （可续跑 BudgetExhausted），而不是直接 Failed。阻止本次工具执行；
                    // 下一轮循环边界处 SubAgentBudgetLifecycle 会以 cause="tools" 注入收尾提示。
                    services._logger.LogWarning(
                        "[AgentExec] MaxToolCallsTotal={Max} reached session={Session} entering cleanup grace",
                        turn.MaxToolCallsTotal, turn.Request.SessionId);
                    turn.History.Add(new ChatMessage(ChatRole.User,
                        $"[SYSTEM] 工具调用预算已用尽（{turn.MaxToolCallsTotal} 次）。" +
                        "系统已进入收尾宽限窗口，后续工具调用将不再执行。" +
                        "请立即停止扩展任务、保存可恢复现场，并输出阶段性报告（SUMMARY、CHANGES、EVIDENCE、RISKS、BLOCKERS）。"));
                    services._journal.Record(turn.Request.SessionId, new TurnRecord
                    {
                        Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                        Status = "CONTINUE", MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
                        ToolName = toolName, ToolArgs = toolArgs,
                        ToolSuccess = false, ToolError = "MaxToolCallsTotal reached (cleanup grace)",
                    });
                    return TurnRoundAction.Retry;
                }

                services._logger.LogWarning(
                    "[AgentExec] MaxToolCallsTotal={Max} reached session={Session}",
                    turn.MaxToolCallsTotal, turn.Request.SessionId);
                turn.ExecutionError ??= $"Maximum tool calls reached ({turn.MaxToolCallsTotal}) before a final response.";
                await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, turn.Ct));
                turn.StopReason = AgentLoopStopReason.MaxRoundsReached;
                turn.ExecState  = AgentExecutionState.Failed;
                return TurnRoundAction.Stop;
            }

            var argsJson = turn.LoopResp.Tool!.Args?.GetRawText() ?? "{}";
            var toolArgsJson = ToolArgumentPolicy.ForDispatch(argsJson);
            var compatibility = HarnessToolCompatibilityAdapter.Normalize(toolName, toolArgsJson);
            toolName = compatibility.ToolName;
            toolArgsJson = compatibility.ArgumentsJson;
            toolArgs = await services._keyVaultService.StripAsync(toolArgsJson, turn.Ct);

            // 检查点 D：相同工具相同参数重复次数
            var repeatKey = $"{toolName}|{toolArgsJson}";
            turn.ToolRepeatMap.TryGetValue(repeatKey, out var repeatCount);
            turn.LoopCtx.Audit?.Guard("same_tool_repeat", repeatCount >= services._guardrails.MaxSameToolRepeat);
            if (repeatCount >= services._guardrails.MaxSameToolRepeat)
            {
                services._logger.LogWarning(
                    "[AgentExec] Tool={Tool} repeated {Count}x session={Session}",
                    toolName, repeatCount, turn.Request.SessionId);
                turn.History.Add(new ChatMessage(ChatRole.User,
                    $"[SYSTEM] Tool '{toolName}' has been called with identical arguments {repeatCount} times. " +
                    "This approach is not progressing. Try a different approach, or output status=FAILED if unable to proceed."));
                services._journal.Record(turn.Request.SessionId, new TurnRecord
                {
                    Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                    Status = "CONTINUE", MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
                    ToolName = toolName, ToolArgs = toolArgs,
                    ToolSuccess = false, ToolError = "MaxSameToolRepeat reached",
                });
                return TurnRoundAction.Retry; // 给 LLM 机会换策略，不计入轮次工具调用
            }
            turn.ToolRepeatMap[repeatKey] = repeatCount + 1;

            await services.FireHooksAsync(h => h.OnToolCallAsync(turn.LoopCtx, turn.Round, toolName, toolArgs, turn.Ct));
            services.Telemetry.ReportLiveness(turn.Request, $"tool.started:{toolName}");
            turn.TotalToolCalls++;
            // 单工具（loopResp.Tool）分支与批量分支（llmResp.ToolCalls）是两条独立执行块；
            // 这里补上与批量分支等价的观测事件，否则走这条分支的 run 在事件流里看不到任何工具。
            await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.tool.started", new
            {
                sub_agent_id = turn.Request.SessionId,
                round = turn.Round + 1,
                // 同上：单工具分支无 provider 侧调用 id，靠 tool_call_index 配对。
                tool_call_id = (string?)null,
                tool_name = toolName,
                args_hash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? ""),
                arguments_preview = AgentTurnOrchestrator.Truncate(toolArgs ?? "", 1024),
                arguments_truncated = (toolArgs?.Length ?? 0) > 1024,
                tool_call_index = turn.TotalToolCalls,
            });

            // 检查点 E：工具执行前再次检查取消
            turn.Ct.ThrowIfCancellationRequested();

            services._logger.LogInformation(
                "[AgentExec] ToolCall tool={Tool} round={Round} agent={Agent}",
                toolName, turn.Round + 1, turn.Instance.AgentInstanceId);

            var toolStartedAt2 = DateTimeOffset.UtcNow;
            var toolSw2 = System.Diagnostics.Stopwatch.StartNew();
            turn.LoopCtx.Audit?.BeginTool(toolName);
            SkillResult skillResult;
            TokenUsageDto? delegatedUsage = null;
            try
            {
                var executionBlocked = TurnToolAccess.DenyGuestToolCall(
                        turn.Request.Origin,
                        toolName,
                        out skillResult,
                        turn.Request.ConfigurationAgentInstanceId ?? turn.Instance.AgentInstanceId)
                    || turn.FailedToolCallTracker.TryCreateBlockedResult(repeatKey, out skillResult);
                if (!executionBlocked && services._toolInvocationService is not null)
                {
                    var toolResult = await services._toolInvocationService.InvokeAsync(new PuddingCode.Runtime.ToolInvocationRequest
                    {
                        WorkspaceId = turn.Request.WorkspaceId,
                        SessionId = turn.Request.SessionId,
                        AgentInstanceId = turn.Instance.AgentInstanceId,
                        ConfigurationAgentInstanceId =
                            turn.Request.ConfigurationAgentInstanceId ?? turn.Instance.AgentInstanceId,
                        WorkingDirectory = turn.Request.WorkingDirectory,
                        AgentTemplateId = turn.Request.AgentTemplateId,
                        InboundMessageId = turn.Request.MessageId,
                        ToolCallId = toolName, // CONTINUE 路径没有独立 toolCallId
                        ToolName = toolName,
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
                    }, turn.Ct);
                    skillResult = new SkillResult
                    {
                        Success = toolResult.Success,
                        Output = toolResult.Output ?? "",
                        Error = toolResult.Error,
                        Status = toolResult.Status,
                        ExitCode = toolResult.ExitCode ?? (toolResult.Success ? 0 : 1),
                    };
                    delegatedUsage = toolResult.DelegatedUsage;
                }
                else if (!executionBlocked)
                {
                    // ADR-027 legacy fallback for tests only (SkillRuntime)
                    skillResult = await services._skillRuntime.InvokeAsync(
                        toolName,
                        new SkillInvokeRequest
                        {
                            AgentInstanceId = turn.Instance.AgentInstanceId,
                            WorkspaceId     = turn.Request.WorkspaceId,
                            SessionId       = turn.Request.SessionId,
                            Input           = TurnToolProtocol.ExtractInputFromJson(toolArgsJson),
                            Parameters      = TurnToolProtocol.ExtractParametersFromJson(toolArgsJson),
                        },
                        turn.EffectiveCapability, turn.Ct);
                }
                if (!executionBlocked)
                    skillResult = turn.FailedToolCallTracker.Observe(repeatKey, skillResult);
                toolSw2.Stop();
                turn.TurnTimings.RegisterToolCall(toolSw2.ElapsedMilliseconds);
                turn.LoopCtx.Audit?.Tool(toolName, toolArgsJson, skillResult, executionBlocked);
                services.Telemetry.ReportMeaningfulProgress(
                    turn.Request,
                    $"tool.completed:{toolName}",
                    $"{toolName}\u001f{toolArgs}\u001f{skillResult.Output}\u001f{skillResult.Error}");
                var toolArgsHash2 = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? "");
                if (skillResult.Success)
                {
                    await services.Telemetry.RecordActivityAsync(
                        turn.ExecTrace,
                        component: RuntimeActivityComponents.ToolRunner,
                        operation: "execute_tool",
                        status: RuntimeActivityStatuses.Succeeded,
                        toolStartedAt2,
                        endedAt: DateTimeOffset.UtcNow,
                        durationMs: toolSw2.ElapsedMilliseconds,
                        summary: $"Tool '{toolName}' executed successfully.",
                        metadata: new Dictionary<string, string>
                        {
                            ["tool_name"] = toolName,
                            ["tool_args_hash"] = toolArgsHash2,
                            ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                            ["tool_duration_ms"] = toolSw2.ElapsedMilliseconds.ToString(),
                            ["tool_output_length"] = (skillResult.Output?.Length ?? 0).ToString(),
                            ["session_id"] = turn.Request.SessionId,
                        },
                        error: null,
                        ct: CancellationToken.None);
                    await services.Telemetry.RecordToolMetricAsync(
                        turn.ExecTrace,
                        toolName,
                        toolName,
                        turn.Instance.AgentInstanceId,
                        turn.Request.SessionId,
                        turn.Round,
                        turn.TotalToolCalls,
                        toolStartedAt2,
                        toolSw2.ElapsedMilliseconds,
                        RuntimeActivityStatuses.Succeeded,
                        toolArgsJson,
                        toolArgs,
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
                        toolStartedAt2,
                        endedAt: DateTimeOffset.UtcNow,
                        durationMs: toolSw2.ElapsedMilliseconds,
                        summary: $"Tool '{toolName}' execution failed.",
                        metadata: new Dictionary<string, string>
                        {
                            ["tool_name"] = toolName,
                            ["tool_args_hash"] = toolArgsHash2,
                            ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                            ["tool_duration_ms"] = toolSw2.ElapsedMilliseconds.ToString(),
                            ["error_code"] = "tool_failed",
                            ["error_message"] = AgentTurnOrchestrator.Truncate(skillResult.Error ?? "", 500),
                            ["session_id"] = turn.Request.SessionId,
                        },
                        error: new Exception(skillResult.Error),
                        ct: CancellationToken.None);
                    await services.Telemetry.RecordToolMetricAsync(
                        turn.ExecTrace,
                        toolName,
                        toolName,
                        turn.Instance.AgentInstanceId,
                        turn.Request.SessionId,
                        turn.Round,
                        turn.TotalToolCalls,
                        toolStartedAt2,
                        toolSw2.ElapsedMilliseconds,
                        RuntimeActivityStatuses.Failed,
                        toolArgsJson,
                        toolArgs,
                        skillResult,
                        error: null,
                        ct: CancellationToken.None);
                }
                services._logger.LogInformation(
                    "[AgentExec:ToolAudit] Tool={ToolName} Success={Success} DurationMs={DurationMs} ArgsHash={ArgsHash} OutputLen={OutputLen} Session={SessionId}",
                    toolName, skillResult.Success, toolSw2.ElapsedMilliseconds, toolArgsHash2,
                    skillResult.Output?.Length ?? 0, turn.Request.SessionId);
            }
            catch (Exception ex)
            {
                toolSw2.Stop();
                var toolArgsHash2 = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? "");
                // 异常也必须留下终态事件：否则事件流里只有 started，
                // 下游会把这次调用当成“仍在进行”。
                await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.tool.failed", new
                {
                    sub_agent_id = turn.Request.SessionId,
                    round = turn.Round + 1,
                    tool_call_id = (string?)null,
                    tool_name = toolName,
                    success = false,
                    duration_ms = toolSw2.ElapsedMilliseconds,
                    args_hash = toolArgsHash2,
                    error = TurnToolFailures.BuildToolExceptionDetail(ex, 500),
                    tool_call_index = turn.TotalToolCalls,
                });
                await services.Telemetry.RecordActivityAsync(
                    turn.ExecTrace,
                    component: RuntimeActivityComponents.ToolRunner,
                    operation: "execute_tool",
                    status: RuntimeActivityStatuses.Failed,
                    toolStartedAt2,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: toolSw2.ElapsedMilliseconds,
                    summary: $"Tool '{toolName}' threw exception.",
                    metadata: new Dictionary<string, string>
                    {
                        ["tool_name"] = toolName,
                        ["tool_args_hash"] = toolArgsHash2,
                        ["tool_args_length"] = (toolArgsJson?.Length ?? 0).ToString(),
                        ["tool_duration_ms"] = toolSw2.ElapsedMilliseconds.ToString(),
                        ["error_code"] = ex.GetType().Name,
                        ["error_message"] = TurnToolFailures.BuildToolExceptionDetail(ex, 500),
                        ["session_id"] = turn.Request.SessionId,
                    },
                    error: ex,
                    ct: CancellationToken.None);
                await services.Telemetry.RecordToolMetricAsync(
                    turn.ExecTrace,
                    toolName,
                    toolName,
                    turn.Instance.AgentInstanceId,
                    turn.Request.SessionId,
                    turn.Round,
                    turn.TotalToolCalls,
                    toolStartedAt2,
                    toolSw2.ElapsedMilliseconds,
                    RuntimeActivityStatuses.Failed,
                    toolArgsJson,
                    toolArgs,
                    result: null,
                    error: ex,
                    ct: CancellationToken.None);
                services._logger.LogError(ex,
                    "[AgentExec:ToolAudit] Tool={ToolName} Exception DurationMs={DurationMs} ArgsHash={ArgsHash} Session={SessionId}",
                    toolName, toolSw2.ElapsedMilliseconds, toolArgsHash2, turn.Request.SessionId);
                turn.ToolFacts.Observe(
                    toolName,
                    success: false,
                    output: null,
                    error: TurnToolFailures.BuildExceptionError(ex));
                throw;
            }

            turn.ToolFacts.Observe(
                toolName,
                skillResult.Success,
                skillResult.Output,
                skillResult.Error);
            // 工具曝光预算的 LRU 依据：实际执行过的工具优先保留在下一轮可见集。
            services._sessionManager.TouchToolUsage(turn.Request.SessionId, toolName);

            toolSuccess = skillResult.Success;
            toolError = skillResult.Error;

            var safeSingleToolOutput = skillResult.Output is null
                ? ""
                : await services._keyVaultService.StripAsync(skillResult.Output, turn.Ct);
            await services.SubAgentRuns.TryAppendSubAgentEventAsync(
                turn.SubAgentRunId,
                skillResult.Success ? "subagent.tool.completed" : "subagent.tool.failed",
                new
                {
                    sub_agent_id = turn.Request.SessionId,
                    round = turn.Round + 1,
                    // 这条分支的 AgentLoopToolCall 只有 Name/Args，没有 provider 侧调用 id；
                    // 显式置 null 而不伪造 id，成对关系靠 tool_call_index（run 内唯一）建立。
                    tool_call_id = (string?)null,
                    tool_name = toolName,
                    success = skillResult.Success,
                    duration_ms = toolSw2.ElapsedMilliseconds,
                    args_hash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? ""),
                    output_length = skillResult.Output?.Length ?? 0,
                    output_preview = AgentTurnOrchestrator.Truncate(safeSingleToolOutput, 2048),
                    output_truncated = safeSingleToolOutput.Length > 2048,
                    error = string.IsNullOrWhiteSpace(skillResult.Error)
                        ? null
                        : AgentTurnOrchestrator.Truncate(skillResult.Error, 500),
                    tool_call_index = turn.TotalToolCalls,
                });

            // 与批量块对齐：单工具分支同样写工具审计，否则这条路径上 tools.jsonl 恒空。
            // AgentLoopToolCall 无 provider 侧 id，用 auto- 前缀的确定性 id，避免被误认为调用方给的 id。
            if (turn.SubAgentRunId is not null && services._subAgentRunStore is not null)
            {
                await services._subAgentRunStore.AppendToolAuditAsync(
                    turn.SubAgentRunId,
                    new SubAgentToolAuditEntry
                    {
                        ToolCallId = $"auto-{turn.TotalToolCalls}",
                        ToolName = toolName,
                        ArgsHash = AgentTurnOrchestrator.ComputeSha256Hash(toolArgsJson ?? ""),
                        Success = skillResult.Success,
                        DurationMs = toolSw2.ElapsedMilliseconds,
                        OutputLength = skillResult.Output?.Length ?? 0,
                        ErrorMessage = string.IsNullOrWhiteSpace(skillResult.Error)
                            ? null
                            : AgentTurnOrchestrator.Truncate(skillResult.Error, 500),
                    },
                    CancellationToken.None);
            }

            await services.FireHooksAsync(h => h.OnToolResultAsync(turn.LoopCtx, turn.Round, toolName, skillResult, turn.Ct));
                // 变换链：Hook 可以改写结果（如追加用法提示）。只在此处生效，不改核心或工具实现。
                skillResult = await services.ToolProtocol.FireToolResultTransformersAsync(turn.LoopCtx, turn.Round, toolName, toolArgs, skillResult, turn.Ct);

            var newlyLoadedToolCount = ToolExposurePlanner.RegisterSearchResult(
                toolName,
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
            var toolDiscoveryStalled = turn.ToolDiscoveryLoopTracker.Observe(toolName);

            var toolMsgRaw = skillResult.Success
                ? $"✅ Tool '{toolName}' succeeded (exit={skillResult.ExitCode}):\n{skillResult.Output}"
                : TurnToolFailures.BuildFailurePayloadWithoutFuse(toolName, skillResult);
            var toolMsg = await ToolResultContextPolicy.MaterializeAsync(
                toolMsgRaw,
                turn.Request.WorkingDirectory,
                turn.Request.SessionId,
                toolName,
                $"legacy-{turn.Round + 1}-{turn.TotalToolCalls}",
                services._logger,
                turn.Ct, turn.LoopCtx.Audit);
            turn.History.Add(new ChatMessage(ChatRole.User, toolMsg));
            turn.LoopCtx.CostFeedback?.RecordTool(turn.History[^1], toolSw2.Elapsed, delegatedUsage);

            if (delegatedUsage is not null)
            {
                var delegatedBudget = turn.UsageBudgetTracker.RecordDelegatedUsage(delegatedUsage);
                turn.LoopCtx.Audit?.Guard("usage_budget", delegatedBudget.ShouldStop);
                if (delegatedBudget.ShouldStop)
                {
                    turn.ExecutionError = delegatedBudget.Message
                        ?? "WorkUnit usage budget exhausted by delegated execution.";
                    turn.FinalMessage = turn.ExecutionError;
                    turn.StopReason = AgentLoopStopReason.BudgetExhausted;
                    turn.ExecState = AgentExecutionState.BudgetExhausted;
                    turn.SubAgentTerminalStatus = "budget_exhausted";
                    services._logger.LogWarning(
                        "[AgentExec:WorkUnitBudget] Stopped buffered execution after delegated tool session={Session} round={Round} input={InputTokens} output={OutputTokens}",
                        turn.Request.SessionId,
                        turn.Round + 1,
                        delegatedUsage.PromptTokens,
                        delegatedUsage.CompletionTokens);
                }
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
            }
        }

        // 无工具调用的 CONTINUE —— 计入无进展计数
        if (string.IsNullOrEmpty(toolName))
        {
            turn.NoProgressCount++;
            turn.LoopCtx.Audit?.Guard("no_progress", turn.NoProgressCount >= services._guardrails.MaxNoProgressRounds);
            if (turn.NoProgressCount >= services._guardrails.MaxNoProgressRounds)
            {
                services._logger.LogWarning(
                    "[AgentExec] NoProgress {Count} rounds session={Session}",
                    turn.NoProgressCount, turn.Request.SessionId);
                turn.History.Add(new ChatMessage(ChatRole.User,
                    $"[SYSTEM] The last {turn.NoProgressCount} rounds produced no tool calls or actionable progress. " +
                    "Either invoke a tool to advance the task, output status=DONE with the delivered result, " +
                    "or output status=FAILED if you are unable to proceed."));
                turn.NoProgressCount = 0;
            }
        }

        services._journal.Record(turn.Request.SessionId, new TurnRecord
        {
            Round          = turn.Round,
            StartedAt      = turn.TurnStart,
            CompletedAt    = DateTimeOffset.UtcNow,
            Status         = "CONTINUE",
            MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
            ToolName       = toolName,
            ToolArgs       = toolArgs,
            ToolSuccess    = toolSuccess,
            ToolError      = toolError,
        });

        if (turn.ExecState != AgentExecutionState.Running)
            return TurnRoundAction.Stop;

        // 最后一轮 CONTINUE → MaxRoundsReached
        if (turn.SubAgentBudget is null && turn.Round == turn.MaxRounds - 1)
        {
            services._logger.LogWarning(
                "[AgentExec] MaxRounds={Max} reached session={Session}",
                services._guardrails.MaxRounds, turn.Request.SessionId);
            turn.ExecutionError ??= $"Maximum agent rounds reached ({turn.MaxRounds}) before a final response.";
            turn.StopReason = AgentLoopStopReason.MaxRoundsReached;
            turn.ExecState  = AgentExecutionState.Failed;
            await services.FireHooksAsync(h => h.OnMaxRoundsReachedAsync(turn.LoopCtx, turn.Ct));
        }

        return TurnRoundAction.Next;
    }
}
