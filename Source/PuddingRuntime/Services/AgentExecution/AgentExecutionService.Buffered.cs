using PuddingCode.Core;
using System.Threading.Channels;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingCode.SubAgents;
using PuddingCode.Tools;
using PuddingMemoryEngine.Data;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Tools;
using PuddingCode.Observability;
using Serilog.Context;

namespace PuddingRuntime.Services;

public sealed partial class AgentExecutionService
{
    /// <summary>
    /// 轮次预算解析（N00 语义）：显式请求的轮次值忠实生效——超限拒绝由上游
    /// SubAgentManager.NormalizeExecutionBudget 按系统护栏完成，本层不做
    /// Math.Min/Math.Max 钳制；未显式请求轮次（0/负数）时回退系统 profile 默认
    /// （AgentLoop:Guardrails.MaxRounds，其默认值派生自契约唯一权威常量
    /// SubAgentExecutionOptions.LargeTaskMaxRounds）。
    /// </summary>
    internal static int ResolveMaxRounds(
        int requestedMaxRounds,
        AgentExecutionGuardrails? guardrails = null)
        => requestedMaxRounds > 0
            ? requestedMaxRounds
            : guardrails is { MaxRounds: > 0 }
                ? guardrails.MaxRounds
                : SubAgentExecutionOptions.LargeTaskMaxRounds;

    /// <summary>
    /// 执行 Agent Loop：
    ///   User Message → LLM → [CompletionPolicy → 工具调用 → LLM] × N → 终止
    /// </summary>
        public async Task<RuntimeDispatchResult> ExecuteAsync(
        RuntimeDispatchRequest request,
        CancellationToken external = default)
    {
        request = BindWorkingDirectory(request);
        // V5：把 Run 启动冻结的路由快照推入异步流，DirectLlmClient 据此单源判定视觉能力/策略。
        using var frozenVisionScope = _frozenVisionContext?.Push(request.CallerLlmSnapshot);
        await using var executionLease = await _sessionExecutionGate.EnterAsync(
            request.SessionId,
            executionSource: "agent_execute",
            external);

        if (_runtimeControl?.CanStartAgent(request.SessionId) is { Allowed: false } denied)
        {
            return new RuntimeDispatchResult
            {
                SessionId = request.SessionId, AgentInstanceId = request.AgentInstanceId ?? "",
                ErrorMessage = denied.Message, ExecutionState = AgentExecutionState.Failed,
                StopReason = AgentLoopStopReason.Failed.ToString(), IsSuccess = false
            };
        }

        _logger.LogInformation(
            "[AgentExec] session={Session} template={Template} msgLen={Len} hasLlmConfig={HasCfg}",
            request.SessionId, request.AgentTemplateId,
            request.MessageText.Length, request.LlmConfig is not null);
        _idleDetector?.RecordUserMessage();
        ReportMeaningfulProgress(request, "run.started", request.MessageText);

        using var logScope = LogContext.PushProperty("SessionId", request.SessionId);

        // 前端给全局模板附加了 "global:" 前缀（用于在 UI 中区分工作区模板），
        // Runtime 侧通过 ResolveBest 统一处理各种模板 ID 格式。
        var template = BuiltInAgentTemplates.ResolveBest(request.AgentTemplateId)
                       ?? BuiltInAgentTemplates.WorkspaceServiceAgent;
        var effectiveCapability = request.CapabilityPolicy ?? template.Capability ?? new CapabilityPolicy();
        var sessionTimeout = ResolveSessionTimeout(template);
        var maxElapsed = ResolveMaxElapsed(request);
        var maxToolCallsTotal = ResolveMaxToolCallsTotal(request.MaxToolCallsTotal, _guardrails);
        var admission = await PtcTurn.OpenAsync(_ptcBridge, _toolInvocationService, _runtimeExecutionConfig,
            _keyVaultService, _sessionManager, request, maxToolCallsTotal, external);
        using var ptc = admission.Turn;
        if (admission.Error is { } admissionError)
        {
            return new RuntimeDispatchResult
            {
                SessionId = request.SessionId, AgentInstanceId = request.AgentInstanceId ?? "",
                ErrorMessage = admissionError, ExecutionState = AgentExecutionState.Failed,
                StopReason = AgentLoopStopReason.Failed.ToString(), IsSuccess = false
            };
        }

        var execTrace = CreateExecutionTrace(request);
        var execStartedAt = DateTimeOffset.UtcNow;
                var maxRoundsForActivity = ResolveMaxRounds(request.MaxRounds, _guardrails);
        await RecordActivityAsync(
            execTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "execute",
            status: RuntimeActivityStatuses.Started,
            execStartedAt,
            endedAt: null,
            durationMs: null,
            summary: "Agent execution started.",
            metadata: new Dictionary<string, string>
            {
                ["agent_template_id"] = request.AgentTemplateId,
                ["session_id"] = request.SessionId,
                ["max_rounds"] = maxRoundsForActivity.ToString(),
            },
            error: null,
            ct: CancellationToken.None);

        _contextManager.CleanupExpiredSessions(request.SessionId);

        // ── 获取/创建 Agent 实例 ──────────────────────────────────────
        var instance = _sessionManager.GetOrCreate(
            request.SessionId,
            request.AgentTemplateId,
            sessionTimeout,
            request.AgentInstanceId);
        _sessionManager.MarkRunning(request.SessionId);
        _contextManager.TouchHistoryAccess(request.SessionId, sessionTimeout);

        // P0-5 步骤 5 / C01-A：跨 1h 超时 / Core 重启后从持久化 Composition 水合工具集合（append-only）。
        // 恢复为 per-session single-flight，且取消随调用方传播（不再用 CancellationToken.None）；
        // 失败以显式状态返回，不阻断执行。
        if (_compositionRecovery is not null)
            await _compositionRecovery.RecoverAsync(request.SessionId, external);

        _runtimeSessionStore.GetOrCreate(
            request.SessionId, instance.AgentInstanceId,
            request.WorkspaceId, request.AgentTemplateId);

        // ── 子代理运行归档（ADR-021）───────────────────────────────
        var subAgentRunId = await TryCreateSubAgentRunAndEmitStartedAsync(
            request, instance.AgentInstanceId, CancellationToken.None);

        // ── 注册并预下载 Skill 包────────────────────────────────────
        var skillPackages = request.SkillPackages ?? [];
        _skillPackageRegistry.Register(instance.AgentInstanceId, skillPackages);
        if (skillPackages.Count > 0)
            await _skillPackageDownloader.EnsureDownloadedAsync(skillPackages);

        // ── 创建与外部令牌联结的执行控制令牌 ─────────────────────────
        var ct = _controlRegistry.CreateLinkedToken(request.SessionId, external);

        // ── 构建对话历史 ─────────────────────────────────────────────
        using var turnTimings = new AgentTurnTimingCollector();
        var history = _contextManager.GetOrCreateHistory(request.SessionId);
        var rehydratedFromDbThisDispatch = false;
        var systemPromptEpochChanged = false;
        string? userContextPrefix = null;

        // ── 入站消息去重：同一 message_id 因 Ack 丢失/重试被重复 dispatch 时，
        //     不再重复进入 LLM 历史、不再重复执行。
        if (!string.IsNullOrWhiteSpace(request.MessageId)
            && !_contextManager.TryMarkMessageDispatched(request.SessionId, request.MessageId))
        {
            _logger.LogInformation(
                "[AgentExec] Duplicate message detected session={Session} messageId={MessageId} — skipping execution",
                request.SessionId, request.MessageId);
            return new RuntimeDispatchResult
            {
                SessionId = request.SessionId,
                AgentInstanceId = instance.AgentInstanceId,
                ReplyText = null,
                IsSuccess = true,
                ExecutionState = AgentExecutionState.Completed,
                StopReason = RuntimeDispatchMarkers.DuplicateMessageStopReason,
            };
        }

        // ── 工具清单与有界可见集：在 dispatch 边界冻结，供上下文装配与整个 loop 复用 ──
        // 预算只在 turn 边界重算；同一 dispatch 内的 round 边界仍保持 append-only（见 PromoteLoadedToolsForNextRound）。
        turnTimings.HistoryLoadMs = turnTimings.ElapsedMs;
        var loadedToolIds = _sessionManager.GetLoadedToolIds(request.SessionId);

        // 缺陷修复：子代理是新 session，已加载集为空，默认只能看到 CoreToolIds
        // （插件/目标/消息/自省/休眠等平台管理面）；真正干活的 file_read / search_grep /
        // file_search 落在 deferred，首轮必须先 search_tools 才能拿到（Claude 与 GPT 实测均如此）。
        // 派发方可通过 PreloadToolIds 声明本次需要的工具，这里并入并持久化到 session，
        // 使首轮就在可见集里，且后续轮次只增不减（append-only，不回头收缩源头域）。
        if (ptc is not { Hybrid: false } && request.PreloadToolIds is { Count: > 0 })
        {
            var missingPreload = request.PreloadToolIds
                .Where(id => !string.IsNullOrWhiteSpace(id) && !loadedToolIds.Contains(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (missingPreload.Count > 0)
            {
                _sessionManager.RememberLoadedToolIds(request.SessionId, missingPreload);
                foreach (var preloadedId in missingPreload)
                    loadedToolIds.Add(preloadedId);
                _logger.LogInformation(
                    "[AgentExec] Preloaded {Count} tool(s) session={Session} tools={Tools}",
                    missingPreload.Count, request.SessionId, string.Join(",", missingPreload));
            }
        }

        var toolCatalogRevision = _toolSchemaService?.CatalogRevision ?? 0;
        var catalogRequest = request with { AgentInstanceId = instance.AgentInstanceId };
        var frozenTools = BuildFrozenToolManifest(effectiveCapability, template, catalogRequest, loadedToolIds, ptc);
        var allLlmTools = frozenTools.AllLlmTools;
        var llmTools = frozenTools.VisibleTools.ToList();
        var exposedToolIds = llmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _logger.LogDebug(
            "[AgentExec:Tools] Prepared LLM tools (frozen at dispatch) session={Session} agent={Agent} template={Template} requestToolCount={RequestToolCount} runtimeToolCount={RuntimeToolCount} filteredRequestToolCount={FilteredRequestToolCount} runtimeMergedToolCount={RuntimeMergedToolCount} availableToolCount={AvailableToolCount} finalToolCount={FinalToolCount} visibleSchemaBytes={VisibleSchemaBytes} evictedToolCount={EvictedToolCount} deferredLoading={DeferredLoading} deferredToolCount={DeferredToolCount} requestTools={RequestTools} runtimeTools={RuntimeTools} mergedTools={MergedTools} finalTools={FinalTools}",
            request.SessionId,
            instance.AgentInstanceId,
            request.AgentTemplateId,
            request.ToolDefinitions?.Count ?? 0,
            frozenTools.RuntimeTools.Count,
            request.ToolDefinitions is { Count: > 0 } ? frozenTools.AllLlmTools.Count - frozenTools.RuntimeMergedToolNames.Count : 0,
            frozenTools.RuntimeMergedToolNames.Count,
            frozenTools.ExposurePlan.AvailableToolCount,
            llmTools.Count,
            frozenTools.ExposurePlan.VisibleToolBytes,
            frozenTools.ExposurePlan.EvictedToolCount,
            frozenTools.ExposurePlan.DeferredLoadingEnabled,
            frozenTools.ExposurePlan.DeferredToolCount,
            SummarizeToolDefinitions(request.ToolDefinitions),
            SummarizeToolDefinitions(frozenTools.RuntimeTools),
            SummarizeToolNames(frozenTools.RuntimeMergedToolNames),
            SummarizeToolDefinitions(llmTools));

        if (history.Count == 0)
        {
            var ctxAssembleStartedAt = DateTimeOffset.UtcNow;
            var ctxAssembleSw = System.Diagnostics.Stopwatch.StartNew();
            string systemPromptText;
            try
            {
                if (_contextAssemblyService is not null)
                {
                    var facadeResult = await _contextAssemblyService.AssembleAsync(new PuddingCode.Runtime.ContextAssemblyRequest
                    {
                        WorkspaceId = request.WorkspaceId ?? string.Empty,
                        WorkingDirectory = request.WorkingDirectory,
                        SessionId = request.SessionId,
                        AgentInstanceId = instance.AgentInstanceId,
                        ConfigurationAgentInstanceId = request.ConfigurationAgentInstanceId,
                        AgentTemplateId = request.AgentTemplateId,
                        UserMessage = request.MessageText,
                        LlmProfileId = request.LlmConfig?.ModelId ?? "default",
                        MaxContextTokens = 8192,
                        TaskPlanId = request.TaskPlanId,
                        TaskNodeId = request.TaskNodeId,
                        ParentTaskNodeId = request.ParentTaskNodeId,
                        DelegationDepth = request.DelegationDepth,
                        MaxDelegationDepth = request.MaxDelegationDepth,
                        RoleInPlan = request.RoleInPlan,
                        AllowSubDelegation = request.AllowSubDelegation,
                        AllowAgentCreation = request.AllowAgentCreation,
                        AssignedObjective = request.AssignedObjective,
                        ExpectedOutputContract = request.ExpectedOutputContract,
                        TraceId = request.ExecutionIdentity?.TraceId,
                        LoadedToolIds = exposedToolIds,
                        ToolCatalog = frozenTools.RuntimeTools,
                        Capability = effectiveCapability,
                    }, ct);
                    systemPromptText = facadeResult.Messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Content ?? string.Empty;
                    userContextPrefix = facadeResult.UserContextPrefix;
                }
                else
                {
                    var pipelineResult = await _contextPipeline.AssembleAsync(new ContextRequest
                    {
                        Template = template,
                        WorkspaceId = request.WorkspaceId ?? string.Empty,
                        WorkingDirectory = request.WorkingDirectory,
                        SessionId = request.SessionId,
                        LoadedToolIds = exposedToolIds,
                        ToolCatalog = frozenTools.RuntimeTools,
                        AgentTemplateId = request.AgentTemplateId,
                        UserMessage = request.MessageText,
                        Capability = effectiveCapability,
                        AgentInstanceId = instance.AgentInstanceId,
                        ConfigurationAgentInstanceId = request.ConfigurationAgentInstanceId,
                        ForStreaming = false,
                        IsFirstMessage = true,
                        SessionHistory = Array.Empty<ChatMessage>(),
                        Trace = execTrace,
                        TaskPlanId = request.TaskPlanId,
                        TaskNodeId = request.TaskNodeId,
                        ParentTaskNodeId = request.ParentTaskNodeId,
                        DelegationDepth = request.DelegationDepth,
                        MaxDelegationDepth = request.MaxDelegationDepth,
                        RoleInPlan = request.RoleInPlan,
                        AllowSubDelegation = request.AllowSubDelegation,
                        AllowAgentCreation = request.AllowAgentCreation,
                        AssignedObjective = request.AssignedObjective,
                        ExpectedOutputContract = request.ExpectedOutputContract,
                        InboundSourceKind = request.Origin?.FromKind,
                        InboundSourceId = request.Origin?.FromId,
                                                InboundSourceName = request.Origin?.FromDisplayName,
                        ParentContextSnapshot = request.ParentContextSnapshot,
                    }, ct);
                    systemPromptText = pipelineResult.SystemPrompt;
                    userContextPrefix = pipelineResult.UserContextPrefix;
                    turnTimings.ContextStagesMs = pipelineResult.StageDurationsMs;
                }
                ctxAssembleSw.Stop();
                turnTimings.ContextAssembleMs = ctxAssembleSw.ElapsedMilliseconds;
                await RecordActivityAsync(
                    execTrace,
                    component: RuntimeActivityComponents.ContextPipeline,
                    operation: "assemble_context",
                    status: RuntimeActivityStatuses.Succeeded,
                    ctxAssembleStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: ctxAssembleSw.ElapsedMilliseconds,
                    summary: "Context pipeline assembled system prompt.",
                    metadata: new Dictionary<string, string>
                    {
                        ["agent_template_id"] = request.AgentTemplateId,
                        ["session_id"] = request.SessionId,
                        ["is_first_message"] = "true",
                        ["estimated_bytes"] = (systemPromptText?.Length ?? 0).ToString(),
                    },
                    error: null,
                    ct: CancellationToken.None);

                // 子代理上下文装配完毕事件（ADR-021）
                await TryEmitContextAssembledAsync(subAgentRunId, request, CancellationToken.None);
            }
            catch (Exception ex)
            {
                ctxAssembleSw.Stop();
                await RecordActivityAsync(
                    execTrace,
                    component: RuntimeActivityComponents.ContextPipeline,
                    operation: "assemble_context",
                    status: RuntimeActivityStatuses.Failed,
                    ctxAssembleStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: ctxAssembleSw.ElapsedMilliseconds,
                    summary: "Context pipeline assembly failed.",
                    metadata: new Dictionary<string, string>
                    {
                        ["agent_template_id"] = request.AgentTemplateId,
                        ["session_id"] = request.SessionId,
                        ["is_first_message"] = "true",
                    },
                    error: ex,
                    ct: CancellationToken.None);
                throw;
            }
            history.Add(new ChatMessage(ChatRole.System, systemPromptText));
            if (request.IsResumedSubAgentRun)
            {
                // A resumed child normally still has its in-memory history because SessionId is stable.
                // If process restart or history expiry cleared it, rehydrate the persisted conversation
                // before adding the new continuation task. The freshly assembled system prompt remains first.
                var persistedHistory = new List<ChatMessage>();
                var hydration = await _contextManager.TryHydrateStreamHistoryFromDbAsync(
                    request.SessionId,
                    persistedHistory,
                                        request.LlmConfig?.MaxInputTokens
                        ?? template.Runtime?.MaxContextTokens
                        ?? 8192,
                    ct,
                    query: request.MessageText,
                    currentMessageId: request.MessageId,
                    currentTurnId: request.ExecutionIdentity?.TurnId);
                if (hydration.ReplacedHistory && persistedHistory.Count > 0)
                {
                    history.AddRange(persistedHistory.Where(message => message.Role != ChatRole.System));
                    rehydratedFromDbThisDispatch = true;
                    _logger.LogInformation(
                        "[AgentExec:SubAgent] Rehydrated {Count} persisted messages for resumed child session={Session}",
                        persistedHistory.Count,
                        request.SessionId);
                }
            }
        }
        else if (template.Memory?.EnableSessionMemory == true
              || template.Memory?.EnableWorkspaceMemory == true)
        {
            if (history[0].Role == ChatRole.System)
            {
                var ctxReAssembleStartedAt = DateTimeOffset.UtcNow;
                var ctxReAssembleSw = System.Diagnostics.Stopwatch.StartNew();
                ContextAssemblyResult systemPrompt;
                try
                {
                    systemPrompt = await _contextPipeline.AssembleAsync(new ContextRequest
                    {
                        Template = template,
                        WorkspaceId = request.WorkspaceId ?? string.Empty,
                        WorkingDirectory = request.WorkingDirectory,
                        SessionId = request.SessionId,
                        LoadedToolIds = exposedToolIds,
                        ToolCatalog = frozenTools.RuntimeTools,
                        AgentTemplateId = request.AgentTemplateId,
                        UserMessage = request.MessageText,
                        Capability = effectiveCapability,
                        AgentInstanceId = instance.AgentInstanceId,
                        ConfigurationAgentInstanceId = request.ConfigurationAgentInstanceId,
                        ForStreaming = false,
                        IsFirstMessage = false,
                        SessionHistory = history.Where(m => m.Role != ChatRole.System).ToList(),
                        Trace = execTrace,
                        TaskPlanId = request.TaskPlanId,
                        TaskNodeId = request.TaskNodeId,
                        ParentTaskNodeId = request.ParentTaskNodeId,
                        DelegationDepth = request.DelegationDepth,
                        MaxDelegationDepth = request.MaxDelegationDepth,
                        RoleInPlan = request.RoleInPlan,
                        AllowSubDelegation = request.AllowSubDelegation,
                        AllowAgentCreation = request.AllowAgentCreation,
                        AssignedObjective = request.AssignedObjective,
                        ExpectedOutputContract = request.ExpectedOutputContract,
                        InboundSourceKind = request.Origin?.FromKind,
                        InboundSourceId = request.Origin?.FromId,
                                                InboundSourceName = request.Origin?.FromDisplayName,
                        ParentContextSnapshot = request.ParentContextSnapshot,
                    }, ct);
                    ctxReAssembleSw.Stop();
                    turnTimings.ContextAssembleMs = ctxReAssembleSw.ElapsedMilliseconds;
                    turnTimings.ContextStagesMs = systemPrompt.StageDurationsMs;
                    await RecordActivityAsync(
                        execTrace,
                        component: RuntimeActivityComponents.ContextPipeline,
                        operation: "assemble_context",
                        status: RuntimeActivityStatuses.Succeeded,
                        ctxReAssembleStartedAt,
                        endedAt: DateTimeOffset.UtcNow,
                        durationMs: ctxReAssembleSw.ElapsedMilliseconds,
                        summary: "Context pipeline re-assembled with memory.",
                        metadata: new Dictionary<string, string>
                        {
                            ["agent_template_id"] = request.AgentTemplateId,
                            ["session_id"] = request.SessionId,
                            ["is_first_message"] = "false",
                            ["estimated_bytes"] = (systemPrompt.SystemPrompt?.Length ?? 0).ToString(),
                        },
                        error: null,
                        ct: CancellationToken.None);

                // 子代理上下文重新装配完毕事件（ADR-021）
                await TryEmitContextAssembledAsync(subAgentRunId, request, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    ctxReAssembleSw.Stop();
                    await RecordActivityAsync(
                        execTrace,
                        component: RuntimeActivityComponents.ContextPipeline,
                        operation: "assemble_context",
                        status: RuntimeActivityStatuses.Failed,
                        ctxReAssembleStartedAt,
                        endedAt: DateTimeOffset.UtcNow,
                        durationMs: ctxReAssembleSw.ElapsedMilliseconds,
                        summary: "Context pipeline re-assembly failed.",
                        metadata: new Dictionary<string, string>
                        {
                            ["agent_template_id"] = request.AgentTemplateId,
                            ["session_id"] = request.SessionId,
                            ["is_first_message"] = "false",
                        },
                        error: ex,
                        ct: CancellationToken.None);
                    throw;
                }
                // Same-epoch bytes stay frozen. A real stable-header change is committed once
                // as an explicit prefix epoch; volatile recall/inbound data remains in User tail.
                var systemPromptUpdate = EnsureFrozenSystemPrompt(
                    history,
                    systemPrompt.SystemPrompt ?? string.Empty);
                systemPromptEpochChanged = systemPromptUpdate == SystemPromptUpdateKind.Replaced;
                if (systemPromptEpochChanged)
                {
                    _logger.LogWarning(
                        "[AgentExec:Prefix] Started explicit system-prompt epoch session={Session}",
                        request.SessionId);
                }
                userContextPrefix = systemPrompt.UserContextPrefix;
            }
        }
        else if (ptc is not { Hybrid: false } && frozenTools.MainAgent)
        {
            // 未启用记忆时也要传播本次授权变化，不为此重新调用记忆管线。
            var catalog = MainAgentToolBriefs.Build(
                frozenTools.RuntimeTools.Select(t => (t.Name, t.ShortDescription, t.CatalogPath)), exposedToolIds);
            userContextPrefix = ContextPipeline.BuildCatalogUpdate(history, catalog, "L9-TOOL-CATALOG");
        }
        var currentUserIndex = history.Count;
        history.Add(BuildCurrentUserChatMessage(request, userContextPrefix));

        // ── 初始化 Loop 上下文 ────────────────────────────────────────
        // N00：显式请求轮次已在上游按系统护栏校验（超限显式拒绝），此处忠实采纳；
        // 未显式请求时回退系统 profile 默认。不做隐式钳制。
        var maxRounds = ResolveMaxRounds(request.MaxRounds, _guardrails);
        var isSubAgentExecution = request.ExecutionIdentity?.Kind == RuntimeExecutionKind.SubAgent;
        var subAgentBudget = isSubAgentExecution
            ? new SubAgentBudgetLifecycle(
                maxRounds,
                request.BudgetGraceRounds > 0
                    ? request.BudgetGraceRounds
                    : SubAgentExecutionOptions.DefaultBudgetGraceRounds,
                maxElapsed,
                request.BudgetGraceTimeoutSeconds > 0
                    ? request.BudgetGraceTimeoutSeconds
                    : SubAgentExecutionOptions.DefaultBudgetGraceTimeoutSeconds,
                maxToolCallsTotal,
                request.IsResumedSubAgentRun)
            : null;
        var hardLoopRounds = subAgentBudget is null
            ? maxRounds
            // The final iteration performs only the grace-exhaustion check. It does not
            // start another LLM round, so the child still receives exactly GraceRounds
            // cleanup rounds and reaches BudgetExhausted before terminal post-processing.
            : checked(maxRounds + subAgentBudget.GraceRounds + 1);

        var effectiveLlmConfig = await ResolveLlmConfigAsync(request.LlmConfig, ct);
        // 思考强度：本轮手动档位（CallerLlmSnapshot）> 模板配置 > 已解析配置 > 产品默认 high。
        // 决策收口到 ReasoningEffortPolicy：非法值跳过而不抛错，避免一个拼错让整轮失败。
        var supportsReasoning = request.CallerLlmSnapshot?.CapabilityTags
            .Contains(ReasoningEffortPolicy.ReasoningCapabilityTag, StringComparer.OrdinalIgnoreCase) == true;
        var effortDecision = ReasoningEffortPolicy.Resolve(
            request.CallerLlmSnapshot?.ReasoningEffort,
            template.ReasoningEffort,
            effectiveLlmConfig?.ReasoningEffort,
            useProductDefault: supportsReasoning);
        if (effortDecision.Effort is not null)
            effectiveLlmConfig = (effectiveLlmConfig ?? new LlmConfig()) with { ReasoningEffort = effortDecision.Effort };

// 单轮输出口径收敛：MaxOutputTokens 登记的是模型最大输出**能力**（deepseek-flash 393,216），
// 而本轮真实申请的 max_tokens 与窗口预留必须共用同一个数；否则前台预留（64,000）与
// 终态后维护/压缩判据（393,216）会各算一套有效窗口，同一次请求出现两套水位。
if (effectiveLlmConfig is not null)
    effectiveLlmConfig = effectiveLlmConfig with
    {
        MaxOutputTokens = LlmReplyBudget.ResolveRequestTokens(effectiveLlmConfig.MaxOutputTokens),
    };

        var loopCtx = new AgentLoopContext
        {
            Timings = turnTimings,
            ProviderId = request.CallerLlmSnapshot?.ProviderId ?? request.LlmProfile?.ProviderId,
            ModelId = effectiveLlmConfig?.ModelId ?? request.CallerLlmSnapshot?.ModelId ?? request.LlmProfile?.ModelId,
            HistoryRestored = rehydratedFromDbThisDispatch,
            IsUnboundChannelSender = request.Origin?.IsUnboundChannelSender == true,
            SessionId = request.SessionId,
            AgentInstanceId = instance.AgentInstanceId,
            WorkspaceId = request.WorkspaceId,
            AgentTemplateId = request.AgentTemplateId,
            UserMessage = request.MessageText,
            MaxRounds = maxRounds,
            EffectiveInputLimit = LlmRequestBudgetGuard.ResolveEffectiveInputLimit(effectiveLlmConfig,
                workUnitInputCapacity: request.UsageBudget?.MaxInputTokens),
        };

        string             finalMessage   = "(no response)";
        var                stopReason     = AgentLoopStopReason.MaxRoundsReached;
        var                execState      = AgentExecutionState.Running;
        string?            executionError = null;
        string?            subAgentTerminalStatus = null;
        string?            resumeAnchorId = null;
        var                runtimeFuseFaulted = false;
        TokenUsageDto?     usage          = null;
        PromptPrefixSnapshot? lastPrefixSnapshot = null;
        var expectedOutputTracker =
            new ExpectedOutputCandidateTracker(request.ExpectedOutputContract);
        using var usageBudgetTracker = new ExecutionUsageBudgetTracker(request.UsageBudget,
            new(request.WorkspaceId!, instance.AgentInstanceId, request.SessionId, request.ExecutionIdentity?.RunId ?? Guid.NewGuid().ToString("N")),
            request.ExecutionDeadlineUtc, ct);
        loopCtx.UsageBudget = usageBudgetTracker;

        // 记录本次 dispatch 前已有的 journal 条数，用于在结束时截取本次新增的 turns
        var journalStartCount = _journal.GetTurns(request.SessionId).Count;

        // 护栏状态
        var  totalSw          = System.Diagnostics.Stopwatch.StartNew();
        int  totalToolCalls   = 0;
        int  roundsStarted    = 0;
        // 子→主汇报的判定游标（本 run 内有效）。判定规则是纯函数 SubAgentProgressReportPolicy，
        // 这里只保存「已判定应投递到哪一步」；投递通道属宿主消息系统，尚未接入。
        var  progressReportState = SubAgentProgressReportState.Empty;
        int  noProgressCount  = 0;   // 连续无工具调用进展的轮次计数
        var  toolRepeatMap    = new Dictionary<string, int>(StringComparer.Ordinal);
        var  failedToolCallTracker = new FailedToolCallTracker();
        var  toolDiscoveryLoopTracker = new ToolDiscoveryLoopTracker(
            _guardrails.MaxConsecutiveToolDiscoveryCalls);
        int  toolFailureCount = 0;
        int  trailingToolFailureCount = 0;
        int  toolOutputTruncatedCount = 0;
        long toolOutputChars = 0;
        string? firstToolFailureSummary = null;
        var providerInputRecoveryAttempted = false;
        var visionContinuation = new VisionTextContinuation(
            BuildCurrentUserChatMessage(request, null).SourceContentHash,
            request.CallerLlmSnapshot?.VisionPolicy?.MaxImagesPerRequest ?? VisionRequestPolicy.Default.MaxImagesPerRequest);
        await using var warmPrefixMaintenance = new WarmPrefixMaintenance(request.SessionId, _warmPrefixCandidates, ct);
        var warmPrefixCompactionAttempted = false;
        // F3：硬保护与软维护分开封顶 —— 软维护每 dispatch 一次；硬保护逐轮重新评估。
        var hardProtectionAttempted = false;
        // 请求副本裁剪的 canonical 事件每次 dispatch 只发一次（有界）。
        var requestTrimEventEmitted = false;
        var toolSpecChangedForNextRound = false;
        ChatMessage[]? turnSkills = null;

        try
        {
            _contextManager.MarkSessionExecuting(request.SessionId);
            await FireHooksAsync(h => h.OnLoopStartAsync(loopCtx, ct));

            for (int round = 0; round < hardLoopRounds; round++)
            {
                string? compactionFailureReason = null;
                IReadOnlyDictionary<string, string>? compactionEvidence = null;
                // ── 检查点 A：取消 / 冻结 ─────────────────────────────
                if (ct.IsCancellationRequested || _controlRegistry.IsFrozen(request.SessionId))
                {
                    var deadlineReached =
                        request.ExecutionDeadlineUtc is { } deadline &&
                        DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
                    // A child that reaches its absolute deadline is still a resumable budget
                    // checkpoint even if one long provider/tool operation consumed the reserved
                    // cleanup window before the next loop boundary could inject the grace notice.
                    var subAgentDeadlineReached = deadlineReached && subAgentBudget is not null;
                    stopReason = subAgentDeadlineReached
                        ? AgentLoopStopReason.BudgetExhausted
                        : deadlineReached
                            ? AgentLoopStopReason.MaxElapsedReached
                        : AgentLoopStopReason.Cancelled;
                    execState = subAgentDeadlineReached
                        ? AgentExecutionState.BudgetExhausted
                        : deadlineReached
                            ? AgentExecutionState.Failed
                        : AgentExecutionState.Cancelled;
                    subAgentTerminalStatus = subAgentDeadlineReached
                        ? "budget_exhausted"
                        : deadlineReached
                            ? "timed_out"
                        : "cancelled";
                    executionError = subAgentDeadlineReached
                        ? "Sub-agent cleanup grace reached the hard execution deadline; the preserved session can be resumed with a fresh system budget."
                        : deadlineReached
                            ? $"Execution timed out at {request.ExecutionDeadlineUtc:O}."
                        : "Execution cancelled.";
                    if (finalMessage == "(no response)")
                        finalMessage = executionError;
                    await FireHooksAsync(h => h.OnCancelledAsync(loopCtx, default));
                    break;
                }

                // ── 检查点 B：最大总耗时 ──────────────────────────────
                if (subAgentBudget is not null)
                {
                    var budgetDecision = subAgentBudget.EvaluateBeforeRound(round, totalSw.Elapsed, totalToolCalls);
                    foreach (var notice in budgetDecision.Notices)
                    {
                        history.Add(new ChatMessage(ChatRole.System, notice.Message));
                        await TryAppendSubAgentEventAsync(
                            subAgentRunId,
                            ConversationEventTypes.SubAgentBudgetNotice,
                            new
                            {
                                sub_agent_id = request.SessionId,
                                kind = notice.Kind,
                                round = round + 1,
                                primary_max_rounds = subAgentBudget.PrimaryMaxRounds,
                                grace_rounds = subAgentBudget.GraceRounds,
                                remaining_grace_rounds = budgetDecision.RemainingGraceRounds,
                                elapsed_ms = totalSw.ElapsedMilliseconds,
                            });
                    }

                    if (budgetDecision.ShouldStop)
                    {
                        stopReason = AgentLoopStopReason.BudgetExhausted;
                        execState = AgentExecutionState.BudgetExhausted;
                        subAgentTerminalStatus = "budget_exhausted";
                        executionError =
                            $"Sub-agent exhausted its cleanup grace ({subAgentBudget.GraceRounds} rounds); " +
                            "resume the preserved child session to continue with a fresh system budget.";
                        if (finalMessage == "(no response)")
                            finalMessage = executionError;
                        await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, default));
                        break;
                    }
                }
                else if (totalSw.Elapsed > maxElapsed)
                {
                    _logger.LogWarning(
                        "[AgentExec] MaxElapsed={Max} exceeded session={Session}",
                        maxElapsed, request.SessionId);
                    stopReason = AgentLoopStopReason.MaxElapsedReached;
                    execState  = AgentExecutionState.Failed;
                    subAgentTerminalStatus = "timed_out";
                    executionError = $"Execution exceeded max elapsed time ({maxElapsed.TotalSeconds}s).";
                    finalMessage = executionError;
                    await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, ct));
                    break;
                }

                var budgetBeforeRound = usageBudgetTracker.EvaluateBeforeRound();
                loopCtx.Audit?.Guard("usage_budget", budgetBeforeRound.ShouldStop, turnTimings.ModelCalls + 1);
                if (budgetBeforeRound.ShouldStop)
                {
                    stopReason = AgentLoopStopReason.BudgetExhausted;
                    execState = AgentExecutionState.BudgetExhausted;
                    subAgentTerminalStatus = "budget_exhausted";
                    executionError = budgetBeforeRound.Message;
                    finalMessage = budgetBeforeRound.Message ?? "WorkUnit usage budget exhausted.";
                    _logger.LogError(
                        "[AgentExec:WorkUnitBudget] Refused LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cost={Cost}",
                        request.SessionId,
                        round + 1,
                        budgetBeforeRound.ErrorCode,
                        budgetBeforeRound.InputTokens,
                        budgetBeforeRound.OutputTokens,
                        budgetBeforeRound.Cost);
                    await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, ct));
                    break;
                }

                roundsStarted = round + 1;
                if (ptc is { ToolsClosed: true } && llmTools.Count != 0)
                {
                    llmTools.Clear();
                    toolSpecChangedForNextRound = true;
                }
                toolSpecChangedForNextRound |= RefreshDynamicToolCatalog(effectiveCapability, template, catalogRequest,
                    loadedToolIds, ref toolCatalogRevision, ref frozenTools, llmTools, ptc);
                allLlmTools = frozenTools.AllLlmTools;
                exposedToolIds = llmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await FireHooksAsync(h => h.OnRoundStartAsync(loopCtx, round, ct));
                var turnStart = DateTimeOffset.UtcNow;
                await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.round.started", new
                {
                    sub_agent_id = request.SessionId,
                    round = round + 1,
                    max_rounds = maxRounds,
                    grace_rounds = subAgentBudget?.GraceRounds ?? 0,
                    in_grace = subAgentBudget?.IsInGrace == true,
                    tool_calls = totalToolCalls,
                });

                // ── LLM 调用 ──────────────────────────────────────────
                turnTimings.BeginPrepare();
                var llmSw = System.Diagnostics.Stopwatch.StartNew();
                ReportLiveness(request, "llm.started");
                // 当前 provider request 的工具定义已冻结；上轮 search_tools 的单调追加从本轮生效。

                var steeringCount = await TryInjectSteeringMessageAsync(
                    request,
                    instance.AgentInstanceId,
                    history,
                    round,
                    execTrace,
                    ct);
                loopCtx.Audit?.Steering(steeringCount);
                var correction = ptc?.CorrectionFor(round);
                // Match the original input once per dispatch, even on a round-zero retry.
                // Steering and tool results can change the tail, so anchor at the original user.
                if (_skillEnforcer is not null && turnSkills is null)
                {
                    turnSkills = [];
                    var skillOwnerId = !string.IsNullOrWhiteSpace(request.ConfigurationAgentInstanceId)
                        ? request.ConfigurationAgentInstanceId
                        : request.AgentInstanceId;
                    IReadOnlyList<SkillEnforcementResult>? enforced = null;
                    try
                    {
                        enforced = await _skillEnforcer.EnforceAsync(
                            skillOwnerId, request.MessageText, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "[AgentExec:SkillEnforcer] Skill enforcement skipped for owner={Owner} session={Session}.",
                            skillOwnerId,
                            request.SessionId);
                    }
                    if (enforced is { Count: > 0 })
                    {
                        loopCtx.Audit?.Change("skill_injection");
                        turnSkills = enforced.Select(result => new ChatMessage(ChatRole.System,
                            $"[AUTO-LOADED SKILL: {result.SkillId}]\n{result.MarkdownContent}")).ToArray();
                        history.InsertRange(currentUserIndex, turnSkills);
                    }
                }
                var injectedHistory = (await BuildInjectedHistoryAsync(history, ct, correction)).ToList();
                ContextUsageSnapshot? contextUsageSnapshot = null;
                var toolSpecChangedThisRound = toolSpecChangedForNextRound;
                toolSpecChangedForNextRound = false;
                string? roundPrefixChangeReason = rehydratedFromDbThisDispatch && round == 0
                    ? PrefixChangeReasons.SessionRehydrated
                    : systemPromptEpochChanged && round == 0
                        ? PrefixChangeReasons.SystemPromptChanged
                        : toolSpecChangedThisRound
                            ? PrefixChangeReasons.ToolSpecChanged
                            : null;
                // R1：本轮请求身份（Prepare 发布 / 主调用 usage 落账共用；轮次作用域）。
                var agentInvocationId = BuildLlmInvocationId(request, round, "agent");
                var agentAttemptId = agentInvocationId + ":a" + (providerInputRecoveryAttempted ? 1 : 0);
                if (_contextUsageSnapshotStore is not null)
                {
                    // Warm-prefix checkpoint：原样重放当前 provider 请求并只在尾部追加固定摘要
                    // 指令；摘要成功且确实缩小时才一次性替换旧历史。失败保留原 surface，
                    // 禁止旧实现直接逐轮删除历史头部造成语义丢失和全前缀 miss。
                    // Evaluate every request boundary; even a few large records can exceed capacity.
                    {
                        var compaction = await TryWarmPrefixCompactionAsync(
                            request,
                            instance.AgentInstanceId,
                            history,
                            injectedHistory,
                            llmTools,
                            effectiveLlmConfig,
                            round,
                            ct, warmPrefixMaintenance);
                        compactionFailureReason = compaction.SkipReason;
                        turnTimings.RegisterCompactionAttempt(compaction.DurationMs, compaction.Compacted, compaction.DeferredSoft);
                        compactionEvidence = compaction.DiagnosticEvidence;
                        // F3：软维护若已执行过同步硬保护（RequiresSynchronousProtection），必须同时
                        // 关闭本 dispatch 的硬保护准入，避免同一 round 再发一次字节级相同的摘要请求。
                        var attemptFlags = WarmPrefixMaintenanceAdmission.RecordAttempt(
                            planCreated: compaction.Plan is not null,
                            requiresSynchronousProtection: compaction.Plan?.RequiresSynchronousProtection == true,
                            softAttempted: warmPrefixCompactionAttempted,
                            hardProtectionAttempted: hardProtectionAttempted);
                        warmPrefixCompactionAttempted = attemptFlags.SoftAttempted;
                        hardProtectionAttempted = attemptFlags.HardProtectionAttempted;
                        if (compaction.Compacted && compaction.Plan is not null)
                        {
                            roundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                            injectedHistory = (await BuildInjectedHistoryAsync(history, ct, correction)).ToList();
                            await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.context.compacted", new
                            {
                                sub_agent_id = request.SessionId,
                                round = round + 1,
                                mode = "warm_prefix_checkpoint",
                                removed_messages = compaction.Plan.RemovedMessageCount,
                                messages_before = compaction.Plan.InitialMessageCount,
                                messages_after = history.Count,
                                estimated_tokens_before = compaction.Plan.InitialUsedTokens,
                                // 必须用**加入真实摘要后重新计量**的 after；计划估算另字段标注。
                                measured_tokens_after = compaction.AppliedAfterUsedTokens,
                                plan_estimate_excluding_summary_tokens = compaction.Plan.EstimatedRetainedSnapshot.UsedTokens,
                                effective_input_limit = compaction.Plan.EffectiveInputLimit,
                                trigger_ratio = compaction.TriggerRatio,
                                target_ratio = compaction.TargetRatio,
                            });
                        }
                    }

                    // F3 逐轮硬保护：未裁剪的 outbound 必须在 Prepare 之前留存。
                    var untrimmedOutbound = injectedHistory;
                    LlmRequestBudgetResult budgetedRequest;
                    try
                    {
                        budgetedRequest = LlmRequestBudgetGuard.Prepare(
                            _contextUsageSnapshotStore,
                            request.SessionId,
                            untrimmedOutbound,
                            llmTools,
                            effectiveLlmConfig,
                            workUnitInputCapacity: request.UsageBudget?.MaxInputTokens,
                            logger: _logger,
                            purpose: LlmCallPurposes.Agent,
                            invocationId: agentInvocationId,
                            attemptId: agentAttemptId);
                    }
                    catch (LlmInputBudgetExceededException ex)
                    {
                        // 硬保护救不了这种请求：warm-prefix 与 Prepare 共用同一个受保护尾部地板，
                        // 而 Prepare 额外做工具载荷驱逐 ⇒ 压缩后的整请求只会更大。保持 fail-closed。
                        _logger.LogError(
                            "[AgentExec:ContextBudget] Outbound request exceeds input limit beyond the untrimmable floor; warm-prefix compaction cannot help session={Session} round={Round} error={Error}",
                            request.SessionId,
                            round + 1,
                            ex.Message);
                        throw;
                    }

                    injectedHistory = budgetedRequest.Messages.ToList();
                    contextUsageSnapshot = budgetedRequest.Snapshot;
                    if (budgetedRequest.RemovedMessageCount > 0)
                    {
                        turnTimings.RegisterRequestTrim(budgetedRequest.RemovedMessageCount);
                        _logger.LogWarning(
                            "[AgentExec:ContextBudget] Trimmed outbound history session={Session} round={Round} removed={Removed} estimated={Estimated} rawEstimated={RawEstimated} inputLimit={InputLimit} calibration={Calibration:F3}",
                            request.SessionId,
                            round + 1,
                            budgetedRequest.RemovedMessageCount,
                            budgetedRequest.Snapshot.UsedTokens,
                            budgetedRequest.Snapshot.RawEstimatedTokens,
                            budgetedRequest.EffectiveInputLimit,
                            budgetedRequest.Snapshot.PromptCalibrationRatio);

                        // 请求副本裁剪是独立事实（不是持久摘要压缩）；事件每次 dispatch 只发一次（有界）。
                        if (!requestTrimEventEmitted)
                        {
                            requestTrimEventEmitted = true;
                            await _contextManager.EmitRequestCopyTrimmedAsync(
                                request.SessionId,
                                request.WorkspaceId,
                                new
                                {
                                    sessionId = request.SessionId,
                                    round = round + 1,
                                    invocationId = BuildLlmInvocationId(request, round, "agent"),
                                    removedMessages = budgetedRequest.RemovedMessageCount,
                                    estimatedAfterTokens = budgetedRequest.Snapshot.UsedTokens,
                                    rawEstimatedTokens = budgetedRequest.Snapshot.RawEstimatedTokens,
                                    effectiveInputLimit = budgetedRequest.EffectiveInputLimit,
                                    calibration = budgetedRequest.Snapshot.PromptCalibrationRatio,
                                    durableCompaction = false,
                                    completeSessionHistoryRetained = true,
                                },
                                request.ExecutionIdentity?.TraceId,
                                CancellationToken.None);
                        }

                        // F3：`RemovedMessageCount > 0` 即「未裁剪请求已越过有效上限」的证据；
                        // 软维护的每 dispatch 一次封顶不得屏蔽硬保护。
                        if (WarmPrefixMaintenanceAdmission.ShouldAttemptHardProtection(history.Count, hardProtectionAttempted))
                        {
                            var hard = await TryWarmPrefixCompactionAsync(
                                request,
                                instance.AgentInstanceId,
                                history,
                                untrimmedOutbound,
                                llmTools,
                                effectiveLlmConfig,
                                round,
                                ct, warmPrefixMaintenance);
                            compactionFailureReason = hard.SkipReason;
                            turnTimings.RegisterCompactionAttempt(hard.DurationMs, hard.Compacted, hard.DeferredSoft);
                            compactionEvidence = hard.DiagnosticEvidence;
                            hardProtectionAttempted = hard.Plan is not null;
                            if (hard.Compacted)
                            {
                                roundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                                injectedHistory = (await BuildInjectedHistoryAsync(history, ct, correction)).ToList();
                                var rePrepared = LlmRequestBudgetGuard.Prepare(
                                    _contextUsageSnapshotStore,
                                    request.SessionId,
                                    injectedHistory,
                                    llmTools,
                                    effectiveLlmConfig,
                                    workUnitInputCapacity: request.UsageBudget?.MaxInputTokens,
                                    logger: _logger,
                                    purpose: LlmCallPurposes.Agent,
                                    invocationId: agentInvocationId,
                                    attemptId: agentAttemptId);
                                injectedHistory = rePrepared.Messages.ToList();
                                contextUsageSnapshot = rePrepared.Snapshot;
                                _logger.LogInformation(
                                    "[AgentExec:ContextBudget] Hard-protection compaction applied mid-turn session={Session} round={Round} remainingTrim={RemainingTrim}",
                                    request.SessionId,
                                    round + 1,
                                    rePrepared.RemovedMessageCount);
                            }
                        }
                    }
                }

                // S01-B：请求准备边界——冻结本请求的上下文层归因与 usage 估算。
                var requestContext = FreezeRequestContext(request.SessionId);
                // R1：复用本轮开始时算好的身份（Prepare 已按同一身份冻结记录）。
                var llmInvocationId = agentInvocationId;
                var llmAttemptId = agentAttemptId;

                await EnsureCurrentTurnInputPresentWithRecoveryAsync(
            injectedHistory,
            request,
            recoveryCt => _contextManager.TryFindCurrentTurnMessageByInputHashAsync(
                request.SessionId,
                ComputeCurrentTurnInputHash(request),
                recoveryCt),
            _logger,
            ct);
                injectedHistory = visionContinuation.Prepare(injectedHistory);
                injectedHistory = loopCtx.CostFeedback?.Prepare(injectedHistory, llmTools, effectiveLlmConfig?.ModelId,
                    visionContinuation.Active || contextUsageSnapshot?.MessageCount != injectedHistory.Count ? null : contextUsageSnapshot,
                    request) ?? injectedHistory;

                var prefixSnapshot = PrefixCacheSnapshotBuilder.Build(
                    injectedHistory,
                    llmTools,
                    prefixChangeReason: roundPrefixChangeReason);
                lastPrefixSnapshot = prefixSnapshot;
                await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.llm.started", new
                {
                    sub_agent_id = request.SessionId,
                    round = round + 1,
                    provider_id = request.LlmProfile?.ProviderId,
                    profile_id = request.LlmProfile?.ProfileId,
                    model_id = request.LlmProfile?.ModelId,
                    message_count = injectedHistory.Count,
                    tool_count = llmTools.Count,
                    prefix_hash = prefixSnapshot.PrefixHash,
                    history_anchor_hash = prefixSnapshot.HistoryAnchorHash,
                    prefix_change_reason = prefixSnapshot.PrefixChangeReason,
                    serialization_version = prefixSnapshot.SerializationVersion,
                    estimated_context_tokens = contextUsageSnapshot?.UsedTokens,
                    current_message_id = request.MessageId,
                    current_input_sha256 = ComputeCurrentTurnInputHash(request),
                });
                var textBudgetError = LlmRequestTextBudget.Validate(request, injectedHistory, llmTools, compactionFailureReason, compactionEvidence, warmPrefixMaintenance.ProtectionRequired);
                if (textBudgetError is not null)
                    _logger.LogWarning("[AgentExec:ContextBudget] {Code} session={Session} evidence={Evidence}",
                        "local.context_compaction_required", request.SessionId,
                        LlmFailureDiagnostics.TryGet(textBudgetError, out var cause) ? JsonSerializer.Serialize(cause.Evidence) : "{}");
                loopCtx.Audit?.Guard("text_budget", textBudgetError is not null, turnTimings.ModelCalls + 1);
                turnTimings.EndPrepare(llmSw.ElapsedMilliseconds);
                loopCtx.Audit?.Request(prefixSnapshot, frozenTools.ExposurePlan.AvailableToolCount,
                    llmTools.Count, frozenTools.ExposurePlan.EvictedToolCount);
                turnTimings.BeginModelCall();
                var providerStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var llmResult = textBudgetError is not null
                    ? AgentExecutionLlmInvocationResult.CreateFatal(textBudgetError.Message)
                    : await LlmInvoker.InvokeAsync(
                    request,
                    instance.AgentInstanceId,
                    injectedHistory,
                    llmTools,
                    effectiveLlmConfig,
                    prefixSnapshot,
                    providerInputRecoveryAttempted,
                    round,
                    ct,
                    purpose: LlmCallPurposes.Agent,
                    // R1：usage 按身份配对到上面的准备记录。
                    invocationId: agentInvocationId,
                    attemptId: agentAttemptId);

                turnTimings.EndModelCall();
                loopCtx.Audit?.Usage(llmResult.Usage);
                if (llmResult.ShouldRetryRound)
                {
                    providerInputRecoveryAttempted = true;
                    loopCtx.Audit?.Retry();
                    round--;
                    continue;
                }

                if (!llmResult.Success)
                {
                    if (llmResult.IsVisionError && visionContinuation.TryActivate(injectedHistory))
                    {
                        _logger.LogWarning("[VisionTextContinuation] Retrying text turn with historical image references session={Session}", request.SessionId);
                        loopCtx.Audit?.Retry();
                        round--;
                        continue;
                    }
                    executionError = llmResult.ExecutionError!;
                    finalMessage = llmResult.FinalMessage!;
                    stopReason = AgentLoopStopReason.Failed;
                    execState = AgentExecutionState.Failed;
                    _journal.Record(request.SessionId, new TurnRecord
                    {
                        Round = round,
                        StartedAt = turnStart,
                        CompletedAt = DateTimeOffset.UtcNow,
                        Status = "FAILED",
                        MessageSummary = Truncate(executionError, 512),
                        ToolError = executionError,
                    });
                    await FireHooksAsync(h => h.OnFailedAsync(loopCtx, executionError, null, ct));
                    await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.llm.failed", new
                    {
                        sub_agent_id = request.SessionId,
                        round = round + 1,
                        duration_ms = llmSw.ElapsedMilliseconds,
                        error = Truncate(llmResult.ExecutionError ?? "LLM invocation failed.", 500),
                    });
                    break;
                }

                var llmResp = llmResult.Response!;
                usage = llmResult.Usage;
                var callIssue = PtcTurn.CallIssue.None;
                if (ptc is not null && llmResp.ToolCalls is { Count: > 0 } calls)
                {
                    callIssue = ptc.Capture(calls, llmResp.FinishReason, llmTools, frozenTools, out var safeCalls);
                    llmResp = llmResp with { ToolCalls = safeCalls };
                }
                loopCtx.CostFeedback?.CompleteRound(System.Diagnostics.Stopwatch.GetElapsedTime(providerStarted), usage,
                    () => ContextUsageSnapshotStore.CountTokens(llmResp.Content, effectiveLlmConfig?.ModelId)
                        + ContextUsageSnapshotStore.CountTokens(llmResp.ReasoningContent, effectiveLlmConfig?.ModelId)
                        + (llmResp.ToolCalls?.Sum(call => ContextUsageSnapshotStore.CountTokens(call.Name + call.ArgumentsJson,
                            effectiveLlmConfig?.ModelId)) ?? 0));

                // ADR-043 Prefix Hash 数据流修复：LLM 调用成功后将本轮 prefix snapshot
                // 与 usage 一起写入 TokenUsageEvents，供 agent_diagnostics cache_health
                // 统计 distinct_prefix_hashes（此前快照只写入活动/遥测日志，从未落库）。
                if (usage is not null && _tokenUsageRecorder is not null)
                {
                    try
                    {
                        var canonicalToolNames = llmResp.ToolCalls?
                            .Select(call => HarnessToolCompatibilityAdapter
                                .Normalize(call.Name, call.ArgumentsJson)
                                .ToolName)
                            .ToArray() ?? [];
                        if (canonicalToolNames.Length == 0 && callIssue == PtcTurn.CallIssue.None)
                        {
                            var legacyLoopResponse = AgentLoopResponse.Parse(llmResp.Content ?? string.Empty);
                            if (legacyLoopResponse.IsStructured
                                && legacyLoopResponse.Status.Equals("CONTINUE", StringComparison.OrdinalIgnoreCase)
                                && !string.IsNullOrWhiteSpace(legacyLoopResponse.Tool?.Name))
                            {
                                canonicalToolNames =
                                [
                                    HarnessToolCompatibilityAdapter.Normalize(
                                        legacyLoopResponse.Tool.Name,
                                        legacyLoopResponse.Tool.Args?.GetRawText() ?? "{}")
                                    .ToolName,
                                ];
                            }
                        }
                        await _tokenUsageRecorder.RecordAttributedRequiredAsync(
                            usage,
                            sourceType: "agent_llm",
                            // RunId 必须并入账本键：子代理运行的 TraceId 继承自父 Turn，同一父 Turn
                            // 内对同一池条目派发多次会得到相同 {Session}:{Trace}:{round}，撞
                            // UNIQUE(SourceType, SourceId) 导致第二次起的用量无法落库。
                            // 同一 run 的重试键不变（保留幂等），不同派发各自不同。
                            sourceId: $"{request.SessionId}:{execTrace.TraceId}:{request.ExecutionIdentity?.RunId ?? "no-run"}:{round + 1}",
                            workspaceId: request.WorkspaceId,
                            sessionId: request.SessionId,
                            providerId: request.LlmProfile?.ProviderId ?? request.LlmConfig?.Endpoint,
                            modelId: request.LlmProfile?.ModelId ?? request.LlmConfig?.ModelId,
                            attribution: BuildTokenUsageAttribution(
                                request,
                                round,
                                canonicalToolNames,
                                requestContext,
                                llmInvocationId,
                                llmAttemptId),
                            prefixSnapshot: prefixSnapshot,
                            occurredAtUtc: DateTimeOffset.UtcNow);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "[AgentExec] Token usage recording deferred session={Session} round={Round}",
                            request.SessionId, round + 1);
                    }
                }

                var budgetAfterRound = usageBudgetTracker.RecordInvocationUsage(usage);
                loopCtx.Audit?.Guard("usage_budget", budgetAfterRound.ShouldStop);
                if (budgetAfterRound.ShouldStop)
                {
                    stopReason = AgentLoopStopReason.BudgetExhausted;
                    execState = AgentExecutionState.BudgetExhausted;
                    subAgentTerminalStatus = "budget_exhausted";
                    executionError = budgetAfterRound.Message;
                    finalMessage = budgetAfterRound.Message ?? "WorkUnit usage budget exhausted.";
                    _logger.LogWarning(
                        "[AgentExec:WorkUnitBudget] Stopped after LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cacheHit={CacheHitTokens} cost={Cost}",
                        request.SessionId,
                        round + 1,
                        budgetAfterRound.ErrorCode,
                        budgetAfterRound.InputTokens,
                        budgetAfterRound.OutputTokens,
                        budgetAfterRound.CacheHitTokens,
                        budgetAfterRound.Cost);
                    await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, ct));
                    break;
                }

                if (callIssue != PtcTurn.CallIssue.None)
                {
                    if (ptc!.TryScheduleCorrection(callIssue, round, maxRounds, _logger))
                    {
                        if (ptc.DeferredToolIds.Count > 0)
                            toolSpecChangedForNextRound |= CommitToolPromotion(request.SessionId, frozenTools,
                                loadedToolIds, llmTools, ptc.DeferredToolIds).IsExposureEpochChange;
                        loopCtx.Audit?.Retry();
                        continue;
                    }
                    execState = AgentExecutionState.Failed;
                    stopReason = AgentLoopStopReason.Failed;
                    executionError = finalMessage = ptc.RejectionMessage(callIssue);
                    break;
                }

                // Note: the LLM call (facade / legacy) and error handling
                // are now delegated to AgentExecutionLlmInvoker.
                llmSw.Stop();
                // Model output is execution data, not a diagnostic copy. Preserve it verbatim:
                // redaction here can corrupt JSON/tool decisions and prevents confidential tasks.
                var rawText = llmResp.Content ?? "{}";
                // The sub-agent inspector is an explicit execution-audit surface. Preserve the
                // provider's reasoning payload verbatim so operators can inspect what the model
                // actually returned; only bound the event size below.
                var rawReasoning = llmResp.ReasoningContent ?? "";
                ReportMeaningfulProgress(
                    request,
                    "llm.completed",
                    rawText + "\u001f" + string.Join(
                        "\u001e",
                        llmResp.ToolCalls?.Select(call => $"{call.Name}:{call.ArgumentsJson}") ?? []));
                const int subAgentMessagePreviewLimit = 2048;
                const int subAgentReasoningPreviewLimit = 4096;
                await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.llm.completed", new
                {
                    sub_agent_id = request.SessionId,
                    round = round + 1,
                    duration_ms = llmSw.ElapsedMilliseconds,
                    prompt_tokens = usage?.PromptTokens,
                    completion_tokens = usage?.CompletionTokens,
                    total_tokens = usage?.TotalTokens,
                    cache_hit_tokens = usage?.PromptCacheHitTokens,
                    cache_miss_tokens = usage?.PromptCacheMissTokens,
                    tool_call_count = llmResp.ToolCalls?.Count ?? 0,
                    message_preview = Truncate(rawText, subAgentMessagePreviewLimit),
                    message_truncated = rawText.Length > subAgentMessagePreviewLimit,
                    reasoning_available = !string.IsNullOrWhiteSpace(rawReasoning),
                    reasoning_chars = rawReasoning.Length,
                    reasoning_preview = Truncate(rawReasoning, subAgentReasoningPreviewLimit),
                    reasoning_truncated = rawReasoning.Length > subAgentReasoningPreviewLimit,
                });

                _logger.LogInformation(
                    "[AgentExec] LLM round={Round}/{Max} session={Session} elapsed={Ms}ms",
                    round + 1, maxRounds, request.SessionId, llmSw.ElapsedMilliseconds);

                // 优先走 function-call 闭环：Assistant(tool_calls) -> Tool(result) -> 下一轮
                if (llmResp.ToolCalls is { Count: > 0 })
                {
                    var toolRoundMessages = new List<ChatMessage>
                    {
                        new(
                            ChatRole.Assistant,
                            rawText,
                            ToolCalls: llmResp.ToolCalls,
                            ReasoningContent: llmResp.ReasoningContent,
                            ContinuationState: llmResp.ContinuationState),
                    };

                    noProgressCount = 0;
                    foreach (var call in llmResp.ToolCalls)
                    {
                        loopCtx.Audit?.Guard("max_tool_calls", totalToolCalls >= maxToolCallsTotal);
                        if (totalToolCalls >= maxToolCallsTotal)
                        {
                            if (subAgentBudget is not null)
                            {
                                // 工具调用硬上限已用尽：与轮次/时间耗尽语义统一，进入收尾宽限窗口
                                // （可续跑 BudgetExhausted），而不是直接 Failed。阻止本次及剩余工具执行；
                                // 下一轮循环边界处 SubAgentBudgetLifecycle 会以 cause="tools" 注入收尾提示。
                                _logger.LogWarning(
                                    "[AgentExec] MaxToolCallsTotal={Max} reached session={Session} entering cleanup grace",
                                    maxToolCallsTotal, request.SessionId);
                                toolRoundMessages.Add(new ChatMessage(
                                    ChatRole.Tool,
                                    $"[SYSTEM] 工具调用预算已用尽（{maxToolCallsTotal} 次）。" +
                                    "系统已进入收尾宽限窗口，本工具及后续工具调用将不再执行。" +
                                    "请立即停止扩展任务、保存可恢复现场，并输出阶段性报告（SUMMARY、CHANGES、EVIDENCE、RISKS、BLOCKERS）。",
                                    ToolCallId: call.Id));
                                break;
                            }

                            _logger.LogWarning(
                                "[AgentExec] MaxToolCallsTotal={Max} reached session={Session}",
                                maxToolCallsTotal, request.SessionId);
                            executionError ??= $"Maximum tool calls reached ({maxToolCallsTotal}) before a final response.";
                            stopReason = AgentLoopStopReason.MaxRoundsReached;
                            execState = AgentExecutionState.Failed;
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
                        var safeToolArgs = await _keyVaultService.StripAsync(toolArgsJson, ct);

                        var repeatKey = $"{canonicalCall.Name}|{toolArgsJson}";
                        toolRepeatMap.TryGetValue(repeatKey, out var repeatCount);
                        loopCtx.Audit?.Guard("same_tool_repeat", repeatCount >= _guardrails.MaxSameToolRepeat);
                        if (repeatCount >= _guardrails.MaxSameToolRepeat)
                        {
                            toolRoundMessages.Add(new ChatMessage(ChatRole.Tool,
                                $"Tool '{canonicalCall.Name}' blocked: repeated identical arguments {repeatCount} times.",
                                ToolCallId: call.Id));
                            continue;
                        }
                        toolRepeatMap[repeatKey] = repeatCount + 1;

                        if (ptc is null) totalToolCalls++;
                        await FireHooksAsync(h => h.OnToolCallAsync(loopCtx, round, canonicalCall.Name, safeToolArgs, ct));
                        ReportLiveness(request, $"tool.started:{canonicalCall.Name}");
                        var subAgentToolSw = System.Diagnostics.Stopwatch.StartNew();
                        loopCtx.Audit?.BeginTool(canonicalCall.Name);
                        var subAgentToolArgsHash = ComputeSha256Hash(toolArgsJson ?? "");
                        await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.tool.started", new
                        {
                            sub_agent_id = request.SessionId,
                            round = round + 1,
                            tool_call_id = call.Id,
                            tool_name = canonicalCall.Name,
                            args_hash = subAgentToolArgsHash,
                            arguments_preview = Truncate(safeToolArgs, 1024),
                            arguments_truncated = safeToolArgs.Length > 1024,
                            tool_call_index = totalToolCalls,
                        });

                        // 统一 Tool 执行服务已经按 CapabilityPolicy 做模板授权门控。
                        // 仅 legacy fallback 保留旧的用户确认占位逻辑，避免非流式路径绕过新工具注册表。
                        var skill = _skillRuntime.TryGetSkill(canonicalCall.Name);
                        SkillResult skillResult;
                        TokenUsageDto? delegatedUsage = null;
                        var delegatedBudgetShouldStop = false;
                        string? delegatedBudgetMessage = null;
                        var executionBlocked = DenyGuestToolCall(
                                request.Origin,
                                canonicalCall.Name,
                                out skillResult,
                                request.ConfigurationAgentInstanceId ?? instance.AgentInstanceId)
                            || failedToolCallTracker.TryCreateBlockedResult(repeatKey, out skillResult);
                        if (!executionBlocked
                            && _toolInvocationService is null
                            && skill is not null
                            && !await CheckToolPermissionAsync(skill, request.SessionId, ct))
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
                                if (_toolInvocationService is not null)
                                {
                                    var invocation = new PuddingCode.Runtime.ToolInvocationRequest
                                    {
                                        WorkspaceId = request.WorkspaceId,
                                        SessionId = request.SessionId,
                                        AgentInstanceId = instance.AgentInstanceId,
                                        ConfigurationAgentInstanceId =
                                            request.ConfigurationAgentInstanceId ?? instance.AgentInstanceId,
                                        WorkingDirectory = request.WorkingDirectory,
                                        AgentTemplateId = request.AgentTemplateId,
                                        InboundMessageId = request.MessageId,
                                        ToolCallId = call.Id,
                                        ToolName = canonicalCall.Name,
                                        ArgumentsJson = toolArgsJson,
                                        CapabilityPolicy = effectiveCapability,
                                        DiscoverableToolIds = frozenTools.DiscoverableToolIds,
                                        Trace = execTrace,
                                        ExecutionIdentity = request.ExecutionIdentity,
                                        ExecutionDeadlineUtc = request.ExecutionDeadlineUtc,
                                        DelegationDepth = request.DelegationDepth,
                                        MaxDelegationDepth = request.MaxDelegationDepth,
                                        AllowSubDelegation = request.AllowSubDelegation,
                                        RoleInPlan = request.RoleInPlan,
                                        UsageBudget = usageBudgetTracker.CreateRemainingBudget(),
                                        ExecutionResources = usageBudgetTracker.Resources,
                                        ActiveTask = request.ActiveTask,
                                        CallerLlmSnapshot = request.CallerLlmSnapshot,
                                    };
                                    var toolResult = ptc is null
                                        ? await _toolInvocationService.InvokeAsync(invocation, ct)
                                        : await ptc.InvokeAsync(invocation, failedToolCallTracker, toolRepeatMap,
                                            _guardrails.MaxSameToolRepeat, ct);
                                    if (ptc is not null) totalToolCalls = ptc.Used;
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
                                    skillResult = await _skillRuntime.InvokeAsync(
                                        canonicalCall.Name,
                                        new SkillInvokeRequest
                                        {
                                            AgentInstanceId = instance.AgentInstanceId,
                                            WorkspaceId = request.WorkspaceId,
                                            SessionId = request.SessionId,
                                            Input = ExtractInputFromJson(toolArgsJson),
                                            Parameters = ExtractParametersFromJson(toolArgsJson),
                                        },
                                        effectiveCapability,
                                        ct);
                                }
                                toolSw.Stop();
                                var toolArgsHash = ComputeSha256Hash(toolArgsJson ?? "");
                                if (skillResult.Success)
                                {
                                    await RecordActivityAsync(
                                        execTrace,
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
                                            ["session_id"] = request.SessionId,
                                        },
                                        error: null,
                                        ct: CancellationToken.None);
                                    await RecordToolMetricAsync(
                                        execTrace,
                                        canonicalCall.Name,
                                        call.Id,
                                        instance.AgentInstanceId,
                                        request.SessionId,
                                        round,
                                        totalToolCalls,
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
                                    await RecordActivityAsync(
                                        execTrace,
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
                                            ["error_message"] = Truncate(skillResult.Error ?? "", 500),
                                            ["session_id"] = request.SessionId,
                                        },
                                        error: new Exception(skillResult.Error),
                                        ct: CancellationToken.None);
                                    await RecordToolMetricAsync(
                                        execTrace,
                                        canonicalCall.Name,
                                        call.Id,
                                        instance.AgentInstanceId,
                                        request.SessionId,
                                        round,
                                        totalToolCalls,
                                        toolStartedAt,
                                        toolSw.ElapsedMilliseconds,
                                        RuntimeActivityStatuses.Failed,
                                        toolArgsJson,
                                        safeToolArgs,
                                        skillResult,
                                        error: null,
                                        ct: CancellationToken.None);
                                }
                                _logger.LogInformation(
                                    "[AgentExec:ToolAudit] Tool={ToolName} Success={Success} DurationMs={DurationMs} ArgsHash={ArgsHash} OutputLen={OutputLen} Session={SessionId}",
                                    canonicalCall.Name, skillResult.Success, toolSw.ElapsedMilliseconds, toolArgsHash,
                                    skillResult.Output?.Length ?? 0, request.SessionId);
                            }
                            catch (Exception ex)
                            {
                                toolSw.Stop();
                                var toolArgsHash = ComputeSha256Hash(toolArgsJson ?? "");
                                await RecordActivityAsync(
                                    execTrace,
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
                                        ["error_message"] = BuildToolExceptionDetail(ex, 500),
                                        ["session_id"] = request.SessionId,
                                    },
                                    error: ex,
                                    ct: CancellationToken.None);
                                await RecordToolMetricAsync(
                                    execTrace,
                                    canonicalCall.Name,
                                    call.Id,
                                    instance.AgentInstanceId,
                                    request.SessionId,
                                    round,
                                    totalToolCalls,
                                    toolStartedAt,
                                    toolSw.ElapsedMilliseconds,
                                    RuntimeActivityStatuses.Failed,
                                    toolArgsJson,
                                    safeToolArgs,
                                    result: null,
                                    error: ex,
                                    ct: CancellationToken.None);
                                _logger.LogError(ex,
                                    "[AgentExec:ToolAudit] Tool={ToolName} Exception DurationMs={DurationMs} ArgsHash={ArgsHash} Session={SessionId}",
                                    canonicalCall.Name, toolSw.ElapsedMilliseconds, toolArgsHash, request.SessionId);
                                ObserveToolExecutionFacts(
                                    canonicalCall.Name,
                                    success: false,
                                    output: null,
                                    error: BuildExceptionError(ex),
                                    ref toolFailureCount,
                                    ref trailingToolFailureCount,
                                    ref toolOutputTruncatedCount,
                                    ref toolOutputChars,
                                    ref firstToolFailureSummary);
                                subAgentToolSw.Stop();
                                await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.tool.failed", new
                                {
                                    sub_agent_id = request.SessionId,
                                    round = round + 1,
                                    tool_call_id = call.Id,
                                    tool_name = canonicalCall.Name,
                                    success = false,
                                    duration_ms = subAgentToolSw.ElapsedMilliseconds,
                                    args_hash = subAgentToolArgsHash,
                                    output_length = 0,
                                    error = BuildToolExceptionDetail(ex, 500),
                                    tool_call_index = totalToolCalls,
                                });
                                if (_subAgentRunStore is not null && subAgentRunId is not null)
                                {
                                    await _subAgentRunStore.AppendToolAuditAsync(
                                        subAgentRunId,
                                        new SubAgentToolAuditEntry
                                        {
                                            ToolCallId = call.Id,
                                            ToolName = canonicalCall.Name,
                                            ArgsHash = subAgentToolArgsHash,
                                            Success = false,
                                            DurationMs = subAgentToolSw.ElapsedMilliseconds,
                                            OutputLength = 0,
                                            ErrorMessage = BuildToolExceptionDetail(ex, 500),
                                        },
                                        CancellationToken.None);
                                }
                                throw;
                            }
                        }
                        if (!executionBlocked)
                            skillResult = failedToolCallTracker.Observe(repeatKey, skillResult);
                        else
                            await RecordToolMetricAsync(
                                execTrace,
                                canonicalCall.Name,
                                call.Id,
                                instance.AgentInstanceId,
                                request.SessionId,
                                round,
                                totalToolCalls,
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
                            var delegatedBudget = usageBudgetTracker.RecordDelegatedUsage(delegatedUsage);
                            delegatedBudgetShouldStop = delegatedBudget.ShouldStop;
                            delegatedBudgetMessage = delegatedBudget.Message;
                        }

                        ObserveToolExecutionFacts(
                            canonicalCall.Name,
                            skillResult.Success,
                            skillResult.Output,
                            skillResult.Error,
                            ref toolFailureCount,
                            ref trailingToolFailureCount,
                            ref toolOutputTruncatedCount,
                            ref toolOutputChars,
                            ref firstToolFailureSummary);
                        // 工具曝光预算的 LRU 依据：实际执行过的工具优先保留在下一轮可见集。
                        _sessionManager.TouchToolUsage(request.SessionId, canonicalCall.Name);
                        subAgentToolSw.Stop();
                        turnTimings.RegisterToolCall(subAgentToolSw.ElapsedMilliseconds);
                        loopCtx.Audit?.Tool(canonicalCall.Name, toolArgsJson, skillResult, executionBlocked);
                        var safeSubAgentToolOutput = string.IsNullOrEmpty(skillResult.Output)
                            ? skillResult.Output ?? ""
                            : await _keyVaultService.StripAsync(skillResult.Output, ct);
                        var safeToolError = string.IsNullOrWhiteSpace(skillResult.Error)
                            ? skillResult.Error
                            : await _keyVaultService.StripAsync(skillResult.Error, ct);
                        ReportMeaningfulProgress(
                            request,
                            $"tool.completed:{canonicalCall.Name}",
                            $"{canonicalCall.Name}\u001f{safeToolArgs}\u001f{safeSubAgentToolOutput}\u001f{safeToolError}");

                        await TryAppendSubAgentEventAsync(
                            subAgentRunId,
                            skillResult.Success
                                ? "subagent.tool.completed"
                                : "subagent.tool.failed",
                            new
                            {
                                sub_agent_id = request.SessionId,
                                round = round + 1,
                                tool_call_id = call.Id,
                                tool_name = canonicalCall.Name,
                                success = skillResult.Success,
                                duration_ms = subAgentToolSw.ElapsedMilliseconds,
                                args_hash = subAgentToolArgsHash,
                                output_length = skillResult.Output?.Length ?? 0,
                                output_preview = Truncate(safeSubAgentToolOutput, 2048),
                                output_truncated = safeSubAgentToolOutput.Length > 2048,
                                error = string.IsNullOrWhiteSpace(safeToolError)
                                    ? null
                                    : Truncate(safeToolError, 500),
                                tool_call_index = totalToolCalls,
                            });
                        if (_subAgentRunStore is not null && subAgentRunId is not null)
                        {
                            await _subAgentRunStore.AppendToolAuditAsync(
                                subAgentRunId,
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
                                        : Truncate(safeToolError, 500),
                                },
                                CancellationToken.None);
                        }

                        await FireHooksAsync(h => h.OnToolResultAsync(loopCtx, round, canonicalCall.Name, skillResult, ct));
                        // 变换链：Hook 可以改写结果（如追加用法提示）。只在此处生效，不改核心或工具实现。
                        skillResult = await FireToolResultTransformersAsync(loopCtx, round, canonicalCall.Name, safeToolArgs, skillResult, ct);

                        SearchToolsTelemetry.RecordToolCalled(request.SessionId, canonicalCall.Name, _logger);
                        var newlyLoadedToolCount = ToolExposurePlanner.RegisterSearchResult(
                            canonicalCall.Name,
                            skillResult.Success,
                            skillResult.Output,
                            loadedToolIds,
                            allLlmTools,
                            out var newlyLoadedToolIds,
                        out var unavailableToolIds);
                        if (newlyLoadedToolCount == 0 && unavailableToolIds.Count > 0)
                        {
                            // 目录里有、可曝光集里没有：不静默。这条日志是「加载了却看不见」的唯一线索。
                            _logger.LogWarning(
                                "[AgentExec:ToolDiscovery] Search matched but not exposable session={Session} unavailable={Unavailable} availableCount={AvailableCount}",
                                request.SessionId,
                                string.Join(",", unavailableToolIds),
                                allLlmTools.Count);
                        }
                        if (newlyLoadedToolCount > 0)
                        {
                            var promotion = CommitToolPromotion(request.SessionId, frozenTools,
                                loadedToolIds, llmTools, newlyLoadedToolIds);
                            // C01-B AC6：轮边界提交 —— 曝光集合变化或一次性排序策略 epoch 都要求下一轮重建形状。
                            toolSpecChangedForNextRound |= promotion.IsExposureEpochChange;
                            _logger.LogInformation(
                                "[AgentExec:ToolDiscovery] Loaded {AddedCount} and promoted {PromotedCount} tool definition(s) for next LLM round session={Session} visibleToolCount={VisibleToolCount} exposureRevision={ExposureRevision} changeReason={ChangeReason} loadedTools={LoadedTools}",
                                newlyLoadedToolCount,
                                promotion.PromotedToolCount,
                                request.SessionId,
                                llmTools.Count,
                                promotion.ExposureRevision,
                                promotion.ChangeReason,
                                SummarizeToolNames(loadedToolIds));
                        }
                        var toolDiscoveryStalled = toolDiscoveryLoopTracker.Observe(canonicalCall.Name);

                        var toolPayloadRaw = skillResult.Success
                            ? $"✅ Tool '{canonicalCall.Name}' succeeded (exit={skillResult.ExitCode}):\n{skillResult.Output}"
                            : BuildToolFailurePayload(canonicalCall.Name, skillResult, request.SessionId, isPermissionError:
                                skillResult.Error?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true ||
                                skillResult.Error?.Contains("not allowed", StringComparison.OrdinalIgnoreCase) == true ||
                                skillResult.Error?.Contains("rejected", StringComparison.OrdinalIgnoreCase) == true);
                        var toolPayload = await ToolResultContextPolicy.MaterializeAsync(
                            toolPayloadRaw,
                            request.WorkingDirectory,
                            request.SessionId,
                            canonicalCall.Name,
                            call.Id,
                            _logger,
                            ct, loopCtx.Audit);

                        toolRoundMessages.Add(new ChatMessage(ChatRole.Tool, toolPayload, ToolCallId: call.Id,
                            ContentParts: skillResult.ContentParts));
                        loopCtx.CostFeedback?.RecordTool(toolRoundMessages[^1], subAgentToolSw.Elapsed, delegatedUsage);

                        _journal.Record(request.SessionId, new TurnRecord
                        {
                            Round = round,
                            StartedAt = turnStart,
                            CompletedAt = DateTimeOffset.UtcNow,
                            Status = "CONTINUE",
                            MessageSummary = Truncate(rawText, 512),
                            ToolName = canonicalCall.Name,
                            ToolArgs = safeToolArgs,
                            ToolSuccess = skillResult.Success,
                            ToolError = safeToolError,
                        });
                        loopCtx.Audit?.Guard("usage_budget", delegatedBudgetShouldStop);
                        if (delegatedBudgetShouldStop)
                        {
                            executionError = delegatedBudgetMessage
                                ?? "WorkUnit usage budget exhausted by delegated execution.";
                            finalMessage = executionError;
                            stopReason = AgentLoopStopReason.BudgetExhausted;
                            execState = AgentExecutionState.BudgetExhausted;
                            subAgentTerminalStatus = "budget_exhausted";
                            _logger.LogWarning(
                                "[AgentExec:WorkUnitBudget] Stopped buffered execution after delegated tool session={Session} round={Round} input={InputTokens} output={OutputTokens}",
                                request.SessionId,
                                round + 1,
                                delegatedUsage?.PromptTokens,
                                delegatedUsage?.CompletionTokens);
                            break;
                        }
                        loopCtx.Audit?.Guard("tool_discovery", toolDiscoveryStalled);
                        if (toolDiscoveryStalled)
                        {
                            executionError = BuildToolDiscoveryStalledMessage(
                                toolDiscoveryLoopTracker.ConsecutiveCalls);
                            finalMessage = executionError;
                            stopReason = AgentLoopStopReason.Failed;
                            execState = AgentExecutionState.Failed;
                            subAgentTerminalStatus = "failed";
                            _logger.LogError(
                                "[AgentExec:ToolDiscovery] {Error} session={Session} round={Round}",
                                executionError,
                                request.SessionId,
                                round + 1);
                            await TryAppendSubAgentEventAsync(
                                subAgentRunId,
                                "subagent.tool_discovery.stalled",
                                new
                                {
                                    sub_agent_id = request.SessionId,
                                    round = round + 1,
                                    consecutive_search_tools = toolDiscoveryLoopTracker.ConsecutiveCalls,
                                    visible_tool_count = llmTools.Count,
                                    loaded_tool_count = loadedToolIds.Count,
                                });
                            break;
                        }
                    }

                    if (execState != AgentExecutionState.Running)
                        break;

                    // History is a provider protocol document. Publish the
                    // assistant tool-call batch and all matching results as one
                    // atomic unit so cancellation/guardrail failures cannot
                    // expose a half-written round to the next execution.
                    history.AddRange(toolRoundMessages);
                    if (ptc?.StopMessage is { } stopMessage)
                    {
                        execState = AgentExecutionState.Failed;
                        stopReason = AgentLoopStopReason.Failed;
                        executionError = finalMessage = stopMessage;
                        break;
                    }
                    await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.round.completed", new
                    {
                        sub_agent_id = request.SessionId,
                        round = round + 1,
                        status = "continue",
                        tool_calls = totalToolCalls,
                    });
                    progressReportState = await TryPlanSubAgentProgressReportAsync(
                        subAgentRunId, request.SessionId, round + 1, totalToolCalls, progressReportState);
                    continue;
                }

                history.Add(new ChatMessage(ChatRole.Assistant, rawText,
                    ReasoningContent: llmResp.ReasoningContent,
                    ContinuationState: llmResp.ContinuationState) { SourceTurnId = request.ExecutionIdentity?.TurnId });

                // Steering may arrive while the model is producing what would otherwise be
                // the final response. Consume it at this safe boundary and keep the same Turn
                // alive for one more model request instead of leaking it into a later Turn.
                if (round < maxRounds - 1)
                {
                    var lateSteeringCount = await TryInjectSteeringMessageAsync(
                        request,
                        instance.AgentInstanceId,
                        history,
                        round,
                        execTrace,
                        ct);
                    loopCtx.Audit?.Steering(lateSteeringCount);
                    if (lateSteeringCount > 0)
                    {
                        _journal.Record(request.SessionId, new TurnRecord
                        {
                            Round = round,
                            StartedAt = turnStart,
                            CompletedAt = DateTimeOffset.UtcNow,
                            Status = "CONTINUE",
                            MessageSummary = $"Applied {lateSteeringCount} late steering message(s).",
                        });
                        _logger.LogInformation(
                            "[AgentExec:Steering] Continuing after {Count} late steering message(s) session={Session} round={Round}",
                            lateSteeringCount,
                            request.SessionId,
                            round + 1);
                        continue;
                    }
                }

                var loopResp = AgentLoopResponse.Parse(rawText);
                finalMessage = loopResp.Message ?? rawText;
                if (expectedOutputTracker.ShouldAutoComplete(loopResp, finalMessage))
                {
                    loopResp = new AgentLoopResponse
                    {
                        Status = "DONE",
                        Message = finalMessage,
                        Meta = new AgentLoopMeta
                        {
                            Reason = "Runtime accepted an unstructured response that satisfied the expected output contract.",
                            Confidence = 1,
                        },
                    };
                    _logger.LogInformation(
                        "[AgentExec] Promoted contract-complete plain output to DONE session={Session} round={Round}",
                        request.SessionId,
                        round + 1);
                    await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.output_contract.completed", new
                    {
                        sub_agent_id = request.SessionId,
                        round = round + 1,
                        completion_source = "canonical_plain_text",
                    });
                }
                else
                {
                    expectedOutputTracker.Observe(finalMessage);
                }

                await FireHooksAsync(h => h.OnRoundCompleteAsync(loopCtx, round, loopResp, ct));
                await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.round.completed", new
                {
                    sub_agent_id = request.SessionId,
                    round = round + 1,
                    status = loopResp.Status,
                    tool_calls = totalToolCalls,
                });
                progressReportState = await TryPlanSubAgentProgressReportAsync(
                    subAgentRunId, request.SessionId, round + 1, totalToolCalls, progressReportState);

                // ── CompletionPolicy 裁决 ─────────────────────────────
                var verdict = _completionPolicy.Evaluate(
                    loopCtx, loopResp, _journal.GetTurns(request.SessionId),
                    ct.IsCancellationRequested,
                    _controlRegistry.IsFrozen(request.SessionId));

                if (verdict == CompletionVerdict.Completed)
                {
                    if (expectedOutputTracker.RestoreIfFinalIsIncomplete(ref finalMessage))
                    {
                        _logger.LogWarning(
                            "[AgentExec] Restored prior contract-complete output session={Session} round={Round}",
                            request.SessionId,
                            round + 1);
                    }

                    _journal.Record(request.SessionId, new TurnRecord
                    {
                        Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                        Status = "DONE", MessageSummary = Truncate(finalMessage, 512),
                    });
                    stopReason = AgentLoopStopReason.Done;
                    execState  = AgentExecutionState.Completed;
                    _logger.LogInformation(
                        "[AgentExec] DONE round={Round} session={Session}", round + 1, request.SessionId);
                    await FireHooksAsync(h => h.OnCompletedAsync(loopCtx, finalMessage, ct));

                    // goal 续跑（默认关）：模型说完成，但目标仍 active/armed 且账本还有余量 → 再来一轮。
                    // 判定与轮次记账都在 GoalContinuationGate 里；关闭时本分支不成立，行为与改动前等价。
                    if (GoalContinuationGate.TryContinue(request.SessionId, round, out var goalRound))
                    {
                        _logger.LogInformation(
                            "[AgentExec:GoalContinue] round={Round} goalRound={GoalRound} session={Session}",
                            round + 1, goalRound, request.SessionId);
                        _journal.Record(request.SessionId, new TurnRecord
                        {
                            Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                            Status = "GOAL_CONTINUE", MessageSummary = Truncate(finalMessage, 512),
                        });
                        stopReason = AgentLoopStopReason.Done;
                        execState = AgentExecutionState.Running;
                        continue;
                    }

                    break;
                }

                if (verdict == CompletionVerdict.Waiting)
                {
                    _journal.Record(request.SessionId, new TurnRecord
                    {
                        Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                        Status = "WAIT", MessageSummary = Truncate(finalMessage, 512),
                    });
                    stopReason = AgentLoopStopReason.Waiting;
                    execState  = AgentExecutionState.WaitingEvent;

                    // 生成 ResumeAnchor，供 Controller 在条件命中后唤醒
                    resumeAnchorId = Guid.NewGuid().ToString("N");
                    _journal.SetAnchor(request.SessionId, new ResumeAnchor
                    {
                        AnchorId  = resumeAnchorId,
                        SessionId = request.SessionId,
                        CreatedAt = DateTimeOffset.UtcNow,
                        WaitType  = nameof(AgentExecutionState.WaitingEvent),
                        WaitReason = loopResp.Meta?.Reason,
                        LastRound = round,
                        TaskPlanId = request.TaskPlanId,
                        TaskNodeId = request.TaskNodeId,
                        ParentTaskNodeId = request.ParentTaskNodeId,
                        DelegationDepth = request.DelegationDepth,
                        MaxDelegationDepth = request.MaxDelegationDepth,
                        RoleInPlan = request.RoleInPlan,
                        AllowSubDelegation = request.AllowSubDelegation,
                        AllowAgentCreation = request.AllowAgentCreation,
                        AssignedObjective = request.AssignedObjective,
                        ExpectedOutputContract = request.ExpectedOutputContract,
                        ActiveTask = request.ActiveTask,
                    });
                    _logger.LogInformation(
                        "[AgentExec] WAIT round={Round} session={Session} reason={Reason} anchorId={AnchorId}",
                        round + 1, request.SessionId, loopResp.Meta?.Reason, resumeAnchorId);
                    _sessionManager.MarkWaitingEvent(request.SessionId);
                    await FireHooksAsync(h => h.OnWaitingAsync(loopCtx, loopResp, ct));
                    break;
                }

                if (verdict == CompletionVerdict.Failed)
                {
                    var failedReason = !string.IsNullOrWhiteSpace(loopResp.Meta?.Reason)
                        ? loopResp.Meta!.Reason!.Trim()
                        : (!string.IsNullOrWhiteSpace(finalMessage) && !string.Equals(finalMessage, "(no response)", StringComparison.Ordinal)
                            ? Truncate(finalMessage.Trim(), 500)
                            : "Agent signaled FAILED");
                    _journal.Record(request.SessionId, new TurnRecord
                    {
                        Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                        Status = "FAILED", MessageSummary = Truncate(finalMessage, 512),
                    });
                    executionError = failedReason;
                    stopReason = AgentLoopStopReason.Failed;
                    execState  = AgentExecutionState.Failed;
                    _logger.LogWarning(
                        "[AgentExec] FAILED round={Round} session={Session} reason={Reason}",
                        round + 1, request.SessionId, failedReason);
                    await FireHooksAsync(h => h.OnFailedAsync(
                        loopCtx, failedReason, null, ct));
                    break;
                }

                if (verdict == CompletionVerdict.Cancelled)
                {
                    _journal.Record(request.SessionId, new TurnRecord
                    {
                        Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                        Status = "CANCELLED",
                    });
                    stopReason = AgentLoopStopReason.Cancelled;
                    execState  = AgentExecutionState.Cancelled;
                    await FireHooksAsync(h => h.OnCancelledAsync(loopCtx, ct));
                    break;
                }

                // ── CONTINUE：执行工具调用（可选）────────────────────────
                string? toolName    = loopResp.Tool?.Name;
                string? toolArgs    = null;
                bool?   toolSuccess = null;
                string? toolError   = null;

                if (!string.IsNullOrEmpty(toolName))
                {
                    if (ptc is not null)
                    {
                        execState = AgentExecutionState.Failed;
                        stopReason = AgentLoopStopReason.Failed;
                        executionError = finalMessage = PtcTurn.InvalidCall;
                        break;
                    }
                    noProgressCount = 0; // 有工具调用，重置无进展计数
                    // 检查点 C：总工具调用次数上限
                    loopCtx.Audit?.Guard("max_tool_calls", totalToolCalls >= maxToolCallsTotal);
                    if (totalToolCalls >= maxToolCallsTotal)
                    {
                        if (subAgentBudget is not null)
                        {
                            // 工具调用硬上限已用尽：与轮次/时间耗尽语义统一，进入收尾宽限窗口
                            // （可续跑 BudgetExhausted），而不是直接 Failed。阻止本次工具执行；
                            // 下一轮循环边界处 SubAgentBudgetLifecycle 会以 cause="tools" 注入收尾提示。
                            _logger.LogWarning(
                                "[AgentExec] MaxToolCallsTotal={Max} reached session={Session} entering cleanup grace",
                                maxToolCallsTotal, request.SessionId);
                            history.Add(new ChatMessage(ChatRole.User,
                                $"[SYSTEM] 工具调用预算已用尽（{maxToolCallsTotal} 次）。" +
                                "系统已进入收尾宽限窗口，后续工具调用将不再执行。" +
                                "请立即停止扩展任务、保存可恢复现场，并输出阶段性报告（SUMMARY、CHANGES、EVIDENCE、RISKS、BLOCKERS）。"));
                            _journal.Record(request.SessionId, new TurnRecord
                            {
                                Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                                Status = "CONTINUE", MessageSummary = Truncate(finalMessage, 512),
                                ToolName = toolName, ToolArgs = toolArgs,
                                ToolSuccess = false, ToolError = "MaxToolCallsTotal reached (cleanup grace)",
                            });
                            continue;
                        }

                        _logger.LogWarning(
                            "[AgentExec] MaxToolCallsTotal={Max} reached session={Session}",
                            maxToolCallsTotal, request.SessionId);
                        executionError ??= $"Maximum tool calls reached ({maxToolCallsTotal}) before a final response.";
                        await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, ct));
                        stopReason = AgentLoopStopReason.MaxRoundsReached;
                        execState  = AgentExecutionState.Failed;
                        break;
                    }

                    var argsJson = loopResp.Tool!.Args?.GetRawText() ?? "{}";
                    var toolArgsJson = ToolArgumentPolicy.ForDispatch(argsJson);
                    var compatibility = HarnessToolCompatibilityAdapter.Normalize(toolName, toolArgsJson);
                    toolName = compatibility.ToolName;
                    toolArgsJson = compatibility.ArgumentsJson;
                    toolArgs = await _keyVaultService.StripAsync(toolArgsJson, ct);

                    // 检查点 D：相同工具相同参数重复次数
                    var repeatKey = $"{toolName}|{toolArgsJson}";
                    toolRepeatMap.TryGetValue(repeatKey, out var repeatCount);
                    loopCtx.Audit?.Guard("same_tool_repeat", repeatCount >= _guardrails.MaxSameToolRepeat);
                    if (repeatCount >= _guardrails.MaxSameToolRepeat)
                    {
                        _logger.LogWarning(
                            "[AgentExec] Tool={Tool} repeated {Count}x session={Session}",
                            toolName, repeatCount, request.SessionId);
                        history.Add(new ChatMessage(ChatRole.User,
                            $"[SYSTEM] Tool '{toolName}' has been called with identical arguments {repeatCount} times. " +
                            "This approach is not progressing. Try a different approach, or output status=FAILED if unable to proceed."));
                        _journal.Record(request.SessionId, new TurnRecord
                        {
                            Round = round, StartedAt = turnStart, CompletedAt = DateTimeOffset.UtcNow,
                            Status = "CONTINUE", MessageSummary = Truncate(finalMessage, 512),
                            ToolName = toolName, ToolArgs = toolArgs,
                            ToolSuccess = false, ToolError = "MaxSameToolRepeat reached",
                        });
                        continue; // 给 LLM 机会换策略，不计入轮次工具调用
                    }
                    toolRepeatMap[repeatKey] = repeatCount + 1;

                    await FireHooksAsync(h => h.OnToolCallAsync(loopCtx, round, toolName, toolArgs, ct));
                    ReportLiveness(request, $"tool.started:{toolName}");
                    totalToolCalls++;
                    // 单工具（loopResp.Tool）分支与批量分支（llmResp.ToolCalls）是两条独立执行块；
                    // 这里补上与批量分支等价的观测事件，否则走这条分支的 run 在事件流里看不到任何工具。
                    await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.tool.started", new
                    {
                        sub_agent_id = request.SessionId,
                        round = round + 1,
                        // 同上：单工具分支无 provider 侧调用 id，靠 tool_call_index 配对。
                        tool_call_id = (string?)null,
                        tool_name = toolName,
                        args_hash = ComputeSha256Hash(toolArgsJson ?? ""),
                        arguments_preview = Truncate(toolArgs ?? "", 1024),
                        arguments_truncated = (toolArgs?.Length ?? 0) > 1024,
                        tool_call_index = totalToolCalls,
                    });

                    // 检查点 E：工具执行前再次检查取消
                    ct.ThrowIfCancellationRequested();

                    _logger.LogInformation(
                        "[AgentExec] ToolCall tool={Tool} round={Round} agent={Agent}",
                        toolName, round + 1, instance.AgentInstanceId);

                    var toolStartedAt2 = DateTimeOffset.UtcNow;
                    var toolSw2 = System.Diagnostics.Stopwatch.StartNew();
                    loopCtx.Audit?.BeginTool(toolName);
                    SkillResult skillResult;
                    TokenUsageDto? delegatedUsage = null;
                    try
                    {
                        var executionBlocked = DenyGuestToolCall(
                                request.Origin,
                                toolName,
                                out skillResult,
                                request.ConfigurationAgentInstanceId ?? instance.AgentInstanceId)
                            || failedToolCallTracker.TryCreateBlockedResult(repeatKey, out skillResult);
                        if (!executionBlocked && _toolInvocationService is not null)
                        {
                            var toolResult = await _toolInvocationService.InvokeAsync(new PuddingCode.Runtime.ToolInvocationRequest
                            {
                                WorkspaceId = request.WorkspaceId,
                                SessionId = request.SessionId,
                                AgentInstanceId = instance.AgentInstanceId,
                                ConfigurationAgentInstanceId =
                                    request.ConfigurationAgentInstanceId ?? instance.AgentInstanceId,
                                WorkingDirectory = request.WorkingDirectory,
                                AgentTemplateId = request.AgentTemplateId,
                                InboundMessageId = request.MessageId,
                                ToolCallId = toolName, // CONTINUE 路径没有独立 toolCallId
                                ToolName = toolName,
                                ArgumentsJson = toolArgsJson,
                                CapabilityPolicy = effectiveCapability,
                                DiscoverableToolIds = frozenTools.DiscoverableToolIds,
                                Trace = execTrace,
                                ExecutionIdentity = request.ExecutionIdentity,
                                ExecutionDeadlineUtc = request.ExecutionDeadlineUtc,
                                DelegationDepth = request.DelegationDepth,
                                MaxDelegationDepth = request.MaxDelegationDepth,
                                AllowSubDelegation = request.AllowSubDelegation,
                                RoleInPlan = request.RoleInPlan,
                                UsageBudget = usageBudgetTracker.CreateRemainingBudget(),
                                ExecutionResources = usageBudgetTracker.Resources,
                                ActiveTask = request.ActiveTask,
                                CallerLlmSnapshot = request.CallerLlmSnapshot,
                            }, ct);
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
                            skillResult = await _skillRuntime.InvokeAsync(
                                toolName,
                                new SkillInvokeRequest
                                {
                                    AgentInstanceId = instance.AgentInstanceId,
                                    WorkspaceId     = request.WorkspaceId,
                                    SessionId       = request.SessionId,
                                    Input           = ExtractInputFromJson(toolArgsJson),
                                    Parameters      = ExtractParametersFromJson(toolArgsJson),
                                },
                                effectiveCapability, ct);
                        }
                        if (!executionBlocked)
                            skillResult = failedToolCallTracker.Observe(repeatKey, skillResult);
                        toolSw2.Stop();
                        turnTimings.RegisterToolCall(toolSw2.ElapsedMilliseconds);
                        loopCtx.Audit?.Tool(toolName, toolArgsJson, skillResult, executionBlocked);
                        ReportMeaningfulProgress(
                            request,
                            $"tool.completed:{toolName}",
                            $"{toolName}\u001f{toolArgs}\u001f{skillResult.Output}\u001f{skillResult.Error}");
                        var toolArgsHash2 = ComputeSha256Hash(toolArgsJson ?? "");
                        if (skillResult.Success)
                        {
                            await RecordActivityAsync(
                                execTrace,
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
                                    ["session_id"] = request.SessionId,
                                },
                                error: null,
                                ct: CancellationToken.None);
                            await RecordToolMetricAsync(
                                execTrace,
                                toolName,
                                toolName,
                                instance.AgentInstanceId,
                                request.SessionId,
                                round,
                                totalToolCalls,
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
                            await RecordActivityAsync(
                                execTrace,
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
                                    ["error_message"] = Truncate(skillResult.Error ?? "", 500),
                                    ["session_id"] = request.SessionId,
                                },
                                error: new Exception(skillResult.Error),
                                ct: CancellationToken.None);
                            await RecordToolMetricAsync(
                                execTrace,
                                toolName,
                                toolName,
                                instance.AgentInstanceId,
                                request.SessionId,
                                round,
                                totalToolCalls,
                                toolStartedAt2,
                                toolSw2.ElapsedMilliseconds,
                                RuntimeActivityStatuses.Failed,
                                toolArgsJson,
                                toolArgs,
                                skillResult,
                                error: null,
                                ct: CancellationToken.None);
                        }
                        _logger.LogInformation(
                            "[AgentExec:ToolAudit] Tool={ToolName} Success={Success} DurationMs={DurationMs} ArgsHash={ArgsHash} OutputLen={OutputLen} Session={SessionId}",
                            toolName, skillResult.Success, toolSw2.ElapsedMilliseconds, toolArgsHash2,
                            skillResult.Output?.Length ?? 0, request.SessionId);
                    }
                    catch (Exception ex)
                    {
                        toolSw2.Stop();
                        var toolArgsHash2 = ComputeSha256Hash(toolArgsJson ?? "");
                        // 异常也必须留下终态事件：否则事件流里只有 started，
                        // 下游会把这次调用当成“仍在进行”。
                        await TryAppendSubAgentEventAsync(subAgentRunId, "subagent.tool.failed", new
                        {
                            sub_agent_id = request.SessionId,
                            round = round + 1,
                            tool_call_id = (string?)null,
                            tool_name = toolName,
                            success = false,
                            duration_ms = toolSw2.ElapsedMilliseconds,
                            args_hash = toolArgsHash2,
                            error = BuildToolExceptionDetail(ex, 500),
                            tool_call_index = totalToolCalls,
                        });
                        await RecordActivityAsync(
                            execTrace,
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
                                ["error_message"] = BuildToolExceptionDetail(ex, 500),
                                ["session_id"] = request.SessionId,
                            },
                            error: ex,
                            ct: CancellationToken.None);
                        await RecordToolMetricAsync(
                            execTrace,
                            toolName,
                            toolName,
                            instance.AgentInstanceId,
                            request.SessionId,
                            round,
                            totalToolCalls,
                            toolStartedAt2,
                            toolSw2.ElapsedMilliseconds,
                            RuntimeActivityStatuses.Failed,
                            toolArgsJson,
                            toolArgs,
                            result: null,
                            error: ex,
                            ct: CancellationToken.None);
                        _logger.LogError(ex,
                            "[AgentExec:ToolAudit] Tool={ToolName} Exception DurationMs={DurationMs} ArgsHash={ArgsHash} Session={SessionId}",
                            toolName, toolSw2.ElapsedMilliseconds, toolArgsHash2, request.SessionId);
                        ObserveToolExecutionFacts(
                            toolName,
                            success: false,
                            output: null,
                            error: BuildExceptionError(ex),
                            ref toolFailureCount,
                            ref trailingToolFailureCount,
                            ref toolOutputTruncatedCount,
                            ref toolOutputChars,
                            ref firstToolFailureSummary);
                        throw;
                    }

                    ObserveToolExecutionFacts(
                        toolName,
                        skillResult.Success,
                        skillResult.Output,
                        skillResult.Error,
                        ref toolFailureCount,
                        ref trailingToolFailureCount,
                        ref toolOutputTruncatedCount,
                        ref toolOutputChars,
                        ref firstToolFailureSummary);
                    // 工具曝光预算的 LRU 依据：实际执行过的工具优先保留在下一轮可见集。
                    _sessionManager.TouchToolUsage(request.SessionId, toolName);

                    toolSuccess = skillResult.Success;
                    toolError = skillResult.Error;

                    var safeSingleToolOutput = skillResult.Output is null
                        ? ""
                        : await _keyVaultService.StripAsync(skillResult.Output, ct);
                    await TryAppendSubAgentEventAsync(
                        subAgentRunId,
                        skillResult.Success ? "subagent.tool.completed" : "subagent.tool.failed",
                        new
                        {
                            sub_agent_id = request.SessionId,
                            round = round + 1,
                            // 这条分支的 AgentLoopToolCall 只有 Name/Args，没有 provider 侧调用 id；
                            // 显式置 null 而不伪造 id，成对关系靠 tool_call_index（run 内唯一）建立。
                            tool_call_id = (string?)null,
                            tool_name = toolName,
                            success = skillResult.Success,
                            duration_ms = toolSw2.ElapsedMilliseconds,
                            args_hash = ComputeSha256Hash(toolArgsJson ?? ""),
                            output_length = skillResult.Output?.Length ?? 0,
                            output_preview = Truncate(safeSingleToolOutput, 2048),
                            output_truncated = safeSingleToolOutput.Length > 2048,
                            error = string.IsNullOrWhiteSpace(skillResult.Error)
                                ? null
                                : Truncate(skillResult.Error, 500),
                            tool_call_index = totalToolCalls,
                        });

                    // 与批量块对齐：单工具分支同样写工具审计，否则这条路径上 tools.jsonl 恒空。
                    // AgentLoopToolCall 无 provider 侧 id，用 auto- 前缀的确定性 id，避免被误认为调用方给的 id。
                    if (subAgentRunId is not null && _subAgentRunStore is not null)
                    {
                        await _subAgentRunStore.AppendToolAuditAsync(
                            subAgentRunId,
                            new SubAgentToolAuditEntry
                            {
                                ToolCallId = $"auto-{totalToolCalls}",
                                ToolName = toolName,
                                ArgsHash = ComputeSha256Hash(toolArgsJson ?? ""),
                                Success = skillResult.Success,
                                DurationMs = toolSw2.ElapsedMilliseconds,
                                OutputLength = skillResult.Output?.Length ?? 0,
                                ErrorMessage = string.IsNullOrWhiteSpace(skillResult.Error)
                                    ? null
                                    : Truncate(skillResult.Error, 500),
                            },
                            CancellationToken.None);
                    }

                    await FireHooksAsync(h => h.OnToolResultAsync(loopCtx, round, toolName, skillResult, ct));
                        // 变换链：Hook 可以改写结果（如追加用法提示）。只在此处生效，不改核心或工具实现。
                        skillResult = await FireToolResultTransformersAsync(loopCtx, round, toolName, toolArgs, skillResult, ct);

                    var newlyLoadedToolCount = ToolExposurePlanner.RegisterSearchResult(
                        toolName,
                        skillResult.Success,
                        skillResult.Output,
                        loadedToolIds,
                        allLlmTools,
                        out var newlyLoadedToolIds,
                        out var unavailableToolIds);
                    if (newlyLoadedToolCount == 0 && unavailableToolIds.Count > 0)
                    {
                        // 目录里有、可曝光集里没有：不静默。这条日志是「加载了却看不见」的唯一线索。
                        _logger.LogWarning(
                            "[AgentExec:ToolDiscovery] Search matched but not exposable session={Session} unavailable={Unavailable} availableCount={AvailableCount}",
                            request.SessionId,
                            string.Join(",", unavailableToolIds),
                            allLlmTools.Count);
                    }
                    if (newlyLoadedToolCount > 0)
                    {
                        var promotion = CommitToolPromotion(request.SessionId, frozenTools,
                            loadedToolIds, llmTools, newlyLoadedToolIds);
                        // C01-B AC6：轮边界提交 —— 曝光集合变化或一次性排序策略 epoch 都要求下一轮重建形状。
                        toolSpecChangedForNextRound |= promotion.IsExposureEpochChange;
                        _logger.LogInformation(
                            "[AgentExec:ToolDiscovery] Loaded {AddedCount} and promoted {PromotedCount} tool definition(s) for next LLM round session={Session} visibleToolCount={VisibleToolCount} exposureRevision={ExposureRevision} changeReason={ChangeReason} loadedTools={LoadedTools}",
                            newlyLoadedToolCount,
                            promotion.PromotedToolCount,
                            request.SessionId,
                            llmTools.Count,
                            promotion.ExposureRevision,
                            promotion.ChangeReason,
                            SummarizeToolNames(loadedToolIds));
                    }
                    var toolDiscoveryStalled = toolDiscoveryLoopTracker.Observe(toolName);

                    var toolMsgRaw = skillResult.Success
                        ? $"✅ Tool '{toolName}' succeeded (exit={skillResult.ExitCode}):\n{skillResult.Output}"
                        : BuildFailurePayloadWithoutFuse(toolName, skillResult);
                    var toolMsg = await ToolResultContextPolicy.MaterializeAsync(
                        toolMsgRaw,
                        request.WorkingDirectory,
                        request.SessionId,
                        toolName,
                        $"legacy-{round + 1}-{totalToolCalls}",
                        _logger,
                        ct, loopCtx.Audit);
                    history.Add(new ChatMessage(ChatRole.User, toolMsg));
                    loopCtx.CostFeedback?.RecordTool(history[^1], toolSw2.Elapsed, delegatedUsage);

                    if (delegatedUsage is not null)
                    {
                        var delegatedBudget = usageBudgetTracker.RecordDelegatedUsage(delegatedUsage);
                        loopCtx.Audit?.Guard("usage_budget", delegatedBudget.ShouldStop);
                        if (delegatedBudget.ShouldStop)
                        {
                            executionError = delegatedBudget.Message
                                ?? "WorkUnit usage budget exhausted by delegated execution.";
                            finalMessage = executionError;
                            stopReason = AgentLoopStopReason.BudgetExhausted;
                            execState = AgentExecutionState.BudgetExhausted;
                            subAgentTerminalStatus = "budget_exhausted";
                            _logger.LogWarning(
                                "[AgentExec:WorkUnitBudget] Stopped buffered execution after delegated tool session={Session} round={Round} input={InputTokens} output={OutputTokens}",
                                request.SessionId,
                                round + 1,
                                delegatedUsage.PromptTokens,
                                delegatedUsage.CompletionTokens);
                        }
                    }

                    loopCtx.Audit?.Guard("tool_discovery", toolDiscoveryStalled);
                    if (toolDiscoveryStalled)
                    {
                        executionError = BuildToolDiscoveryStalledMessage(
                            toolDiscoveryLoopTracker.ConsecutiveCalls);
                        finalMessage = executionError;
                        stopReason = AgentLoopStopReason.Failed;
                        execState = AgentExecutionState.Failed;
                        subAgentTerminalStatus = "failed";
                        _logger.LogError(
                            "[AgentExec:ToolDiscovery] {Error} session={Session} round={Round}",
                            executionError,
                            request.SessionId,
                            round + 1);
                    }
                }

                // 无工具调用的 CONTINUE —— 计入无进展计数
                if (string.IsNullOrEmpty(toolName))
                {
                    noProgressCount++;
                    loopCtx.Audit?.Guard("no_progress", noProgressCount >= _guardrails.MaxNoProgressRounds);
                    if (noProgressCount >= _guardrails.MaxNoProgressRounds)
                    {
                        _logger.LogWarning(
                            "[AgentExec] NoProgress {Count} rounds session={Session}",
                            noProgressCount, request.SessionId);
                        history.Add(new ChatMessage(ChatRole.User,
                            $"[SYSTEM] The last {noProgressCount} rounds produced no tool calls or actionable progress. " +
                            "Either invoke a tool to advance the task, output status=DONE with the delivered result, " +
                            "or output status=FAILED if you are unable to proceed."));
                        noProgressCount = 0;
                    }
                }

                _journal.Record(request.SessionId, new TurnRecord
                {
                    Round          = round,
                    StartedAt      = turnStart,
                    CompletedAt    = DateTimeOffset.UtcNow,
                    Status         = "CONTINUE",
                    MessageSummary = Truncate(finalMessage, 512),
                    ToolName       = toolName,
                    ToolArgs       = toolArgs,
                    ToolSuccess    = toolSuccess,
                    ToolError      = toolError,
                });

                if (execState != AgentExecutionState.Running)
                    break;

                // 最后一轮 CONTINUE → MaxRoundsReached
                if (subAgentBudget is null && round == maxRounds - 1)
                {
                    _logger.LogWarning(
                        "[AgentExec] MaxRounds={Max} reached session={Session}",
                        _guardrails.MaxRounds, request.SessionId);
                    executionError ??= $"Maximum agent rounds reached ({maxRounds}) before a final response.";
                    stopReason = AgentLoopStopReason.MaxRoundsReached;
                    execState  = AgentExecutionState.Failed;
                    await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, ct));
                }
            }
        }
        catch (OperationCanceledException)
        {
            var runtimeControlState = _runtimeControl?.GetStatus(request.SessionId).Session;
            if (runtimeControlState?.State == SessionState.Faulted)
            {
                runtimeFuseFaulted = true;
                stopReason = AgentLoopStopReason.Failed;
                execState = AgentExecutionState.Failed;
                subAgentTerminalStatus = "failed";
                executionError = runtimeControlState.FaultSummary ?? "Session fuse triggered.";
                finalMessage = executionError;
                _logger.LogWarning(
                    "[AgentExec] Runtime fuse stopped buffered execution session={Session}",
                    request.SessionId);
                await FireHooksAsync(h => h.OnFailedAsync(loopCtx, executionError, null, default));
            }
            else
            {
                var deadlineReached =
                    request.ExecutionDeadlineUtc is { } deadline &&
                    DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
                var subAgentDeadlineReached = deadlineReached && subAgentBudget is not null;
                stopReason = subAgentDeadlineReached
                    ? AgentLoopStopReason.BudgetExhausted
                    : deadlineReached
                        ? AgentLoopStopReason.MaxElapsedReached
                        : AgentLoopStopReason.Cancelled;
                execState = subAgentDeadlineReached
                    ? AgentExecutionState.BudgetExhausted
                    : deadlineReached
                        ? AgentExecutionState.Failed
                        : AgentExecutionState.Cancelled;
                subAgentTerminalStatus = subAgentDeadlineReached
                    ? "budget_exhausted"
                    : deadlineReached ? "timed_out" : "cancelled";
                executionError = subAgentDeadlineReached
                    ? "Sub-agent cleanup grace reached the hard execution deadline; the preserved session can be resumed with a fresh system budget."
                    : deadlineReached
                        ? $"Execution timed out at {request.ExecutionDeadlineUtc:O}."
                        : "Cancelled";
                _logger.LogInformation(
                    "[AgentExec] {Termination} session={Session}",
                    deadlineReached ? "Timed out" : "Cancelled",
                    request.SessionId);
                await FireHooksAsync(h => h.OnCancelledAsync(loopCtx, default));
                // Do not write a terminal run here. The common terminal path below computes the
                // real round/tool totals and performs the single first-writer-wins commit.
            }
        }
        catch (Exception ex)
        {
            stopReason = AgentLoopStopReason.Failed;
            execState  = AgentExecutionState.Failed;
            _logger.LogError(ex, "[AgentExec] Error session={Session}", request.SessionId);
            await FireHooksAsync(h => h.OnLoopErrorAsync(loopCtx, ex, default));
            await FireHooksAsync(h => h.OnFailedAsync(loopCtx, ex.Message, ex, default));

            // 完成子代理运行归档（ADR-021）
            await TryCompleteSubAgentRunAsync(
                subAgentRunId, request.SessionId, false,
                finalMessage, ex.Message, roundsStarted, totalToolCalls, totalSw.ElapsedMilliseconds,
                toolFailureCount, toolOutputTruncatedCount, toolOutputChars, firstToolFailureSummary,
                "failed",
                request.ExecutionIdentity,
                CancellationToken.None);

                        return new RuntimeDispatchResult
            {
                SessionId       = request.SessionId,
                AgentInstanceId = instance.AgentInstanceId,
                ReplyText       = finalMessage,
                IsSuccess       = false,
                ExecutionState  = AgentExecutionState.Failed,
                StopReason      = AgentLoopStopReason.Failed.ToString(),
                ErrorMessage    = "Agent 执行失败，请稍后重试。",
                Usage           = usage,
                PrefixSnapshot  = lastPrefixSnapshot,
                TurnSteps       = CollectNewTurnSteps(request.SessionId, journalStartCount),
                ToolFailureCount = toolFailureCount,
                ToolOutputTruncatedCount = toolOutputTruncatedCount,
                ToolOutputChars = toolOutputChars,
                ToolFailureSummary = firstToolFailureSummary,
            };
        }
        finally
        {
            // Compaction can move the prefix. Remove only this dispatch's system messages,
            // keeping all user inputs and completed tool batches for the next dispatch.
            if (turnSkills is { Length: > 0 })
            {
                var injected = new HashSet<ChatMessage>(turnSkills, ReferenceEqualityComparer.Instance);
                history.RemoveAll(injected.Contains);
            }
            // WAIT 态：保留控制注册条目，等待唤醒后 CreateLinkedToken 时再清理
            if (execState != AgentExecutionState.WaitingEvent)
                _controlRegistry.Remove(request.SessionId);
            if (execState != AgentExecutionState.WaitingEvent)
                _skillPackageRegistry.Remove(instance.AgentInstanceId);
            _contextManager.MarkSessionExecutionCompleted(request.SessionId);
        }

        var terminatedByCancellationOrTimeout =
            runtimeFuseFaulted
            || subAgentTerminalStatus is "cancelled" or "timed_out" or "budget_exhausted";

        // ── 记忆写回 ──────────────────────────────────────────────────
        // A cancelled/timed-out run must not start new post-loop work with an already cancelled token.
        if (!terminatedByCancellationOrTimeout
            && (template.Memory?.EnableSessionMemory == true
             || template.Memory?.EnableWorkspaceMemory == true))
        {
            _memory.WriteBack(
                finalMessage,
                request.SessionId,
                request.WorkspaceId,
                instance.AgentInstanceId,
                instance.AgentInstanceId);
        }

        if (!terminatedByCancellationOrTimeout
            && !request.SuppressContextAutoCompaction)
        {
            // T5：可选维护移到**终态之后**（ExecuteAsync 返回即终态，维护不得拖住它）。
            // 快照在此同步取，避免维护与后续 Turn 并发遍历同一个 List。
            var bufferedMaintenanceSnapshot = history.ToList();
            var bufferedMaintenanceWindow =
                effectiveLlmConfig?.MaxContextTokens ?? template.Runtime?.MaxContextTokens ?? 8192;
            _postTurnMaintenance.Schedule(
                request.WorkspaceId,
                request.SessionId,
                "buffered_post_turn_auto_compaction",
                maintenanceCt => _contextManager.TrimHistoryAsync(
                    request.SessionId,
                    bufferedMaintenanceSnapshot,
                    bufferedMaintenanceWindow,
                    preferDbContextWindow: false,
                    request.WorkspaceId,
                    instance.AgentInstanceId,
                    maintenanceCt,
                    // 窗口预留必须等于「本轮真实申请的输出上限」，而不是资源池登记的模型最大输出能力
                    // （deepseek-flash 登记 393,216 ⇒ 1M 窗口只剩 605,760 可用输入，39% 被锁在输出侧）。
                    // LlmReplyBudget.ResolveRequestTokens 与请求侧同口径（共用 PerTurnOutputCapTokens），
                    // 且未登记时原样透传 null，交给下游的 2048 回落 —— 不能返回 0，否则会绕过回落。
                    maxOutputTokens: LlmReplyBudget.ResolveRequestTokens(effectiveLlmConfig?.MaxOutputTokens),
                    maxInputTokens: effectiveLlmConfig?.MaxInputTokens,
                    agentTemplateId: request.AgentTemplateId,
                    traceId: request.ExecutionIdentity?.TraceId,
                    query: request.MessageText,
                    currentMessageId: request.MessageId,
                    currentTurnId: request.ExecutionIdentity?.TurnId,
                    // R2：终态后维护 = 后台可选工作 ⇒ 提交前重验前台需求。
                    isBackground: true, autoTriggerRatio: (_runtimeExecutionConfig?.GetOptions().ContextCompaction ?? new ContextMaintenanceOptions()).CommitRatio),
                // R2：候选身份 = 本轮终态时的历史形状 ⇒ 同一形状的重复调度直接合并。
                candidateKey: "buffered:" + WarmPrefixCompaction.ComputeRevisionHash(bufferedMaintenanceSnapshot));
        }
        _contextManager.TouchHistoryAccess(request.SessionId, sessionTimeout);
        _sessionManager.Touch(request.SessionId);
        _runtimeSessionStore.Touch(request.SessionId);

        // ExecuteAsync is a synchronous boundary: once it returns, the execution must be terminal.
        // Function-call rounds use `continue`, so the last tool call can otherwise leave state=Running
        // when the for-loop exhausts maxRounds.
        if (execState == AgentExecutionState.Running)
        {
            if (subAgentBudget?.IsInGrace == true)
            {
                execState = AgentExecutionState.BudgetExhausted;
                stopReason = AgentLoopStopReason.BudgetExhausted;
                subAgentTerminalStatus = "budget_exhausted";
                executionError ??=
                    $"Sub-agent exhausted its cleanup grace ({subAgentBudget.GraceRounds} rounds); " +
                    "resume the preserved child session to continue with a fresh system budget.";
            }
            else
            {
                execState = AgentExecutionState.Failed;
                stopReason = AgentLoopStopReason.MaxRoundsReached;
                executionError ??=
                    $"Maximum agent rounds reached ({maxRounds}) before a final response.";
            }
            await FireHooksAsync(h => h.OnMaxRoundsReachedAsync(loopCtx, ct));
        }

        var executeIsSuccess = execState is AgentExecutionState.Completed or AgentExecutionState.WaitingEvent;
        if (AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(
                executeIsSuccess,
                toolFailureCount,
                trailingToolFailureCount,
                finalMessage))
        {
            _logger.LogWarning(
                "[AgentExec:OutcomePolicy] Downgraded {State} to Failed: final reply reports failure after {TrailingFailures} trailing tool failures. Session={Session}",
                execState, trailingToolFailureCount, request.SessionId);
            executionError = $"Outcome policy: {Truncate(finalMessage.Trim(), 500)}";
            executeIsSuccess = false;
            execState = AgentExecutionState.Failed;
            stopReason = AgentLoopStopReason.Failed;
        }
        var finalErrorMessage = executionError
            ?? firstToolFailureSummary
            ?? $"Execution ended with state={execState}";

        loopCtx.Audit?.Guard("max_rounds", stopReason == AgentLoopStopReason.MaxRoundsReached && roundsStarted >= maxRounds);
        loopCtx.Audit?.Guard("max_elapsed", stopReason == AgentLoopStopReason.MaxElapsedReached);
        await FireHooksAsync(h => h.OnLoopCompleteAsync(
            loopCtx,
            finalMessage,
            stopReason,
            terminatedByCancellationOrTimeout ? default : ct));
        if (!terminatedByCancellationOrTimeout)
            TryEnqueueSubconsciousConsolidationFallback(request, instance.AgentInstanceId, finalMessage);

        _logger.LogInformation(
            "[AgentExec] End session={Session} state={State} reason={Reason} replyLen={Len}",
            request.SessionId, execState, stopReason, finalMessage.Length);

        // ── 记录终端状态 Activity ───────────────────────────────────
        totalSw.Stop();
        var terminalStatus = execState switch
        {
            AgentExecutionState.Completed => RuntimeActivityStatuses.Succeeded,
            AgentExecutionState.WaitingEvent => RuntimeActivityStatuses.Deferred,
            AgentExecutionState.BudgetExhausted => RuntimeActivityStatuses.Deferred,
            AgentExecutionState.Cancelled => RuntimeActivityStatuses.Cancelled,
            _ => RuntimeActivityStatuses.Failed,
        };
        var terminalMetadata = new Dictionary<string, string>
        {
            ["agent_template_id"] = request.AgentTemplateId,
            ["session_id"] = request.SessionId,
            ["total_rounds"] = (_journal.GetTurns(request.SessionId).Count - journalStartCount).ToString(),
            ["total_tool_calls"] = totalToolCalls.ToString(),
            ["total_elapsed_ms"] = totalSw.ElapsedMilliseconds.ToString(),
            ["stop_reason"] = stopReason.ToString(),
        };
        if (usage is not null)
        {
            terminalMetadata["total_tokens"] = usage.TotalTokens?.ToString() ?? "0";
            terminalMetadata["prompt_tokens"] = usage.PromptTokens?.ToString() ?? "0";
            terminalMetadata["completion_tokens"] = usage.CompletionTokens?.ToString() ?? "0";
        }
        await RecordActivityAsync(
            execTrace,
            component: RuntimeActivityComponents.AgentExecution,
            operation: "execute",
            status: terminalStatus,
            execStartedAt,
            endedAt: DateTimeOffset.UtcNow,
            durationMs: totalSw.ElapsedMilliseconds,
            summary: $"Agent execution terminated with state: {execState}",
            metadata: terminalMetadata,
            error: terminalStatus == RuntimeActivityStatuses.Failed
                ? new Exception(executionError ?? $"Execution {execState}: {stopReason}")
                : null,
            ct: CancellationToken.None);

        // 异步归档会话（不阻塞主流程）
        var archiver = _sessionArchiver;
        if (archiver is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var msgs = history.Select(h => (
                        Role: h.Role.ToString(),
                        Content: h.Content ?? "",
                        Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    )).ToList();
                    await archiver.ArchiveAsync(request.SessionId, request.WorkspaceId ?? "default",
                        template?.DisplayName ?? request.AgentTemplateId, msgs, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[AgentExec] Session archive failed");
                }
            });
        }

        // 完成子代理运行归档（ADR-021）
        await TryCompleteSubAgentRunAsync(
            subAgentRunId, request.SessionId, executeIsSuccess,
            finalMessage, executeIsSuccess ? null : finalErrorMessage,
            roundsStarted, totalToolCalls, totalSw.ElapsedMilliseconds,
            toolFailureCount, toolOutputTruncatedCount, toolOutputChars, firstToolFailureSummary,
            subAgentTerminalStatus,
            request.ExecutionIdentity,
            CancellationToken.None);

        var isSuccess = executeIsSuccess;
        return new RuntimeDispatchResult
        {
            SessionId       = request.SessionId,
            AgentInstanceId = instance.AgentInstanceId,
            ReplyText       = finalMessage,
            IsSuccess       = isSuccess,
            ExecutionState  = execState,
            StopReason      = stopReason.ToString(),
            ResumeAnchorId  = resumeAnchorId,
            ErrorMessage    = isSuccess ? null : finalErrorMessage,
            Usage           = usageBudgetTracker.CreateUsageSnapshot() ?? usage,
            PrefixSnapshot  = lastPrefixSnapshot,
            TurnSteps       = CollectNewTurnSteps(request.SessionId, journalStartCount),
            ToolFailureCount = toolFailureCount,
            ToolOutputTruncatedCount = toolOutputTruncatedCount,
            ToolOutputChars = toolOutputChars,
            ToolFailureSummary = firstToolFailureSummary,
        };
    }
}
