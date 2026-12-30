using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

internal static class BufferedHistory
{
    internal static async Task RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        if (turn.History.Count == 0)
        {
            var ctxAssembleStartedAt = DateTimeOffset.UtcNow;
            var ctxAssembleSw = System.Diagnostics.Stopwatch.StartNew();
            string systemPromptText;
            try
            {
                if (services._contextAssemblyService is not null)
                {
                    var facadeResult = await services._contextAssemblyService.AssembleAsync(new PuddingCode.Runtime.ContextAssemblyRequest
                    {
                        WorkspaceId = turn.Request.WorkspaceId ?? string.Empty,
                        WorkingDirectory = turn.Request.WorkingDirectory,
                        SessionId = turn.Request.SessionId,
                        AgentInstanceId = turn.Instance.AgentInstanceId,
                        ConfigurationAgentInstanceId = turn.Request.ConfigurationAgentInstanceId,
                        AgentTemplateId = turn.Request.AgentTemplateId,
                        UserMessage = turn.Request.MessageText,
                        LlmProfileId = turn.Request.LlmConfig?.ModelId ?? "default",
                        MaxContextTokens = 8192,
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
                        TraceId = turn.Request.ExecutionIdentity?.TraceId,
                        LoadedToolIds = turn.ExposedToolIds,
                        ToolCatalog = turn.FrozenTools.RuntimeTools,
                        Capability = turn.EffectiveCapability,
                    }, turn.Ct);
                    systemPromptText = facadeResult.Messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Content ?? string.Empty;
                    turn.UserContextPrefix = facadeResult.UserContextPrefix;
                }
                else
                {
                    var pipelineResult = await services._contextPipeline.AssembleAsync(new ContextRequest
                    {
                        Template = turn.Template,
                        WorkspaceId = turn.Request.WorkspaceId ?? string.Empty,
                        WorkingDirectory = turn.Request.WorkingDirectory,
                        SessionId = turn.Request.SessionId,
                        LoadedToolIds = turn.ExposedToolIds,
                        ToolCatalog = turn.FrozenTools.RuntimeTools,
                        AgentTemplateId = turn.Request.AgentTemplateId,
                        UserMessage = turn.Request.MessageText,
                        Capability = turn.EffectiveCapability,
                        AgentInstanceId = turn.Instance.AgentInstanceId,
                        ConfigurationAgentInstanceId = turn.Request.ConfigurationAgentInstanceId,
                        ForStreaming = false,
                        IsFirstMessage = true,
                        SessionHistory = Array.Empty<ChatMessage>(),
                        Trace = turn.ExecTrace,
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
                    systemPromptText = pipelineResult.SystemPrompt;
                    turn.UserContextPrefix = pipelineResult.UserContextPrefix;
                    turn.TurnTimings.ContextStagesMs = pipelineResult.StageDurationsMs;
                }
                ctxAssembleSw.Stop();
                turn.TurnTimings.ContextAssembleMs = ctxAssembleSw.ElapsedMilliseconds;
                await services.Telemetry.RecordActivityAsync(
                    turn.ExecTrace,
                    component: RuntimeActivityComponents.ContextPipeline,
                    operation: "assemble_context",
                    status: RuntimeActivityStatuses.Succeeded,
                    ctxAssembleStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: ctxAssembleSw.ElapsedMilliseconds,
                    summary: "Context pipeline assembled system prompt.",
                    metadata: new Dictionary<string, string>
                    {
                        ["agent_template_id"] = turn.Request.AgentTemplateId,
                        ["session_id"] = turn.Request.SessionId,
                        ["is_first_message"] = "true",
                        ["estimated_bytes"] = (systemPromptText?.Length ?? 0).ToString(),
                    },
                    error: null,
                    ct: CancellationToken.None);

                // 子代理上下文装配完毕事件（ADR-021）
                await services.SubAgentRuns.TryEmitContextAssembledAsync(turn.SubAgentRunId, turn.Request, CancellationToken.None);
            }
            catch (Exception ex)
            {
                ctxAssembleSw.Stop();
                await services.Telemetry.RecordActivityAsync(
                    turn.ExecTrace,
                    component: RuntimeActivityComponents.ContextPipeline,
                    operation: "assemble_context",
                    status: RuntimeActivityStatuses.Failed,
                    ctxAssembleStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: ctxAssembleSw.ElapsedMilliseconds,
                    summary: "Context pipeline assembly failed.",
                    metadata: new Dictionary<string, string>
                    {
                        ["agent_template_id"] = turn.Request.AgentTemplateId,
                        ["session_id"] = turn.Request.SessionId,
                        ["is_first_message"] = "true",
                    },
                    error: ex,
                    ct: CancellationToken.None);
                throw;
            }
            turn.History.Add(new ChatMessage(ChatRole.System, systemPromptText));
            if (turn.Request.IsResumedSubAgentRun)
            {
                // A resumed child normally still has its in-memory history because SessionId is stable.
                // If process restart or history expiry cleared it, rehydrate the persisted conversation
                // before adding the new continuation task. The freshly assembled system prompt remains first.
                var persistedHistory = new List<ChatMessage>();
                var hydration = await services._contextManager.TryHydrateStreamHistoryFromDbAsync(
                    turn.Request.SessionId,
                    persistedHistory,
                                        turn.Request.LlmConfig?.MaxInputTokens
                        ?? turn.Template.Runtime?.MaxContextTokens
                        ?? 8192,
                    turn.Ct,
                    query: turn.Request.MessageText,
                    currentMessageId: turn.Request.MessageId,
                    currentTurnId: turn.Request.ExecutionIdentity?.TurnId);
                if (hydration.ReplacedHistory && persistedHistory.Count > 0)
                {
                    turn.History.AddRange(persistedHistory.Where(message => message.Role != ChatRole.System));
                    turn.RehydratedFromDbThisDispatch = true;
                    services._logger.LogInformation(
                        "[AgentExec:SubAgent] Rehydrated {Count} persisted messages for resumed child session={Session}",
                        persistedHistory.Count,
                        turn.Request.SessionId);
                }
            }
        }
        else if (turn.Template.Memory?.EnableSessionMemory == true
              || turn.Template.Memory?.EnableWorkspaceMemory == true)
        {
            if (turn.History[0].Role == ChatRole.System)
            {
                var ctxReAssembleStartedAt = DateTimeOffset.UtcNow;
                var ctxReAssembleSw = System.Diagnostics.Stopwatch.StartNew();
                ContextAssemblyResult systemPrompt;
                try
                {
                    systemPrompt = await services._contextPipeline.AssembleAsync(new ContextRequest
                    {
                        Template = turn.Template,
                        WorkspaceId = turn.Request.WorkspaceId ?? string.Empty,
                        WorkingDirectory = turn.Request.WorkingDirectory,
                        SessionId = turn.Request.SessionId,
                        LoadedToolIds = turn.ExposedToolIds,
                        ToolCatalog = turn.FrozenTools.RuntimeTools,
                        AgentTemplateId = turn.Request.AgentTemplateId,
                        UserMessage = turn.Request.MessageText,
                        Capability = turn.EffectiveCapability,
                        AgentInstanceId = turn.Instance.AgentInstanceId,
                        ConfigurationAgentInstanceId = turn.Request.ConfigurationAgentInstanceId,
                        ForStreaming = false,
                        IsFirstMessage = false,
                        SessionHistory = turn.History.Where(m => m.Role != ChatRole.System).ToList(),
                        Trace = turn.ExecTrace,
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
                    ctxReAssembleSw.Stop();
                    turn.TurnTimings.ContextAssembleMs = ctxReAssembleSw.ElapsedMilliseconds;
                    turn.TurnTimings.ContextStagesMs = systemPrompt.StageDurationsMs;
                    await services.Telemetry.RecordActivityAsync(
                        turn.ExecTrace,
                        component: RuntimeActivityComponents.ContextPipeline,
                        operation: "assemble_context",
                        status: RuntimeActivityStatuses.Succeeded,
                        ctxReAssembleStartedAt,
                        endedAt: DateTimeOffset.UtcNow,
                        durationMs: ctxReAssembleSw.ElapsedMilliseconds,
                        summary: "Context pipeline re-assembled with memory.",
                        metadata: new Dictionary<string, string>
                        {
                            ["agent_template_id"] = turn.Request.AgentTemplateId,
                            ["session_id"] = turn.Request.SessionId,
                            ["is_first_message"] = "false",
                            ["estimated_bytes"] = (systemPrompt.SystemPrompt?.Length ?? 0).ToString(),
                        },
                        error: null,
                        ct: CancellationToken.None);

                // 子代理上下文重新装配完毕事件（ADR-021）
                await services.SubAgentRuns.TryEmitContextAssembledAsync(turn.SubAgentRunId, turn.Request, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    ctxReAssembleSw.Stop();
                    await services.Telemetry.RecordActivityAsync(
                        turn.ExecTrace,
                        component: RuntimeActivityComponents.ContextPipeline,
                        operation: "assemble_context",
                        status: RuntimeActivityStatuses.Failed,
                        ctxReAssembleStartedAt,
                        endedAt: DateTimeOffset.UtcNow,
                        durationMs: ctxReAssembleSw.ElapsedMilliseconds,
                        summary: "Context pipeline re-assembly failed.",
                        metadata: new Dictionary<string, string>
                        {
                            ["agent_template_id"] = turn.Request.AgentTemplateId,
                            ["session_id"] = turn.Request.SessionId,
                            ["is_first_message"] = "false",
                        },
                        error: ex,
                        ct: CancellationToken.None);
                    throw;
                }
                // Same-epoch bytes stay frozen. A real stable-header change is committed once
                // as an explicit prefix epoch; volatile recall/inbound data remains in User tail.
                var systemPromptUpdate = TurnInput.EnsureFrozenSystemPrompt(
                    turn.History,
                    systemPrompt.SystemPrompt ?? string.Empty);
                turn.SystemPromptEpochChanged = systemPromptUpdate == SystemPromptUpdateKind.Replaced;
                if (turn.SystemPromptEpochChanged)
                {
                    services._logger.LogWarning(
                        "[AgentExec:Prefix] Started explicit system-prompt epoch session={Session}",
                        turn.Request.SessionId);
                }
                turn.UserContextPrefix = systemPrompt.UserContextPrefix;
            }
        }
        else if (turn.Ptc is not { Hybrid: false } && turn.FrozenTools.MainAgent)
        {
            // 未启用记忆时也要传播本次授权变化，不为此重新调用记忆管线。
            var catalog = MainAgentToolBriefs.Build(
                turn.FrozenTools.RuntimeTools.Select(t => (t.Name, t.ShortDescription, t.CatalogPath)), turn.ExposedToolIds);
            turn.UserContextPrefix = ContextPipeline.BuildCatalogUpdate(turn.History, catalog, "L9-TOOL-CATALOG");
        }
    }
}
