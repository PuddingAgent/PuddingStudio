using PuddingCode.Models;
using PuddingCode.Observability;

namespace PuddingRuntime.Services;

internal static class StreamingHistory
{
    internal static async Task RunAsync(AgentTurnOrchestrator services, StreamingTurnState turn)
    {
        try
        {
            turn.FrozenTools = services.ToolCatalog.BuildFrozenToolManifest(turn.EffectiveCapability, turn.Template, turn.CatalogRequest, turn.LoadedToolIds, turn.Ptc);
            turn.AllLlmTools = turn.FrozenTools.AllLlmTools;
            turn.LlmTools = PuddingCode.Platform.ContextUsageSnapshotStore.CreateTurnToolList(turn.FrozenTools.VisibleTools);
            turn.RuntimeMergedToolCount = turn.FrozenTools.RuntimeMergedToolNames.Count;
            // 上下文装配的「Available Tools / Deferred tools」必须与本次 schema 投递面同口径
            //（ADR-081）：用有界可见集而不是全量 loaded 集，否则会出现「提示有、schema 无」。
            turn.ExposedToolIds = turn.LlmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var terminalToolNames = turn.LlmTools
                .Where(t => t.Name.StartsWith("terminal_", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Name)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var terminalToolSummary = TurnToolCatalog.SummarizeToolNames(terminalToolNames);
            var exposesTerminalExecute = terminalToolNames.Any(
                name => name.Equals("terminal_execute", StringComparison.OrdinalIgnoreCase));
            services._logger.LogInformation(
                "[AgentExec:Tools] Terminal tool visibility session={Session} agent={Agent} template={Template} terminalToolCount={TerminalToolCount} exposesTerminalExecute={ExposesTerminalExecute} terminalTools={TerminalTools}",
                turn.Request.SessionId,
                turn.Instance.AgentInstanceId,
                turn.Request.AgentTemplateId,
                terminalToolNames.Length,
                exposesTerminalExecute,
                terminalToolSummary);

            services._logger.LogDebug(
                "[AgentExec:Tools] Prepared streaming LLM tools (frozen at dispatch) session={Session} agent={Agent} template={Template} requestToolCount={RequestToolCount} runtimeToolCount={RuntimeToolCount} filteredRequestToolCount={FilteredRequestToolCount} runtimeMergedToolCount={RuntimeMergedToolCount} availableToolCount={AvailableToolCount} finalToolCount={FinalToolCount} deferredLoading={DeferredLoading} deferredToolCount={DeferredToolCount} requestTools={RequestTools} runtimeTools={RuntimeTools} mergedTools={MergedTools} finalTools={FinalTools}",
                turn.Request.SessionId,
                turn.Instance.AgentInstanceId,
                turn.Request.AgentTemplateId,
                turn.Request.ToolDefinitions?.Count ?? 0,
                turn.FrozenTools.RuntimeTools.Count,
                turn.Request.ToolDefinitions is { Count: > 0 } ? turn.AllLlmTools.Count - turn.RuntimeMergedToolCount : 0,
                turn.RuntimeMergedToolCount,
                turn.FrozenTools.ExposurePlan.AvailableToolCount,
                turn.LlmTools.Count,
                turn.FrozenTools.ExposurePlan.DeferredLoadingEnabled,
                turn.FrozenTools.ExposurePlan.DeferredToolCount,
                TurnToolCatalog.SummarizeToolDefinitions(turn.Request.ToolDefinitions),
                TurnToolCatalog.SummarizeToolDefinitions(turn.FrozenTools.RuntimeTools),
                TurnToolCatalog.SummarizeToolNames(turn.FrozenTools.RuntimeMergedToolNames),
                TurnToolCatalog.SummarizeToolDefinitions(turn.LlmTools));

            turn.ToolBuildSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.tools.build",
                status: RuntimeActivityStatuses.Succeeded,
                turn.ToolBuildStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: turn.ToolBuildSw.ElapsedMilliseconds,
                summary: "Built LLM tool definitions for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["available_tool_count"] = turn.FrozenTools.DiscoverableToolIds.Count.ToString(),
                    ["request_tool_count"] = (turn.Request.ToolDefinitions?.Count ?? 0).ToString(),
                    ["runtime_merged_tool_count"] = turn.RuntimeMergedToolCount.ToString(),
                    ["llm_tool_count"] = turn.LlmTools.Count.ToString(),
                    ["visible_schema_bytes"] = turn.FrozenTools.ExposurePlan.VisibleToolBytes.ToString(),
                    ["evicted_tool_count"] = turn.FrozenTools.ExposurePlan.EvictedToolCount.ToString(),
                    ["terminal_tool_count"] = terminalToolNames.Length.ToString(),
                    ["terminal_tools"] = terminalToolSummary,
                    ["exposes_terminal_execute"] = exposesTerminalExecute.ToString(),
                },
                error: null,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            turn.ToolBuildSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.tools.build",
                status: RuntimeActivityStatuses.Failed,
                turn.ToolBuildStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: turn.ToolBuildSw.ElapsedMilliseconds,
                summary: "Failed to build LLM tool definitions for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["request_tool_count"] = (turn.Request.ToolDefinitions?.Count ?? 0).ToString(),
                    ["capability_type"] = turn.EffectiveCapability?.GetType().Name ?? "",
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }

        turn.PerfContextSw = System.Diagnostics.Stopwatch.StartNew();
        var perfContextStartedAt = DateTimeOffset.UtcNow;
        ContextAssemblyResult streamingSystemPrompt;
        try
        {
            streamingSystemPrompt = await services._contextPipeline.AssembleAsync(new ContextRequest
            {
                Template = turn.Template,
                WorkspaceId = turn.Request.WorkspaceId ?? string.Empty,
                WorkingDirectory = turn.Request.WorkingDirectory,
                SessionId = turn.Request.SessionId,
                // 有界可见集与本次 schema 投递面同口径：Deferred 名单 = catalog − visible。
                LoadedToolIds = turn.ExposedToolIds,
                ToolCatalog = turn.FrozenTools.RuntimeTools,
                AgentTemplateId = turn.Request.AgentTemplateId,
                UserMessage = turn.Request.MessageText,
                Capability = turn.EffectiveCapability,
                AgentInstanceId = turn.Instance.AgentInstanceId,
                ConfigurationAgentInstanceId = turn.Request.ConfigurationAgentInstanceId,
                ForStreaming = true,
                IsFirstMessage = turn.History.Count == 0,
                SessionHistory = turn.History.Where(m => m.Role != ChatRole.System).ToList(),
                Trace = turn.StreamTrace,
                TaskPlanId = turn.Request.TaskPlanId,
                TaskNodeId = turn.Request.TaskNodeId,
                ParentTaskNodeId = turn.Request.ParentTaskNodeId,
                DelegationDepth = turn.Request.DelegationDepth,
                MaxDelegationDepth = turn.Request.MaxDelegationDepth,
                RoleInPlan = turn.Request.RoleInPlan,
                AllowSubDelegation = turn.Request.AllowSubDelegation,
                AllowAgentCreation = turn.Request.AllowAgentCreation,
                AssignedObjective = turn.Request.AssignedObjective,
                ExpectedOutputContract = turn.Request.ExpectedOutputContract,
                InboundSourceKind = turn.Request.Origin?.FromKind,
                InboundSourceId = turn.Request.Origin?.FromId,
                                        InboundSourceName = turn.Request.Origin?.FromDisplayName,
                        ParentContextSnapshot = turn.Request.ParentContextSnapshot,
            }, turn.Ct);
            turn.PerfContextSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.ContextPipeline,
                operation: "agent.context.assemble",
                status: RuntimeActivityStatuses.Succeeded,
                perfContextStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: turn.PerfContextSw.ElapsedMilliseconds,
                summary: "Streaming context assembled before LLM preparation.",
                metadata: new Dictionary<string, string>
                {
                    ["agent_template_id"] = turn.Request.AgentTemplateId,
                    ["history_count"] = turn.History.Count.ToString(),
                    ["prompt_chars"] = streamingSystemPrompt.SystemPrompt.Length.ToString(),
                    ["for_streaming"] = "true",
                },
                error: null,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            turn.PerfContextSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.ContextPipeline,
                operation: "agent.context.assemble",
                status: RuntimeActivityStatuses.Failed,
                perfContextStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: turn.PerfContextSw.ElapsedMilliseconds,
                summary: "Streaming context assembly failed.",
                metadata: new Dictionary<string, string>
                {
                    ["agent_template_id"] = turn.Request.AgentTemplateId,
                    ["history_count"] = turn.History.Count.ToString(),
                    ["for_streaming"] = "true",
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }
        services._logger.LogInformation(
            "[AgentExec:Perf] Context assembled session={Session} elapsed={Ms}ms promptLen={Len}",
            turn.Request.SessionId, turn.PerfContextSw.ElapsedMilliseconds, streamingSystemPrompt.SystemPrompt.Length);
        turn.TurnTimings.ContextAssembleMs = turn.PerfContextSw.ElapsedMilliseconds;
        turn.TurnTimings.ContextStagesMs = streamingSystemPrompt.StageDurationsMs;
        // 按实测定位上下文准备开销：只记录最慢的几层，避免日志被全量表淹没。
        turn.SlowestContextStages = streamingSystemPrompt.StageDurationsMs is { Count: > 0 } stageMap
            ? string.Join(",", stageMap.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key}={kv.Value}ms"))
            : "(none)";

        // 子代理上下文装配完毕事件（ADR-021）
        await services.SubAgentRuns.TryEmitContextAssembledAsync(turn.StreamSubAgentRunId, turn.Request, CancellationToken.None);

        var systemPromptUpdate = TurnInput.EnsureFrozenSystemPrompt(
            turn.History,
            streamingSystemPrompt.SystemPrompt);
        turn.SystemPromptEpochChanged = systemPromptUpdate == SystemPromptUpdateKind.Replaced;
        if (turn.SystemPromptEpochChanged)
        {
            services._logger.LogWarning(
                "[AgentExec:Prefix] Started explicit system-prompt epoch session={Session}",
                turn.Request.SessionId);
        }

        turn.History.Add(TurnInput.BuildCurrentUserChatMessage(turn.Request, streamingSystemPrompt.UserContextPrefix));

        var llmConfigStartedAt = DateTimeOffset.UtcNow;
        var llmConfigSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            turn.EffectiveLlmConfig = await services.ModelSettings.ResolveLlmConfigAsync(turn.Request.LlmConfig, turn.Ct);
            turn.EffectiveLlmConfig = TurnModelSettings.ApplyTurnModelSettings(turn.Request, turn.Template, turn.EffectiveLlmConfig);
            llmConfigSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.llm_config.resolve",
                status: RuntimeActivityStatuses.Succeeded,
                llmConfigStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: llmConfigSw.ElapsedMilliseconds,
                summary: "Resolved effective LLM configuration for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["model_id"] = turn.EffectiveLlmConfig?.ModelId ?? "",
                    ["endpoint_host"] = TurnStreamDiagnostics.SafeHost(turn.EffectiveLlmConfig?.Endpoint),
                    ["has_key_vault_id"] = (!string.IsNullOrWhiteSpace(turn.EffectiveLlmConfig?.KeyVaultId)).ToString(),
                    ["has_api_key"] = (!string.IsNullOrWhiteSpace(turn.EffectiveLlmConfig?.ApiKey)).ToString(),
                    ["reasoning_effort"] = turn.EffectiveLlmConfig?.ReasoningEffort ?? "",
                },
                error: null,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            llmConfigSw.Stop();
            await services.Telemetry.RecordActivityAsync(
                turn.StreamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.llm_config.resolve",
                status: RuntimeActivityStatuses.Failed,
                llmConfigStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: llmConfigSw.ElapsedMilliseconds,
                summary: "Failed to resolve effective LLM configuration for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["request_model_id"] = turn.Request.LlmConfig?.ModelId ?? "",
                    ["request_endpoint_host"] = TurnStreamDiagnostics.SafeHost(turn.Request.LlmConfig?.Endpoint),
                    ["template_reasoning_effort"] = turn.Template.ReasoningEffort ?? "",
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }

        turn.TurnTimings.LlmConfigResolveMs = llmConfigSw.ElapsedMilliseconds;
    }
}
