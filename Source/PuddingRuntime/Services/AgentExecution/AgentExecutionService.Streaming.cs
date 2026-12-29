using PuddingCode.Core;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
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
    /// 面向 Chat UI 的流式执行路径。
    /// 它沿用 Session/Memory/LLM 配置链路，但刻意使用直接 Markdown 回复提示，
    /// 避免把结构化 Agent Loop JSON（status/tool/meta）逐 token 暴露给用户界面。
    /// </summary>
        public async IAsyncEnumerable<ServerSentEventFrame> ExecuteStreamAsync(
        RuntimeDispatchRequest request,
        [EnumeratorCancellation] CancellationToken external = default)
    {
        request = BindWorkingDirectory(request);
        // V5：把 Run 启动冻结的路由快照推入异步流，DirectLlmClient 据此单源判定视觉能力/策略。
        using var frozenVisionScope = _frozenVisionContext?.Push(request.CallerLlmSnapshot);
        await using var executionLease = await _sessionExecutionGate.EnterAsync(
            request.SessionId,
            executionSource: "agent_execute_stream",
            external);

        // Reject a paused session before opening a worker, marking it running or hydrating history.
        if (_runtimeControl?.CanStartAgent(request.SessionId) is { Allowed: false } denied)
        {
            yield return ServerSentEventFrame.Json(SseEventTypes.Error,
                new { errorCode = TerminalErrorCodes.RuntimeStartRejected, message = denied.Message });
            yield break;
        }

        _logger.LogInformation(
            "[AgentExec] STREAM session={Session} template={Template} msgLen={Len} hasLlmConfig={HasCfg}",
            request.SessionId, request.AgentTemplateId,
            request.MessageText.Length, request.LlmConfig is not null);
        _idleDetector?.RecordUserMessage();
        ReportMeaningfulProgress(request, "run.started", request.MessageText);

        using var logScope = LogContext.PushProperty("SessionId", request.SessionId);

        const string globalPrefix = "global:";
        var canonicalTemplateId = request.AgentTemplateId.StartsWith(globalPrefix, StringComparison.OrdinalIgnoreCase)
            ? request.AgentTemplateId[globalPrefix.Length..]
            : request.AgentTemplateId;

        var template = BuiltInAgentTemplates.FindById(canonicalTemplateId)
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
            yield return ServerSentEventFrame.Json(SseEventTypes.Error, new { message = admissionError });
            yield break;
        }

        _contextManager.CleanupExpiredSessions(request.SessionId);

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

        // ── Streaming trace context ─────────────────────────────────
        var streamTrace = CreateExecutionTrace(request);

        // ── 子代理运行归档（ADR-021）───────────────────────────────
        var streamSubAgentRunId = await TryCreateSubAgentRunAndEmitStartedAsync(
            request, instance.AgentInstanceId, CancellationToken.None);

        var skillPackages = request.SkillPackages ?? [];
        _skillPackageRegistry.Register(instance.AgentInstanceId, skillPackages);
        if (skillPackages.Count > 0)
            await _skillPackageDownloader.EnsureDownloadedAsync(skillPackages);

        _runtimeControl?.MarkSessionRunning(request.SessionId);
        var runtimeSessionToken = _runtimeControl?.GetSessionCancellationToken(request.SessionId) ?? CancellationToken.None;
        using var runtimeLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(external, runtimeSessionToken);
        var ct = _controlRegistry.CreateLinkedToken(request.SessionId, runtimeLinkedCts.Token);

        // ── 全管道性能诊断 ──
        var perfTotalSw = System.Diagnostics.Stopwatch.StartNew();
        // 精确计时：本 turn 的提交/上下文就绪/供应商 TTFT/模型/工具/首正文时点。
        // 与 perf* Stopwatch 并存：前者服务 UI 与会话统计，后者保持既有日志口径。
        using var turnTimings = new AgentTurnTimingCollector();
        var perfHistorySw = System.Diagnostics.Stopwatch.StartNew();
        var perfHistoryStartedAt = DateTimeOffset.UtcNow;
        var history = _contextManager.GetOrCreateHistory(request.SessionId);
        var rehydratedFromDbThisDispatch = false;

        // ── 入站消息去重：同一 message_id 因 Ack 丢失/重试被重复 dispatch 时，
        //     不再重复进入 LLM 历史、不再重复执行。
        if (!string.IsNullOrWhiteSpace(request.MessageId)
            && !_contextManager.TryMarkMessageDispatched(request.SessionId, request.MessageId))
        {
            _logger.LogInformation(
                "[AgentExec] STREAM duplicate message detected session={Session} messageId={MessageId} — skipping execution",
                request.SessionId, request.MessageId);
            _contextManager.MarkSessionExecutionCompleted(request.SessionId);
            _skillPackageRegistry.Remove(instance.AgentInstanceId);
            _controlRegistry.Remove(request.SessionId);
            yield return ServerSentEventFrame.Json(SseEventTypes.Done, new
            {
                reply = (string?)null,
                sessionId = request.SessionId,
                messageId = request.MessageId,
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
            var hydration = await _contextManager.TryHydrateStreamHistoryFromDbAsync(
                request.SessionId,
                history,
                template.Runtime?.MaxContextTokens ?? 8000,
                ct,
                query: request.MessageText,
                currentMessageId: request.MessageId,
                currentTurnId: request.ExecutionIdentity?.TurnId);
            // 冷重水合（重启/内存会话过期后从 DB 回放）后的首轮请求显式归因，
            // 供缓存报表区分"重水合全量重传"与"前缀漂移"。
            rehydratedFromDbThisDispatch = hydration.ReplacedHistory;
            perfHistorySw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.history.hydrate",
                status: hydration.Succeeded
                    ? RuntimeActivityStatuses.Succeeded
                    : RuntimeActivityStatuses.Failed,
                perfHistoryStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: perfHistorySw.ElapsedMilliseconds,
                summary: hydration.Succeeded
                    ? "Stream history evaluated before LLM preparation."
                    : "Canonical history hydration failed closed; retained in-memory history.",
                metadata: new Dictionary<string, string>
                {
                    ["history_count"] = history.Count.ToString(),
                    ["max_context_tokens"] = (template.Runtime?.MaxContextTokens ?? 8000).ToString(),
                    ["hydration_source"] = hydration.Source,
                    ["history_replaced"] = hydration.ReplacedHistory.ToString(),
                },
                error: hydration.Error,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            perfHistorySw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.history.hydrate",
                status: RuntimeActivityStatuses.Failed,
                perfHistoryStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: perfHistorySw.ElapsedMilliseconds,
                summary: "Stream history hydration failed.",
                metadata: new Dictionary<string, string>
                {
                    ["max_context_tokens"] = (template.Runtime?.MaxContextTokens ?? 8000).ToString(),
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }
        _logger.LogInformation(
            "[AgentExec:Perf] History loaded session={Session} elapsed={Ms}ms count={Count}",
            request.SessionId, perfHistorySw.ElapsedMilliseconds, history.Count);
        turnTimings.HistoryLoadMs = perfHistorySw.ElapsedMilliseconds;

        // 构建工具定义：优先用上游下发的 ToolDefinitions，否则从 SkillRuntime 构建。
        // P0-6：在 dispatch 边界一次性冻结 catalog/capability/schema 与**有界可见集**（工具曝光预算）；
        // 同一 dispatch 内后续 round 只允许 append-only 追加（见 PromoteLoadedToolsForNextRound），
        // 不在轮内做预算收缩——预算只在 turn 边界重算，避免前缀每轮抖动。
        var toolBuildStartedAt = DateTimeOffset.UtcNow;
        var toolBuildSw = System.Diagnostics.Stopwatch.StartNew();
        var loadedToolIds = _sessionManager.GetLoadedToolIds(request.SessionId);

        // 与 Buffered 路径同义：子代理新 session 已加载集为空，需按派发方声明预加载干活工具，
        // 否则 read 三件套会在 deferred，首轮必须先 search_tools。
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
        IReadOnlyList<LlmToolDefinition> allLlmTools;
        List<LlmToolDefinition> llmTools;
        FrozenToolManifest frozenTools;
        int runtimeMergedToolCount;
        HashSet<string> exposedToolIds;
        try
        {
            frozenTools = BuildFrozenToolManifest(effectiveCapability, template, catalogRequest, loadedToolIds, ptc);
            allLlmTools = frozenTools.AllLlmTools;
            llmTools = frozenTools.VisibleTools.ToList();
            runtimeMergedToolCount = frozenTools.RuntimeMergedToolNames.Count;
            // 上下文装配的「Available Tools / Deferred tools」必须与本次 schema 投递面同口径
            //（ADR-081）：用有界可见集而不是全量 loaded 集，否则会出现「提示有、schema 无」。
            exposedToolIds = llmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var terminalToolNames = llmTools
                .Where(t => t.Name.StartsWith("terminal_", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Name)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var terminalToolSummary = SummarizeToolNames(terminalToolNames);
            var exposesTerminalExecute = terminalToolNames.Any(
                name => name.Equals("terminal_execute", StringComparison.OrdinalIgnoreCase));
            _logger.LogInformation(
                "[AgentExec:Tools] Terminal tool visibility session={Session} agent={Agent} template={Template} terminalToolCount={TerminalToolCount} exposesTerminalExecute={ExposesTerminalExecute} terminalTools={TerminalTools}",
                request.SessionId,
                instance.AgentInstanceId,
                request.AgentTemplateId,
                terminalToolNames.Length,
                exposesTerminalExecute,
                terminalToolSummary);

            _logger.LogDebug(
                "[AgentExec:Tools] Prepared streaming LLM tools (frozen at dispatch) session={Session} agent={Agent} template={Template} requestToolCount={RequestToolCount} runtimeToolCount={RuntimeToolCount} filteredRequestToolCount={FilteredRequestToolCount} runtimeMergedToolCount={RuntimeMergedToolCount} availableToolCount={AvailableToolCount} finalToolCount={FinalToolCount} deferredLoading={DeferredLoading} deferredToolCount={DeferredToolCount} requestTools={RequestTools} runtimeTools={RuntimeTools} mergedTools={MergedTools} finalTools={FinalTools}",
                request.SessionId,
                instance.AgentInstanceId,
                request.AgentTemplateId,
                request.ToolDefinitions?.Count ?? 0,
                frozenTools.RuntimeTools.Count,
                request.ToolDefinitions is { Count: > 0 } ? allLlmTools.Count - runtimeMergedToolCount : 0,
                runtimeMergedToolCount,
                frozenTools.ExposurePlan.AvailableToolCount,
                llmTools.Count,
                frozenTools.ExposurePlan.DeferredLoadingEnabled,
                frozenTools.ExposurePlan.DeferredToolCount,
                SummarizeToolDefinitions(request.ToolDefinitions),
                SummarizeToolDefinitions(frozenTools.RuntimeTools),
                SummarizeToolNames(frozenTools.RuntimeMergedToolNames),
                SummarizeToolDefinitions(llmTools));

            toolBuildSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.tools.build",
                status: RuntimeActivityStatuses.Succeeded,
                toolBuildStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: toolBuildSw.ElapsedMilliseconds,
                summary: "Built LLM tool definitions for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["available_tool_count"] = frozenTools.DiscoverableToolIds.Count.ToString(),
                    ["request_tool_count"] = (request.ToolDefinitions?.Count ?? 0).ToString(),
                    ["runtime_merged_tool_count"] = runtimeMergedToolCount.ToString(),
                    ["llm_tool_count"] = llmTools.Count.ToString(),
                    ["visible_schema_bytes"] = frozenTools.ExposurePlan.VisibleToolBytes.ToString(),
                    ["evicted_tool_count"] = frozenTools.ExposurePlan.EvictedToolCount.ToString(),
                    ["terminal_tool_count"] = terminalToolNames.Length.ToString(),
                    ["terminal_tools"] = terminalToolSummary,
                    ["exposes_terminal_execute"] = exposesTerminalExecute.ToString(),
                },
                error: null,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            toolBuildSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.tools.build",
                status: RuntimeActivityStatuses.Failed,
                toolBuildStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: toolBuildSw.ElapsedMilliseconds,
                summary: "Failed to build LLM tool definitions for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["request_tool_count"] = (request.ToolDefinitions?.Count ?? 0).ToString(),
                    ["capability_type"] = effectiveCapability?.GetType().Name ?? "",
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }

        var perfContextSw = System.Diagnostics.Stopwatch.StartNew();
        var perfContextStartedAt = DateTimeOffset.UtcNow;
        ContextAssemblyResult streamingSystemPrompt;
        try
        {
            streamingSystemPrompt = await _contextPipeline.AssembleAsync(new ContextRequest
            {
                Template = template,
                WorkspaceId = request.WorkspaceId ?? string.Empty,
                WorkingDirectory = request.WorkingDirectory,
                SessionId = request.SessionId,
                // 有界可见集与本次 schema 投递面同口径：Deferred 名单 = catalog − visible。
                LoadedToolIds = exposedToolIds,
                ToolCatalog = frozenTools.RuntimeTools,
                AgentTemplateId = request.AgentTemplateId,
                UserMessage = request.MessageText,
                Capability = effectiveCapability,
                AgentInstanceId = instance.AgentInstanceId,
                ConfigurationAgentInstanceId = request.ConfigurationAgentInstanceId,
                ForStreaming = true,
                IsFirstMessage = history.Count == 0,
                SessionHistory = history.Where(m => m.Role != ChatRole.System).ToList(),
                Trace = streamTrace,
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
            perfContextSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.ContextPipeline,
                operation: "agent.context.assemble",
                status: RuntimeActivityStatuses.Succeeded,
                perfContextStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: perfContextSw.ElapsedMilliseconds,
                summary: "Streaming context assembled before LLM preparation.",
                metadata: new Dictionary<string, string>
                {
                    ["agent_template_id"] = request.AgentTemplateId,
                    ["history_count"] = history.Count.ToString(),
                    ["prompt_chars"] = streamingSystemPrompt.SystemPrompt.Length.ToString(),
                    ["for_streaming"] = "true",
                },
                error: null,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            perfContextSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.ContextPipeline,
                operation: "agent.context.assemble",
                status: RuntimeActivityStatuses.Failed,
                perfContextStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: perfContextSw.ElapsedMilliseconds,
                summary: "Streaming context assembly failed.",
                metadata: new Dictionary<string, string>
                {
                    ["agent_template_id"] = request.AgentTemplateId,
                    ["history_count"] = history.Count.ToString(),
                    ["for_streaming"] = "true",
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }
        _logger.LogInformation(
            "[AgentExec:Perf] Context assembled session={Session} elapsed={Ms}ms promptLen={Len}",
            request.SessionId, perfContextSw.ElapsedMilliseconds, streamingSystemPrompt.SystemPrompt.Length);
        turnTimings.ContextAssembleMs = perfContextSw.ElapsedMilliseconds;
        turnTimings.ContextStagesMs = streamingSystemPrompt.StageDurationsMs;
        // 按实测定位上下文准备开销：只记录最慢的几层，避免日志被全量表淹没。
        var slowestContextStages = streamingSystemPrompt.StageDurationsMs is { Count: > 0 } stageMap
            ? string.Join(",", stageMap.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key}={kv.Value}ms"))
            : "(none)";

        // 子代理上下文装配完毕事件（ADR-021）
        await TryEmitContextAssembledAsync(streamSubAgentRunId, request, CancellationToken.None);

        var systemPromptUpdate = EnsureFrozenSystemPrompt(
            history,
            streamingSystemPrompt.SystemPrompt);
        var systemPromptEpochChanged = systemPromptUpdate == SystemPromptUpdateKind.Replaced;
        if (systemPromptEpochChanged)
        {
            _logger.LogWarning(
                "[AgentExec:Prefix] Started explicit system-prompt epoch session={Session}",
                request.SessionId);
        }

        history.Add(BuildCurrentUserChatMessage(request, streamingSystemPrompt.UserContextPrefix));

        var llmConfigStartedAt = DateTimeOffset.UtcNow;
        var llmConfigSw = System.Diagnostics.Stopwatch.StartNew();
        LlmConfig? effectiveLlmConfig;
        try
        {
            effectiveLlmConfig = await ResolveLlmConfigAsync(request.LlmConfig, ct);
            // 思考强度：本轮手动档位（CallerLlmSnapshot）> 模板配置 > 已解析配置 > 产品默认 high。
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
            llmConfigSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.llm_config.resolve",
                status: RuntimeActivityStatuses.Succeeded,
                llmConfigStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: llmConfigSw.ElapsedMilliseconds,
                summary: "Resolved effective LLM configuration for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["model_id"] = effectiveLlmConfig?.ModelId ?? "",
                    ["endpoint_host"] = SafeHost(effectiveLlmConfig?.Endpoint),
                    ["has_key_vault_id"] = (!string.IsNullOrWhiteSpace(effectiveLlmConfig?.KeyVaultId)).ToString(),
                    ["has_api_key"] = (!string.IsNullOrWhiteSpace(effectiveLlmConfig?.ApiKey)).ToString(),
                    ["reasoning_effort"] = effectiveLlmConfig?.ReasoningEffort ?? "",
                },
                error: null,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            llmConfigSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.llm_config.resolve",
                status: RuntimeActivityStatuses.Failed,
                llmConfigStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: llmConfigSw.ElapsedMilliseconds,
                summary: "Failed to resolve effective LLM configuration for streaming request.",
                metadata: new Dictionary<string, string>
                {
                    ["request_model_id"] = request.LlmConfig?.ModelId ?? "",
                    ["request_endpoint_host"] = SafeHost(request.LlmConfig?.Endpoint),
                    ["template_reasoning_effort"] = template.ReasoningEffort ?? "",
                },
                error: ex,
                ct: CancellationToken.None);
            throw;
        }

        turnTimings.LlmConfigResolveMs = llmConfigSw.ElapsedMilliseconds;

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
            MaxRounds = request.MaxRounds > 0 ? request.MaxRounds : 5,
            EffectiveInputLimit = LlmRequestBudgetGuard.ResolveEffectiveInputLimit(effectiveLlmConfig,
                workUnitInputCapacity: request.UsageBudget?.MaxInputTokens),
        };

        var streamCompletedSuccessfully = false;
        var pipelineDiagnostics = new StreamPipelineDiagnosticsAccumulator();
        turnTimings.ToolBuildMs = toolBuildSw.ElapsedMilliseconds;

        try
        {
            _contextManager.MarkSessionExecuting(request.SessionId);
            var hookStartedAt = DateTimeOffset.UtcNow;
            var hookSw = System.Diagnostics.Stopwatch.StartNew();
            await FireHooksAsync(h => h.OnLoopStartAsync(loopCtx, ct));
            hookSw.Stop();
            await RecordActivityAsync(
                streamTrace,
                component: RuntimeActivityComponents.AgentExecution,
                operation: "agent.hooks.loop_start",
                status: RuntimeActivityStatuses.Succeeded,
                hookStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: hookSw.ElapsedMilliseconds,
                summary: "Executed stream loop start hooks.",
                metadata: new Dictionary<string, string>
                {
                    ["hook_count"] = _hooks.Count.ToString(),
                },
                error: null,
                ct: CancellationToken.None);

            // ADR-056-E：prefer ISessionEventWriter (unified envelope); fallback to sessionOutputWriter / SSM for backward compat.
            async Task Append(ServerSentEventFrame frame)
            {
                // P0-4f-3: CoordinatorCanonical 时 Runtime 只产流，不写旧流表持久化。
                // 此处仅 gate 持久化写入（_eventWriter / _sessionOutputWriter / _ssm），
                // SSE 实时传输由各 yield return 完成，Channel fan-out 在下游，均不受此 gate 影响。
                if (request.OutputOwnership == TurnOutputOwnership.CoordinatorCanonical)
                    return;

                try
                {
                    var appendStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    var scopedFrame = EnsureFrameMessageId(frame, request.MessageId);

                    if (_eventWriter is not null)
                    {
                        var payload = JsonSerializer.Deserialize<JsonElement>(scopedFrame.Data);
                        var draft = new SessionEventDraft(
                            EventType: scopedFrame.Event,
                            SchemaVersion: 1,
                            CommandId: null,
                            TurnId: null,
                            MessageId: request.MessageId,
                            AgentId: null,
                            Payload: payload,
                            Trace: null,
                            ToolCallId: TryReadToolCallId(payload));
                        await _eventWriter.AppendAsync(
                            request.SessionId,
                            request.WorkspaceId ?? "",
                            draft,
                            CancellationToken.None);
                    }
                    else if (_sessionOutputWriter is not null)
                    {
                        await _sessionOutputWriter.WriteFrameAsync(
                            request.SessionId,
                            request.WorkspaceId ?? "",
                            scopedFrame,
                            trace: null,
                            component: RuntimeActivityComponents.AgentExecution,
                            operation: $"chat.stream.{scopedFrame.Event}",
                            ct: CancellationToken.None);
                    }
                    else if (_ssm is not null)
                    {
                        _logger.LogWarning("[AgentExec:Append] No event writer, falling back to SSM direct — session={Session}", request.SessionId);
                        await _ssm.AppendAsync(request.SessionId, request.WorkspaceId ?? "", scopedFrame, CancellationToken.None);
                    }
                    else
                    {
                        _logger.LogWarning("[AgentExec:Append] No output writer available, cannot push frame type={Type} session={Session}", frame.Event, request.SessionId);
                    }
                    pipelineDiagnostics.ObserveSsmAppend(
                        ElapsedMilliseconds(appendStartedAt),
                        scopedFrame.Event,
                        scopedFrame.Data.Length);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "[AgentExec:Append] AppendAsync failed session={Session}", request.SessionId); }
            }

            // T00/T05: 从 tool_call/tool_result 帧 payload 提取 toolCallId，回填统一事件信封。
            static string? TryReadToolCallId(JsonElement payload)
            {
                if (payload.ValueKind != JsonValueKind.Object)
                    return null;
                if (payload.TryGetProperty("toolCallId", out var toolCallId)
                    && toolCallId.ValueKind == JsonValueKind.String)
                    return toolCallId.GetString();
                return null;
            }

            // 展示投影（presentation）：读工具自己声明的 Present，把 wire JSON 写进事件 payload，
            // 前端据此选卡片族（未命中/失败 ⇒ generic，永不阻断工具执行与事件产出）。
            JsonElement ProjectPresentation(string toolId, string? argumentsJson, string? resultJson)
            {
                try
                {
                    return (_toolPresentationProjector ?? ToolPresentationProjector.Default)
                        .Project(toolId, argumentsJson, resultJson);
                }
                catch (Exception ex)
                {
                    // fail-open 硬要求：展示失败不得阻断工具调用，也不得丢掉事件。
                    _logger.LogWarning(
                        ex,
                        "[AgentExec:Presentation] projection failed tool={Tool} session={Session}",
                        toolId,
                        request.SessionId);
                    return ToolPresentationProjector.Generic;
                }
            }

            // ── 流式 Agent Loop（与同步路径共享护栏参数）──────
            // N00：显式请求轮次忠实生效（超限拒绝归上游 SubAgentManager.NormalizeExecutionBudget），
            // 未显式请求时回退系统 profile 默认；不做隐式钳制（与 Buffered 路径一致）。
            var maxRounds = ResolveMaxRounds(request.MaxRounds, _guardrails);
            var reply = "(no response)";
            TokenUsageDto? usage = null;
            using var usageBudgetTracker = new ExecutionUsageBudgetTracker(request.UsageBudget,
                new(request.WorkspaceId!, instance.AgentInstanceId, request.SessionId, request.ExecutionIdentity?.RunId ?? Guid.NewGuid().ToString("N")),
                request.ExecutionDeadlineUtc, ct);
            loopCtx.UsageBudget = usageBudgetTracker;
            PromptPrefixSnapshot? lastPrefixSnapshot = null;
            var hasExecutedAnyTool = false;
            var lastToolResult = "(未执行任何工具)";
            var consecutiveShortReplies = 0;
            var totalToolCalls = 0;
            var failedToolCallTracker = new FailedToolCallTracker();
            var ptcRepeats = ptc is null ? null : new Dictionary<string, int>(StringComparer.Ordinal);
            var toolDiscoveryLoopTracker = new ToolDiscoveryLoopTracker(
                _guardrails.MaxConsecutiveToolDiscoveryCalls);
            var faultedByFuse = false;
            string? faultSummary = null;
            var toolFailureCount = 0;
            var trailingToolFailureCount = 0;
            var toolOutputTruncatedCount = 0;
            long toolOutputChars = 0;
            string? firstToolFailureSummary = null;
            // 连续 LLM 失败计数：外部 API 瞬时故障时，同一故障导致的多次重试只计 1 次 fuse 错误
            var consecutiveLlmFailures = 0;
            StreamErrorDiagnostic? terminalStreamError = null;
            string? terminalStreamStatus = null;
            var streamRoundsStarted = 0;
            var endedWithTools = false;
            var hitToolLimit = false;
            var providerInputRecoveryAttempted = false;
            var recovery = request.ExecutionIdentity is { Recovery: not null } identity
                ? new UpstreamRecovery(identity) : null;
            Exception? pendingRecovery = null;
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
            var outputTruncationRecoveryAttempts = 0;

            for (int round = 0; round < maxRounds; round++)
            {
                string? compactionFailureReason = null;
                IReadOnlyDictionary<string, string>? compactionEvidence = null;
                // Usage is per provider invocation. Never carry a previous round's usage
                // into a round whose provider omitted usage.
                usage = null;
                var roundSw = System.Diagnostics.Stopwatch.StartNew();
                int roundDeltaFrames = 0;
                int roundThinkingFrames = 0;

                // ── 检查点：取消 / 最大耗时 / 最大工具调用 ──
                if (ct.IsCancellationRequested)
                {
                    var deadlineReached =
                        request.ExecutionDeadlineUtc is { } deadline &&
                        DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
                    terminalStreamStatus = deadlineReached ? "timed_out" : "cancelled";
                    _logger.LogInformation(
                        "[AgentExec:Stream] {Termination} session={Session}",
                        deadlineReached ? "Timed out" : "Cancelled",
                        request.SessionId);
                    var cancelledFrame = deadlineReached
                        ? ServerSentEventFrame.Json(
                            SseEventTypes.Error,
                            new
                            {
                                code = TerminalErrorCodes.ExecutionTimeout,
                                message = $"执行超时 ({maxElapsed.TotalSeconds}s)",
                                status = terminalStreamStatus,
                            })
                        : ServerSentEventFrame.Json(
                            SseEventTypes.Cancelled,
                            new { message = "已取消", status = terminalStreamStatus });
                    await Append(cancelledFrame);
                    yield return cancelledFrame;
                    break;
                }
                if (perfTotalSw.Elapsed > maxElapsed)
                {
                    terminalStreamStatus = "timed_out";
                    reply = $"Execution exceeded max elapsed time ({maxElapsed.TotalSeconds}s).";
                    _logger.LogWarning("[AgentExec:Stream] MaxElapsed={Max} exceeded", maxElapsed);
                    var timeoutFrame = ServerSentEventFrame.Json(
                        SseEventTypes.Error,
                        new
                        {
                            code = TerminalErrorCodes.ExecutionTimeout,
                            message = $"执行超时 ({maxElapsed.TotalSeconds}s)",
                            status = terminalStreamStatus,
                        });
                    await Append(timeoutFrame);
                    yield return timeoutFrame;
                    break;
                }
                var budgetBeforeRound = usageBudgetTracker.EvaluateBeforeRound();
                loopCtx.Audit?.Guard("usage_budget", budgetBeforeRound.ShouldStop, turnTimings.ModelCalls + 1);
                if (budgetBeforeRound.ShouldStop)
                {
                    terminalStreamStatus = "budget_exhausted";
                    reply = budgetBeforeRound.Message ?? "WorkUnit usage budget exhausted.";
                    _logger.LogError(
                        "[AgentExec:WorkUnitBudget] Refused streaming LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cost={Cost}",
                        request.SessionId,
                        round + 1,
                        budgetBeforeRound.ErrorCode,
                        budgetBeforeRound.InputTokens,
                        budgetBeforeRound.OutputTokens,
                        budgetBeforeRound.Cost);
                    var budgetFrame = ServerSentEventFrame.Json(
                        SseEventTypes.Error,
                        new
                        {
                            code = budgetBeforeRound.ErrorCode,
                            message = reply,
                            status = terminalStreamStatus,
                        });
                    await Append(budgetFrame);
                    yield return budgetFrame;
                    break;
                }
                loopCtx.Audit?.Guard("max_tool_calls", totalToolCalls >= maxToolCallsTotal);
                if (ptc is null && totalToolCalls >= maxToolCallsTotal)
                {
                    hitToolLimit = true;
                    _logger.LogWarning(
                        "[AgentExec:Stream] MaxToolCallsTotal={Max} reached",
                        maxToolCallsTotal);
                    var maxToolFrame = ServerSentEventFrame.Json(
                        SseEventTypes.Error,
                        new { message = $"工具调用次数已达上限 ({maxToolCallsTotal})" });
                    await Append(maxToolFrame);
                    yield return maxToolFrame;
                    break;
                }

                streamRoundsStarted = round + 1;
                if (ptc is { ToolsClosed: true } && llmTools.Count != 0)
                {
                    llmTools.Clear();
                    toolSpecChangedForNextRound = true;
                }
                toolSpecChangedForNextRound |= RefreshDynamicToolCatalog(effectiveCapability, template, catalogRequest,
                    loadedToolIds, ref toolCatalogRevision, ref frozenTools, llmTools, ptc);
                allLlmTools = frozenTools.AllLlmTools;
                exposedToolIds = llmTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // 发送 context 帧（仅第1轮）
                if (round == 0)
                {
                    // 命名修正：此处只代表「上下文就绪」（模型尚未调用），
                    // 供应商 TTFT 由后面的 PROVIDER_TTFT 记录，二者不可混用。
                    _logger.LogInformation(
                        "[AgentExec:Perf] CONTEXT_READY session={Session} totalElapsed={Ms}ms historyLoad={HistoryMs}ms contextBuild={ContextMs}ms slowestStages={Stages}",
                        request.SessionId, perfTotalSw.ElapsedMilliseconds,
                        perfHistorySw.ElapsedMilliseconds, perfContextSw.ElapsedMilliseconds,
                        slowestContextStages);
                    turnTimings.MarkContextReady();
                    _logger.LogDebug("[Diag] Stream round={Round} session={Session} tools={ToolCount} maxRounds={MaxRounds}",
                        round, request.SessionId, llmTools.Count, maxRounds);
                    var contextFrame = BuildStreamContextFrame(history, template, effectiveCapability);
                    yield return ServerSentEventFrame.Json(SseEventTypes.Context, contextFrame);
                }

                var hasToolCalls = false;
                var accumulatedToolCalls = new List<AccumulatedToolCall>();
                bool invalidPtcDelta = false;
                var synthesizedToolCallIndexes = new HashSet<int>();
                LlmContinuationState? continuationState = null;
                string? llmFinishReason = null;
                var replyBuf = new StringBuilder();
                var reasoningBuf = new StringBuilder();

                var llmPrepareStartedAt = DateTimeOffset.UtcNow;
                turnTimings.BeginPrepare();
                var llmPrepareSw = System.Diagnostics.Stopwatch.StartNew();
                var injectStartedAt = DateTimeOffset.UtcNow;
                var injectSw = System.Diagnostics.Stopwatch.StartNew();
                var steeringCount = await TryInjectSteeringMessageAsync(
                    request,
                    instance.AgentInstanceId,
                    history,
                    round,
                    streamTrace,
                    ct);
                loopCtx.Audit?.Steering(steeringCount);
                var correction = ptc?.CorrectionFor(round);
                var injectedHistory = (await BuildInjectedHistoryAsync(history, ct, correction)).ToList();
                injectSw.Stop();
                await RecordActivityAsync(
                    streamTrace,
                    component: RuntimeActivityComponents.AgentExecution,
                    operation: "agent.history.inject_secrets",
                    status: RuntimeActivityStatuses.Succeeded,
                    injectStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: injectSw.ElapsedMilliseconds,
                    summary: "Injected KeyVault placeholders into outbound LLM history.",
                    metadata: new Dictionary<string, string>
                    {
                        ["round"] = (round + 1).ToString(),
                        ["message_count"] = injectedHistory.Count.ToString(),
                        ["system_user_message_count"] = injectedHistory.Count(m => m.Role is ChatRole.System or ChatRole.User).ToString(),
                    },
                    error: null,
                    ct: CancellationToken.None);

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
                // R1：本轮请求身份。Prepare 会**发布**当前准备请求，因此身份必须先算出来带上；
                // 主调用与流式 usage 落账也共用它。放在轮次作用域（不是 if 块内），
                // 因为 done 帧前的 usage 落账在块外。
                var agentInvocationId = BuildLlmInvocationId(request, round, "agent");
                var agentAttemptId = agentInvocationId + ":a" + (providerInputRecoveryAttempted ? 1 : 0);
                if (_contextUsageSnapshotStore is not null)
                {
                    // 与 Buffered 共用 warm-prefix checkpoint；失败保留原历史，不再静默驱逐。
                    // ADR-095 D2：候选只来自软阈值且请求仍安全时，摘要生成不进入发送关键路径
                    // （outcome.Disposition = DeferredSoft），此处只做归因，不产生等待。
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
                        compactionEvidence = compaction.DiagnosticEvidence;
                        turnTimings.RegisterCompactionAttempt(
                            compaction.DurationMs,
                            compaction.Compacted,
                            compaction.DeferredSoft);
                        // F3：软维护若已执行过同步硬保护（RequiresSynchronousProtection），必须同时
                        // 关闭本 dispatch 的硬保护准入，避免同一 round 再发一次字节级相同的摘要请求。
                        var attemptFlags = WarmPrefixMaintenanceAdmission.RecordAttempt(
                            planCreated: compaction.Plan is not null,
                            requiresSynchronousProtection: compaction.Plan?.RequiresSynchronousProtection == true,
                            softAttempted: warmPrefixCompactionAttempted,
                            hardProtectionAttempted: hardProtectionAttempted);
                        warmPrefixCompactionAttempted = attemptFlags.SoftAttempted;
                        hardProtectionAttempted = attemptFlags.HardProtectionAttempted;
                        if (compaction.Compacted)
                        {
                            roundPrefixChangeReason = PrefixChangeReasons.CompactionCheckpoint;
                            injectedHistory = (await BuildInjectedHistoryAsync(history, ct, correction)).ToList();
                        }
                    }

                    // F3 逐轮硬保护：未裁剪的 outbound 必须在 Prepare 之前留存
                    // （Prepare 只返回新列表，不改动输入列表）。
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
                        // **硬保护救不了这种请求**：warm-prefix 候选与 Prepare 共用同一个受保护尾部地板
                        // （同一个 ComputeProtectedTailStart），而 Prepare 额外做了工具载荷驱逐（token 更少）。
                        // 因此凡 Prepare 抛超限，压缩后的整请求只会比裁剪后**更大** ⇒ 不做无谓的摘要调用，
                        // 直接保持 fail-closed（异常自带不可裁剪地板分解，便于归因）。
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
                        // 请求副本裁剪是**独立事实**：完整会话记录仍在，只影响这一次出站副本。
                        // 计时与事件都单独登记，不与「已压缩」混用。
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

                        // 事件**每次 dispatch 只发一次**（有界）：后续轮次的裁剪计入计时聚合，
                        // 不重复发 canonical 事件（诊断 §4.1 记录过连续 15+ 轮 removed=91 的噪声）。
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
                                    // 明确区分：这不是持久摘要压缩，完整会话记录仍然保留。
                                    durableCompaction = false,
                                    completeSessionHistoryRetained = true,
                                },
                                request.ExecutionIdentity?.TraceId,
                                CancellationToken.None);
                        }

                        // F3：`RemovedMessageCount > 0` 就是「未裁剪请求已越过有效上限」的证据
                        // （无需额外计量）。此时同步压缩比每轮裁剪请求副本更能保住会话记忆连续性；
                        // 软维护的「每 dispatch 一次」封顶**不得**屏蔽硬保护。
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
                            compactionEvidence = hard.DiagnosticEvidence;
                            turnTimings.RegisterCompactionAttempt(hard.DurationMs, hard.Compacted, hard.DeferredSoft);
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
                // 此后同 session 的后续请求覆盖 store 不会改写本次落账的 shape。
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

                // 只在续跑请求末尾追加固定提示，不改系统前缀或持久历史。重整上下文后再次核对结果。
                var resumeFailure = pendingRecovery is not null && !recovery!.HasLastResult(injectedHistory)
                    ? pendingRecovery : null;
                if (pendingRecovery is not null && resumeFailure is null)
                    injectedHistory.Add(new ChatMessage(ChatRole.User, UpstreamRecovery.Notice));
                pendingRecovery = null;

                var prefixStartedAt = DateTimeOffset.UtcNow;
                var prefixSw = System.Diagnostics.Stopwatch.StartNew();
                var prefixSnapshot = PrefixCacheSnapshotBuilder.Build(
                    injectedHistory,
                    llmTools,
                    prefixChangeReason: roundPrefixChangeReason);
                prefixSw.Stop();
                await RecordActivityAsync(
                    streamTrace,
                    component: RuntimeActivityComponents.AgentExecution,
                    operation: "agent.prefix_snapshot.build",
                    status: RuntimeActivityStatuses.Succeeded,
                    prefixStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: prefixSw.ElapsedMilliseconds,
                    summary: "Built prompt prefix snapshot for cache diagnostics.",
                    metadata: new Dictionary<string, string>
                    {
                        ["round"] = (round + 1).ToString(),
                        ["message_count"] = injectedHistory.Count.ToString(),
                        ["tool_count"] = llmTools.Count.ToString(),
                        ["prefix_hash"] = prefixSnapshot.PrefixHash ?? "",
                        ["history_anchor_hash"] = prefixSnapshot.HistoryAnchorHash ?? "",
                        ["prefix_change_reason"] = prefixSnapshot.PrefixChangeReason ?? "",
                        ["serialization_version"] = prefixSnapshot.SerializationVersion,
                    },
                    error: null,
                    ct: CancellationToken.None);
                lastPrefixSnapshot = prefixSnapshot;
                IAsyncEnumerator<StreamDelta> llmEnumerator;
                ReportLiveness(request, "llm.started");
                // Managed Work executions carry a host-bound budget carrier and must go through the invocation facade.
                var budgetAttempt = WorkBudgetAttempt.Create(request.ExecutionIdentity);
                WorkBudgetAttempt.RequireInvocationFacade(request.ExecutionIdentity, _llmInvocationService);
                if (budgetAttempt is not null)
                {
                    WorkBudgetAttempt.EnsureIdentityMatches(request.ExecutionIdentity, request.WorkspaceId,
                        instance.AgentInstanceId, request.SessionId);
                }
                if (_llmInvocationService is not null)
                {
                    llmEnumerator = _llmInvocationService.InvokeStreamAsync(new PuddingCode.Runtime.LlmInvocationRequest
                    {
                        InvocationId = agentInvocationId,
                        LocalEstimatedTokens = PuddingCode.Observability.LlmRequestCapture.Enabled
                            ? contextUsageSnapshot?.RawEstimatedTokens : null,
                        WorkspaceId = request.WorkspaceId,
                        SessionId = request.SessionId,
                        AgentInstanceId = instance.AgentInstanceId,
                        AgentTemplateId = request.AgentTemplateId,
                        Profile = RequireInvocationProfile(request),
                        Messages = injectedHistory,
                        Tools = llmTools,
                        PrefixSnapshot = prefixSnapshot,
                        ConfigOverride = effectiveLlmConfig,
                        BudgetAttempt = budgetAttempt,
                    }, ct).GetAsyncEnumerator(ct);
                }
                else
                {
                    // ADR-027 legacy fallback for tests only (LLM client)
                    _logger.LogWarning("[AgentExec:Stream] LlmInvocationService not wired, falling back to direct LLM client — session={Session}", request.SessionId);
                    llmEnumerator = _llmClient.ChatStreamAsync(
                        request.WorkspaceId,
                        request.SessionId,
                        request.AgentTemplateId,
                        injectedHistory,
                        tools: llmTools,
                        llmConfig: effectiveLlmConfig,
                        ct: ct).GetAsyncEnumerator(ct);
                }
                llmPrepareSw.Stop();
                turnTimings.EndPrepare(llmPrepareSw.ElapsedMilliseconds);
                loopCtx.Audit?.Request(prefixSnapshot, frozenTools.ExposurePlan.AvailableToolCount,
                    llmTools.Count, frozenTools.ExposurePlan.EvictedToolCount);
                turnTimings.BeginModelCall();
                await RecordActivityAsync(
                    streamTrace,
                    component: RuntimeActivityComponents.AgentExecution,
                    operation: "agent.llm.prepare",
                    status: RuntimeActivityStatuses.Succeeded,
                    llmPrepareStartedAt,
                    endedAt: DateTimeOffset.UtcNow,
                    durationMs: llmPrepareSw.ElapsedMilliseconds,
                    summary: "Prepared streaming LLM invocation before provider read.",
                    metadata: new Dictionary<string, string>
                    {
                        ["round"] = (round + 1).ToString(),
                        ["message_count"] = injectedHistory.Count.ToString(),
                        ["tool_count"] = llmTools.Count.ToString(),
                        ["estimated_context_tokens"] = (contextUsageSnapshot?.UsedTokens ?? 0).ToString(),
                        ["model_id"] = effectiveLlmConfig?.ModelId ?? "",
                        ["endpoint_host"] = SafeHost(effectiveLlmConfig?.Endpoint),
                        ["path"] = _llmInvocationService is not null ? "llm_invocation_service" : "direct_llm_client",
                        ["current_message_id"] = request.MessageId ?? "",
                        ["current_input_sha256"] = ComputeCurrentTurnInputHash(request),
                    },
                    error: null,
                    ct: CancellationToken.None);
                // Final preflight also covers protected/current input and post-compaction injection.
                // Failed compaction must never fall through to another oversized upload.
                var receivedDelta = false;
                Exception? llmException = resumeFailure ?? LlmRequestTextBudget.Validate(request, injectedHistory, llmTools, compactionFailureReason, compactionEvidence, warmPrefixMaintenance.ProtectionRequired);
                loopCtx.Audit?.Guard("text_budget", llmException is not null);
                var providerStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    while (llmException is null)
                    {
                        StreamDelta delta;
                        try
                        {
                            var hasNext = _frozenVisionContext is null
                                ? await llmEnumerator.MoveNextAsync()
                                : await _frozenVisionContext.MoveNextAsync(
                                    llmEnumerator, request.CallerLlmSnapshot);
                            if (!hasNext)
                                break;
                            delta = llmEnumerator.Current;
                            receivedDelta = true;
                        }
                        catch (Exception ex)
                        {
                            llmException = ex;
                            break;
                        }

                        if (turnTimings.ObserveProviderDelta(delta))
                        {
                            _logger.LogInformation(
                                "[AgentExec:Perf] PROVIDER_TTFT session={Session} round={Round} ttft={Ttft}ms headers={Headers}ms reasoning={Reasoning}ms content={Content}ms tool={Tool}ms source={Source}",
                                request.SessionId,
                                round + 1,
                                turnTimings.ProviderTtftMs,
                                turnTimings.ProviderHeadersMs,
                                turnTimings.ProviderFirstReasoningMs,
                                turnTimings.ProviderFirstContentMs,
                                turnTimings.ProviderFirstToolDeltaMs,
                                delta.ProviderDispatchElapsedMs is not null ? "provider_dispatch" : "local_model_call");
                        }

                        // 思维链增量 → thinking 事件
                        if (!string.IsNullOrEmpty(delta.ReasoningDelta))
                        {
                            roundThinkingFrames++;
                            reasoningBuf.Append(delta.ReasoningDelta);
                            ReportMeaningfulProgress(
                                request,
                                "llm.streaming.reasoning",
                                delta.ReasoningDelta);
                            var thinkingFrame = ServerSentEventFrame.Json(SseEventTypes.Thinking,
                                new { delta = delta.ReasoningDelta });
                            await Append(thinkingFrame);
                            yield return thinkingFrame;
                            _ = _eventBus?.EmitAsync(new StreamingEvent
                            {
                                Type = StreamingEventTypes.AgentThinking,
                                Data = new { delta = delta.ReasoningDelta }
                            }, ct);
                        }

                        // 文本增量 → delta 事件
                        if (!string.IsNullOrEmpty(delta.ContentDelta))
                        {
                            roundDeltaFrames++;
                            turnTimings.MarkFirstContentFrame();
                            var originalDelta = delta.ContentDelta;
                            replyBuf.Append(originalDelta);
                            ReportMeaningfulProgress(
                                request,
                                "llm.streaming.content",
                                originalDelta);
                            var deltaFrame = ServerSentEventFrame.Json(SseEventTypes.Delta,
                                new { delta = originalDelta });
                            await Append(deltaFrame);
                            yield return deltaFrame;
                            _ = _eventBus?.EmitAsync(new StreamingEvent
                            {
                                Type = StreamingEventTypes.AgentDelta,
                                Data = new { delta = originalDelta }
                            }, ct);
                        }

                        // 工具调用增量 → 累积
                        if (delta.ToolCallIndex != null)
                        {
                            if (ptc is { Hybrid: false })
                            {
                                var first = accumulatedToolCalls.FirstOrDefault();
                                invalidPtcDelta |= delta.ToolCallIndex != 0 ||
                                    (first?.Arguments.Length ?? 0) + (long)(delta.ToolCallArgsDelta?.Length ?? 0) > ptc.MaxArgumentChars ||
                                    (first?.Name.Length ?? 0) + (long)(delta.ToolCallNameDelta?.Length ?? 0) > "run_code".Length ||
                                    (first?.Id.Length > 0 && delta.ToolCallId is { } id && first.Id != id);
                                if (invalidPtcDelta)
                                {
                                    hasToolCalls = true;
                                    continue;
                                }
                            }
                            AccumulateToolCall(accumulatedToolCalls, delta);
                            if (delta.ToolCallIdWasSynthesized)
                                synthesizedToolCallIndexes.Add(delta.ToolCallIndex.Value);
                            hasToolCalls = true;
                            ReportMeaningfulProgress(
                                request,
                                "llm.streaming.tool_call",
                                $"{delta.ToolCallIndex}\u001f{delta.ToolCallId}\u001f" +
                                $"{delta.ToolCallNameDelta}\u001f{(ptc is null ? delta.ToolCallArgsDelta : null)}");
                        }

                        if (delta.Usage is not null)
                        {
                            usage = ApplyResolvedModelCapacity(delta.Usage, effectiveLlmConfig);
                            // R1：流式主调用按本轮身份落账，usage 才能配到上面冻结的准备记录。
                            RecordProviderContextUsageSnapshot(
                                request.SessionId,
                                usage,
                                _contextUsageSnapshotStore,
                                LlmCallPurposes.Agent,
                                agentInvocationId,
                                agentAttemptId);
                        }

                        if (delta.ContinuationState is not null)
                            continuationState = delta.ContinuationState;

                        if (!string.IsNullOrWhiteSpace(delta.FinishReason))
                            llmFinishReason = delta.FinishReason;

                        if (string.IsNullOrEmpty(delta.ReasoningDelta)
                            && string.IsNullOrEmpty(delta.ContentDelta)
                            && delta.ToolCallIndex is null)
                            ReportLiveness(request, "llm.streaming.keepalive");
                    }
                }
                finally
                {
                    await llmEnumerator.DisposeAsync();
                    turnTimings.EndModelCall();
                    loopCtx.Audit?.Usage(usage);
                }

                if (llmException is not null && !receivedDelta && !ct.IsCancellationRequested
                    && recovery is not null && recovery.TryStart(llmException, injectedHistory, out var causeCode))
                {
                    var delay = request.ExecutionIdentity!.Recovery!.Backoff;
                    _logger.LogWarning(
                        "[AgentExec] Upstream recovery command={CommandId} count=1 cause={Cause} delayMs={DelayMs}",
                        request.ExecutionIdentity.CommandId, causeCode, delay.TotalMilliseconds);
                    try
                    {
                        await Task.Delay(delay, ct);
                        pendingRecovery = llmException;
                        loopCtx.Audit?.Retry();
                        round--;
                        continue;
                    }
                    catch (OperationCanceledException cancelled) when (ct.IsCancellationRequested)
                    {
                        llmException = cancelled;
                    }
                }

                if (llmException is OperationCanceledException && ct.IsCancellationRequested)
                {
                    var deadlineReached =
                        request.ExecutionDeadlineUtc is { } deadline &&
                        DateTimeOffset.UtcNow >= deadline.AddMilliseconds(-250);
                    terminalStreamStatus = deadlineReached ? "timed_out" : "cancelled";
                    reply = deadlineReached
                        ? $"Execution timed out at {request.ExecutionDeadlineUtc:O}."
                        : "Execution cancelled.";
                    var terminationFrame = deadlineReached
                        ? ServerSentEventFrame.Json(
                            SseEventTypes.Error,
                            new
                            {
                                code = TerminalErrorCodes.ExecutionTimeout,
                                message = reply,
                                status = terminalStreamStatus,
                            })
                        : ServerSentEventFrame.Json(
                            SseEventTypes.Cancelled,
                            new { message = reply, status = terminalStreamStatus });
                    await Append(terminationFrame);
                    yield return terminationFrame;
                    break;
                }

                // LLM API 出错 → 发送结构化 error，并将本 turn 标记为终止错误。
                if (llmException != null)
                {
                    if (llmException is VisionPipelineException && visionContinuation.TryActivate(injectedHistory))
                    {
                        _logger.LogWarning(llmException, "[VisionTextContinuation] Retrying text turn with explicit historical image references session={Session}", request.SessionId);
                        loopCtx.Audit?.Retry();
                        round--;
                        continue;
                    }
                    if (!providerInputRecoveryAttempted
                        && LlmRequestBudgetGuard.TryGetProviderMaxInputTokens(llmException, out var providerMaxInputTokens))
                    {
                        providerInputRecoveryAttempted = true;
                        _contextUsageSnapshotStore?.RecordProviderInputLimitFailure(
                            request.SessionId,
                            providerMaxInputTokens);
                        _logger.LogWarning(
                            llmException,
                            "[AgentExec:ContextBudget] Provider rejected input length; recalibrating and retrying once session={Session} round={Round} providerMaxInput={ProviderMaxInput}",
                            request.SessionId,
                            round + 1,
                            providerMaxInputTokens);
                        loopCtx.Audit?.Retry();
                        round--;
                        continue;
                    }

                    consecutiveLlmFailures++;
                    var errorTimestampUtc = DateTimeOffset.UtcNow;
                    _logger.LogError(llmException,
                        "[AgentExec] LLM API error in streaming loop, round={Round} consecutiveLlmFailures={ConsecutiveFailures}",
                        round, consecutiveLlmFailures);
                    // 同一外部 API 瞬时故障导致的多次重试只计 1 次 fuse 错误
                    RuntimeFuseResult? fuse = null;
                    if (llmException is not VisionPipelineException && consecutiveLlmFailures == 1)
                    {
                        fuse = _runtimeControl?.RecordError(
                            request.SessionId,
                            RuntimeErrorKind.Api,
                            "llm",
                            llmException.Message);
                    }
                    else
                    {
                        // 后续连续失败仍检查 fuse 状态（可能被其他错误触发），但不重复计数
                        var status = _runtimeControl?.GetStatus(request.SessionId).Session;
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
                    if (llmException is VisionPipelineException visionError)
                    {
                        errMessage = visionError.UserMessage;
                    }
                    else if (fuse is { Triggered: true })
                    {
                        errMessage = fuse.Summary;
                    }
                    else if (consecutiveLlmFailures > 1)
                    {
                        errMessage = $"LLM 调用失败（第 {consecutiveLlmFailures} 次重试）: {llmException.Message}";
                    }
                    else
                    {
                        errMessage = fuse is { WarningLevel: not FuseWarningLevel.None }
                            ? $"{fuse.Summary}\n{llmException.Message}"
                            : $"LLM 调用失败: {llmException.Message}";
                    }
                    terminalStreamError = BuildStreamErrorDiagnostic(
                        request,
                        traceId: streamTrace.TraceId,
                        agentInstanceId: instance.AgentInstanceId,
                        llmConfig: effectiveLlmConfig,
                        round: round + 1,
                        maxRounds,
                        consecutiveFailures: consecutiveLlmFailures,
                        exception: llmException,
                        message: errMessage,
                        timestampUtc: errorTimestampUtc);
                    _logger.LogError(llmException,
                        "[AgentExec] Terminal stream error errorId={ErrorId} session={Session} messageId={MessageId} traceId={TraceId} location={Location}",
                        terminalStreamError.ErrorId,
                        terminalStreamError.SessionId,
                        terminalStreamError.MessageId ?? "",
                        terminalStreamError.TraceId ?? "",
                        terminalStreamError.Location);

                    var errFrame = ServerSentEventFrame.Json(SseEventTypes.Error, terminalStreamError);
                    await Append(errFrame);
                    yield return errFrame;
                    if (fuse is { Triggered: true })
                    {
                        faultedByFuse = true;
                        faultSummary = fuse.Summary;
                    }
                    reply = BuildStreamErrorDiagnosticMarkdown(terminalStreamError);
                    break;
                }

                // LLM 调用成功 → 重置连续失败计数
                consecutiveLlmFailures = 0;
                loopCtx.CostFeedback?.CompleteRound(System.Diagnostics.Stopwatch.GetElapsedTime(providerStarted), usage,
                    () => ContextUsageSnapshotStore.CountTokens(replyBuf.ToString(), effectiveLlmConfig?.ModelId)
                        + ContextUsageSnapshotStore.CountTokens(reasoningBuf.ToString(), effectiveLlmConfig?.ModelId)
                        + accumulatedToolCalls.Sum(call => ContextUsageSnapshotStore.CountTokens(call.Name + call.Arguments,
                            effectiveLlmConfig?.ModelId)));
                var llmOutputTruncated = AgentOutputTruncationPolicy.IsTruncated(llmFinishReason);
                var callIssue = PtcTurn.CallIssue.None;
                if (ptc is not null && hasToolCalls && !llmOutputTruncated)
                {
                    var calls = accumulatedToolCalls.Select(t => new ToolCall(t.Id, t.Name, t.Arguments)).ToArray();
                    if (invalidPtcDelta)
                        callIssue = PtcTurn.CallIssue.Incomplete;
                    else
                    {
                        callIssue = ptc.Capture(calls, llmFinishReason, llmTools, frozenTools, out var safeCalls);
                        for (int i = 0; i < safeCalls.Count; i++)
                        {
                            accumulatedToolCalls[i].Name = safeCalls[i].Name;
                            accumulatedToolCalls[i].Arguments = safeCalls[i].ArgumentsJson;
                        }
                    }
                    if (callIssue != PtcTurn.CallIssue.None) accumulatedToolCalls.Clear();
                }
                if (llmOutputTruncated)
                {
                    // Responses may finish while a function_call's JSON arguments are still
                    // incomplete. Preserve the provider output for audit/replay, but never run
                    // a truncated call in the current agent round.
                    hasToolCalls = false;
                    accumulatedToolCalls.Clear();
                    synthesizedToolCallIndexes.Clear();
                    _logger.LogWarning(
                        "[AgentExec:Stream] LLM response truncated finishReason={FinishReason} session={Session} round={Round} contentChars={ContentChars} reasoningChars={ReasoningChars}",
                        llmFinishReason,
                        request.SessionId,
                        round + 1,
                        replyBuf.Length,
                        reasoningBuf.Length);
                }
                ReportMeaningfulProgress(
                    request,
                    "llm.completed",
                    replyBuf + "\u001f" + string.Join(
                        "\u001e",
                        accumulatedToolCalls.Select(call => $"{call.Name}:{call.Arguments}")));

                // ADR-043 Prefix Hash 数据流修复：LLM 流式调用完成后将本轮 prefix snapshot
                // 与 usage 一起写入 TokenUsageEvents，供 agent_diagnostics cache_health
                // 统计 distinct_prefix_hashes（此前快照只写入活动/遥测日志，从未落库）。必须先于
                // usage SSE 暴露给 ConversationProjector，避免投影 fallback 与 direct row 发生竞态双写。
                if (usage is not null && _tokenUsageRecorder is not null)
                {
                    try
                    {
                        var canonicalToolNames = accumulatedToolCalls
                            .Select(call => HarnessToolCompatibilityAdapter
                                .Normalize(call.Name, call.Arguments)
                                .ToolName);
                        await _tokenUsageRecorder.RecordAttributedRequiredAsync(
                            usage,
                            sourceType: "agent_llm",
                            // 同 Buffered 路径：并入 RunId，避免同父 Turn 多派发时账本键相撞。
                            sourceId: $"{request.SessionId}:{streamTrace.TraceId}:{request.ExecutionIdentity?.RunId ?? "no-run"}:{round + 1}",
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
                            "[AgentExec:Stream] Token usage recording deferred session={Session} round={Round}",
                            request.SessionId, round + 1);
                    }
                }

                // direct attribution 已提交（或明确失败）后再发送 usage；失败时投影器仍可补记。
                if (usage is not null)
                {
                    var usageFrame = ServerSentEventFrame.Json(SseEventTypes.Usage, usage);
                    await Append(usageFrame);
                    yield return usageFrame;
                }

                var budgetAfterRound = usageBudgetTracker.RecordInvocationUsage(usage);
                loopCtx.Audit?.Guard("usage_budget", budgetAfterRound.ShouldStop);
                if (budgetAfterRound.ShouldStop)
                {
                    terminalStreamStatus = "budget_exhausted";
                    reply = budgetAfterRound.Message ?? "WorkUnit usage budget exhausted.";
                    _logger.LogWarning(
                        "[AgentExec:WorkUnitBudget] Stopped after streaming LLM round session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cacheHit={CacheHitTokens} cost={Cost}",
                        request.SessionId,
                        round + 1,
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
                            message = reply,
                            status = terminalStreamStatus,
                        });
                    await Append(budgetFrame);
                    yield return budgetFrame;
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
                    terminalStreamStatus = "failed";
                    reply = ptc.RejectionMessage(callIssue);
                    var invalid = ServerSentEventFrame.Json(SseEventTypes.Error, new { message = reply });
                    await Append(invalid);
                    yield return invalid;
                    break;
                }

                if (llmOutputTruncated)
                {
                    if (AgentOutputTruncationPolicy.ShouldRetry(
                            outputTruncationRecoveryAttempts,
                            round,
                            maxRounds))
                    {
                        loopCtx.Audit?.Retry();
                        outputTruncationRecoveryAttempts++;
                        history.Add(new ChatMessage(
                            ChatRole.User,
                            AgentOutputTruncationPolicy.RecoveryPrompt(replyBuf.Length > 0)));
                        _logger.LogWarning(
                            "[AgentExec:Stream] Recovering truncated provider output session={Session} round={Round} attempt={Attempt} contentChars={ContentChars} reasoningChars={ReasoningChars}",
                            request.SessionId,
                            round + 1,
                            outputTruncationRecoveryAttempts,
                            replyBuf.Length,
                            reasoningBuf.Length);
                        continue;
                    }

                    terminalStreamStatus = "llm_output_truncated";
                    reply = "Model output reached its limit before producing a complete action or answer.";
                    var truncatedFrame = ServerSentEventFrame.Json(
                        SseEventTypes.Error,
                        new
                        {
                            code = "llm_output_truncated",
                            message = reply,
                            status = terminalStreamStatus,
                        });
                    await Append(truncatedFrame);
                    yield return truncatedFrame;
                    break;
                }

                // 无工具调用 → 终止循环，replyBuf 即为最终回复
                endedWithTools = hasToolCalls;
                if (!hasToolCalls)
                {
                    reply = replyBuf.Length > 0
                        ? replyBuf.ToString()
                        : "（Agent 未返回可展示文本）";

                    // 极短回复保护：如果已执行过工具但回复太短且未到达最后轮，继续Loop给LLM机会补充
                    // A complete inspected result can legitimately be a number, filename or short JSON.
                    var concisePtcAnswer = ptc is { HasCompleteOutput: true } && replyBuf.Length > 0 &&
                        !string.IsNullOrWhiteSpace(reply);
                    if (ptc is not { AnswerOnly: true } && !concisePtcAnswer && hasExecutedAnyTool &&
                        reply.Length < 30 && round < maxRounds - 1)
                    {
                        consecutiveShortReplies++;
                        if (consecutiveShortReplies <= 2)
                        {
                            loopCtx.Audit?.Retry();
                            loopCtx.Audit?.Guard("short_reply", true);
                            _logger.LogWarning("[AgentExec] Short reply={Len} chars, retrying round={Round}",
                                reply.Length, round);
                            history.Add(new ChatMessage(ChatRole.User,
                                $"[SYSTEM] Your response was very short ({reply.Length} chars). " +
                                "Please provide a complete, helpful response summarizing the tool results."));
                            continue;
                        }
                    }

                    var assistantReasoningContent = reasoningBuf.Length > 0
                        ? reasoningBuf.ToString()
                        : null;
                    history.Add(new ChatMessage(ChatRole.Assistant, reply,
                        ReasoningContent: assistantReasoningContent,
                        ContinuationState: continuationState) { SourceTurnId = request.ExecutionIdentity?.TurnId });
                    if (round < maxRounds - 1)
                    {
                        var lateSteeringCount = await TryInjectSteeringMessageAsync(
                            request,
                            instance.AgentInstanceId,
                            history,
                            round,
                            streamTrace,
                            ct);
                        loopCtx.Audit?.Steering(lateSteeringCount);
                        if (lateSteeringCount > 0)
                        {
                            _logger.LogInformation(
                                "[AgentExec:Steering] Continuing after {Count} late steering message(s) session={Session} round={Round}",
                                lateSteeringCount,
                                request.SessionId,
                                round + 1);
                            continue;
                        }
                    }
                    break;
                }
                consecutiveShortReplies = 0;

                // 诊断：轮次帧统计
                _logger.LogInformation(
                    "[AgentExec:Stream:Round] session={Session} round={Round} deltaFrames={Deltas} thinkingFrames={Think} toolCalls={Tools} elapsedMs={Ms}",
                    request.SessionId, round, roundDeltaFrames, roundThinkingFrames, accumulatedToolCalls.Count, roundSw.ElapsedMilliseconds);

                // 有工具调用 → 构建 Assistant 消息 + 发送 tool_call/tool_result 帧
                _logger.LogDebug("[Diag] Tool calls found session={Session} round={Round} count={Count} names={Names}",
                    request.SessionId, round, accumulatedToolCalls.Count,
                    string.Join(",", accumulatedToolCalls.Select(t => t.Name)));
                if (synthesizedToolCallIndexes.Count > 0)
                {
                    _logger.LogWarning(
                        "[LlmProtocolCompat] Synthesized tool call IDs session={Session} round={Round} count={Count} model={Model} endpointHost={EndpointHost}",
                        request.SessionId,
                        round,
                        synthesizedToolCallIndexes.Count,
                        effectiveLlmConfig?.ModelId ?? "",
                        SafeHost(effectiveLlmConfig?.Endpoint));
                }
                var assistantToolCalls = accumulatedToolCalls
                    .Select(tc =>
                    {
                        var compatibility = HarnessToolCompatibilityAdapter.Normalize(tc.Name, tc.Arguments);
                        return new ToolCall(tc.Id, compatibility.ToolName, compatibility.ArgumentsJson);
                    })
                    .ToList();
                var assistantContent = replyBuf.Length > 0
                    ? replyBuf.ToString()
                    : null;
                var toolRoundMessages = new List<ChatMessage>
                {
                    new(
                        ChatRole.Assistant,
                        assistantContent,
                        ToolCalls: assistantToolCalls,
                        ReasoningContent: reasoningBuf.Length > 0 ? reasoningBuf.ToString() : null,
                        ContinuationState: continuationState),
                };

                // 逐个工具调用：发送 tool_call → 执行 → 发送 tool_result
                var stopAfterTool = false;
                foreach (var tc in assistantToolCalls)
                {
                    var toolDecision = _runtimeControl?.CanInvokeTool(request.SessionId, tc.Name);
                    loopCtx.Audit?.Guard("tool_control", toolDecision is { Allowed: false });
                    if (toolDecision is { Allowed: false })
                    {
                        var fuse = _runtimeControl!.RecordError(
                            request.SessionId,
                            RuntimeErrorKind.Tool,
                            tc.Name,
                            toolDecision.Message);
                        faultedByFuse = fuse.Triggered || _runtimeControl.GetStatus(request.SessionId).Session?.State == SessionState.Faulted;
                        faultSummary = fuse.Summary;
                        reply = fuse.Summary;
                        var blockedFrame = ServerSentEventFrame.Json(SseEventTypes.Error, new { message = fuse.Summary });
                        await Append(blockedFrame);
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
                            presentation = ProjectPresentation(tc.Name, tc.ArgumentsJson, null),
                        });
                    ReportLiveness(request, $"tool.started:{tc.Name}");
                    await Append(toolCallFrame);
                    yield return toolCallFrame;

                    _runtimeControl?.MarkSessionWaitingForTool(request.SessionId);
                    _ = _eventBus?.EmitAsync(new StreamingEvent
                    {
                        Type = StreamingEventTypes.AgentToolCall,
                        Data = new { name = tc.Name, arguments = tc.ArgumentsJson, toolCallId = tc.Id }
                    }, ct);

                    var toolArgsJson = ToolArgumentPolicy.ForDispatch(tc.ArgumentsJson);
                    var safeToolArgs = await _keyVaultService.StripAsync(toolArgsJson, ct);
                    var repeatKey = $"{tc.Name}|{toolArgsJson}";
                    var toolStartedAt = DateTimeOffset.UtcNow;
                    var toolSw = System.Diagnostics.Stopwatch.StartNew();
                    loopCtx.Audit?.BeginTool(tc.Name);
                    SkillResult result;
                    TokenUsageDto? delegatedUsage = null;
                    var executionBlocked = DenyGuestToolCall(
                            request.Origin,
                            tc.Name,
                            out result,
                            request.ConfigurationAgentInstanceId ?? instance.AgentInstanceId)
                        || (recovery is not null && recovery.BlockReplay(tc, out result))
                        || failedToolCallTracker.TryCreateBlockedResult(repeatKey, out result);
                    if (!executionBlocked && _toolInvocationService is not null)
                    {
                        var invocation = new PuddingCode.Runtime.ToolInvocationRequest
                        {
                            WorkspaceId = request.WorkspaceId ?? string.Empty,
                            SessionId = request.SessionId,
                            AgentInstanceId = instance.AgentInstanceId,
                            ConfigurationAgentInstanceId =
                                request.ConfigurationAgentInstanceId ?? instance.AgentInstanceId,
                            WorkingDirectory = request.WorkingDirectory,
                            AgentTemplateId = request.AgentTemplateId,
                            InboundMessageId = request.MessageId,
                            ToolCallId = tc.Id,
                            ToolName = tc.Name,
                            ArgumentsJson = toolArgsJson,
                            CapabilityPolicy = effectiveCapability,
                            DiscoverableToolIds = frozenTools.DiscoverableToolIds,
                            Trace = streamTrace,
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
                            : await ptc.InvokeAsync(invocation, failedToolCallTracker, ptcRepeats!,
                                _guardrails.MaxSameToolRepeat, ct);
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
                        result = await _skillRuntime.InvokeAsync(
                            tc.Name,
                            new SkillInvokeRequest
                            {
                                AgentInstanceId = instance.AgentInstanceId,
                                WorkspaceId = request.WorkspaceId ?? string.Empty,
                                SessionId = request.SessionId,
                                Input = ExtractInputFromJson(toolArgsJson),
                                Parameters = ExtractParametersFromJson(toolArgsJson),
                            },
                            effectiveCapability,
                            ct);
                    }
                    if (!executionBlocked)
                        result = failedToolCallTracker.Observe(repeatKey, result);
                    toolSw.Stop();
                    turnTimings.RegisterToolCall(toolSw.ElapsedMilliseconds);
                    loopCtx.Audit?.Tool(tc.Name, toolArgsJson, result, executionBlocked);

                    // 流式路径必须与 Buffered 路径产出同一份工具活动流：
                    // tool_stats 读的是 runtime_activity 的 tool_runner，而本方法此前只写 telemetry 指标不写活动。
                    // 2026-11-26 实测后果：主会话累计 72181 条 agent_execution / 47142 条 llm_gateway，
                    // tool_runner 全表非子代理行为 0 条 —— 工具诊断对主循环完全失明，且会把「窗口内没有」
                    // 渲染成「工具不存在」。
                    var streamToolArgsHash = ComputeSha256Hash(toolArgsJson ?? "");
                    if (result.Success)
                    {
                        await RecordActivityAsync(
                            streamTrace,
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
                                ["session_id"] = request.SessionId,
                            },
                            error: null,
                            ct: CancellationToken.None);
                    }
                    else
                    {
                        await RecordActivityAsync(
                            streamTrace,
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
                                ["error_message"] = Truncate(result.Error ?? "", 500),
                                ["session_id"] = request.SessionId,
                            },
                            error: new Exception(result.Error),
                            ct: CancellationToken.None);
                    }

                    await RecordToolMetricAsync(
                        streamTrace,
                        tc.Name,
                        tc.Id,
                        instance.AgentInstanceId,
                        request.SessionId,
                        round,
                        totalToolCalls + 1,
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

                    hasExecutedAnyTool = true;
                    totalToolCalls = ptc?.Used ?? (totalToolCalls + 1);
                    // 工具曝光预算的 LRU 依据：实际执行过的工具优先保留在下一轮可见集。
                    _sessionManager.TouchToolUsage(request.SessionId, tc.Name);
                    ObserveToolExecutionFacts(
                        tc.Name,
                        result.Success,
                        result.Output,
                        result.Error,
                        ref toolFailureCount,
                        ref trailingToolFailureCount,
                        ref toolOutputTruncatedCount,
                        ref toolOutputChars,
                        ref firstToolFailureSummary);
                    lastToolResult = result.Success
                        ? $"已完成: {(result.Output?.Length > 0 ? Truncate(result.Output!, 200) : "(空输出)")}"
                        : $"执行失败: {(result.Error?.Length > 0 ? Truncate(result.Error!, 200) : "(未知错误)")}";
                    ReportMeaningfulProgress(
                        request,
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
                        presentation = ProjectPresentation(tc.Name, tc.ArgumentsJson, result.Output),
                    });
                    await Append(toolResultFrame);
                    yield return toolResultFrame;

                    // The fuse has already cancelled ct. Report the failure before any more
                    // token-dependent work and never project it as a successful assistant reply.
                    if (_runtimeControl?.GetStatus(request.SessionId).Session?.State == SessionState.Faulted)
                    {
                        var paused = ServerSentEventFrame.Json(SseEventTypes.Error, new
                        {
                            errorCode = TerminalErrorCodes.ExecutionStalled,
                            message = RuntimeControlDecision.SessionFaulted.Message
                        });
                        await Append(paused);
                        yield return paused;
                        yield break;
                    }

                    _ = _eventBus?.EmitAsync(new StreamingEvent
                    {
                        Type = StreamingEventTypes.AgentToolResult,
                        Data = new { name = tc.Name, toolCallId = tc.Id, status = result.Status, exitCode = result.ExitCode, output = result.Output, error = result.Error }
                    }, ct);

                    SearchToolsTelemetry.RecordToolCalled(request.SessionId, tc.Name, _logger);
                    var newlyLoadedToolCount = ToolExposurePlanner.RegisterSearchResult(
                        tc.Name,
                        result.Success,
                        result.Output,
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
                            "[AgentExec:ToolDiscovery] Stream loaded {AddedCount} and promoted {PromotedCount} tool definition(s) for next LLM round session={Session} visibleToolCount={VisibleToolCount} exposureRevision={ExposureRevision} changeReason={ChangeReason} loadedTools={LoadedTools}",
                            newlyLoadedToolCount,
                            promotion.PromotedToolCount,
                            request.SessionId,
                            llmTools.Count,
                            promotion.ExposureRevision,
                            promotion.ChangeReason,
                            SummarizeToolNames(loadedToolIds));
                    }
                    var toolDiscoveryStalled = toolDiscoveryLoopTracker.Observe(tc.Name);

                    // ── terminal_execute 兼容入口：立即转为后台 terminal job ──
                    if (tc.Name is "terminal_execute" && result.Success)
                    {
                        var pid = (result.Output ?? string.Empty).Trim();
                        var finalInfo = _terminalManager.ListProcesses(request.SessionId)
                            .FirstOrDefault(p => p.ProcessId == pid);
                        var snapshot = await _terminalManager.ReadOutputAsync(
                            pid,
                            offset: 0,
                            maxLines: 40,
                            maxChars: 4_000,
                            ct);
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
                        var terminalPayload = BuildTerminalExecuteToolPayload(
                            pid,
                            finalInfo,
                            snapshot is null ? string.Empty : string.Join(Environment.NewLine, snapshot.Lines),
                            snapshot?.NextOffset ?? 0);
                        var boundedTerminalPayload = await ToolResultContextPolicy.MaterializeAsync(
                            terminalPayload,
                            request.WorkingDirectory,
                            request.SessionId,
                            tc.Name,
                            tc.Id,
                            _logger,
                            ct, loopCtx.Audit);
                        toolRoundMessages.Add(new ChatMessage(ChatRole.Tool, boundedTerminalPayload, ToolCallId: tc.Id));
                        loopCtx.CostFeedback?.RecordTool(toolRoundMessages[^1], toolSw.Elapsed, delegatedUsage);
                        _runtimeControl?.MarkSessionRunning(request.SessionId);
                        continue;
                    }

                    // 工具结果追加到历史（非 terminal 工具）
                    result = await FireToolResultTransformersAsync(loopCtx, round, tc.Name, toolArgsJson, result, ct);
                    var toolPayloadRaw = result.Success
                        ? $"✅ Tool '{tc.Name}' succeeded (exit={result.ExitCode}):\n{result.Output}"
                        : BuildToolFailurePayload(tc.Name, result, request.SessionId, isPermissionError:
                            result.Error?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true ||
                            result.Error?.Contains("not allowed", StringComparison.OrdinalIgnoreCase) == true ||
                            result.Error?.Contains("rejected", StringComparison.OrdinalIgnoreCase) == true);
                    var toolPayload = await ToolResultContextPolicy.MaterializeAsync(
                        toolPayloadRaw,
                        request.WorkingDirectory,
                        request.SessionId,
                        tc.Name,
                        tc.Id,
                        _logger,
                        ct, loopCtx.Audit);
                    toolRoundMessages.Add(new ChatMessage(ChatRole.Tool, toolPayload, ToolCallId: tc.Id,
                        ContentParts: result.ContentParts));
                    loopCtx.CostFeedback?.RecordTool(toolRoundMessages[^1], toolSw.Elapsed, delegatedUsage);
                    if (delegatedUsage is not null)
                    {
                        var delegatedBudget = usageBudgetTracker.RecordDelegatedUsage(delegatedUsage);
                        loopCtx.Audit?.Guard("usage_budget", delegatedBudget.ShouldStop);
                        if (delegatedBudget.ShouldStop)
                        {
                            terminalStreamStatus = "budget_exhausted";
                            reply = delegatedBudget.Message ?? "WorkUnit usage budget exhausted by delegated execution.";
                            stopAfterTool = true;
                            _logger.LogWarning(
                                "[AgentExec:WorkUnitBudget] Stopped after delegated execution session={Session} round={Round} code={Code} input={InputTokens} output={OutputTokens} cacheHit={CacheHitTokens} cost={Cost}",
                                request.SessionId,
                                round + 1,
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
                                    message = reply,
                                    status = terminalStreamStatus,
                                });
                            await Append(delegatedBudgetFrame);
                            yield return delegatedBudgetFrame;
                            break;
                        }
                    }
                    loopCtx.Audit?.Guard("tool_discovery", toolDiscoveryStalled);
                    if (toolDiscoveryStalled)
                    {
                        faultedByFuse = true;
                        faultSummary = BuildToolDiscoveryStalledMessage(
                            toolDiscoveryLoopTracker.ConsecutiveCalls);
                        reply = faultSummary;
                        terminalStreamStatus = "failed";
                        stopAfterTool = true;
                        _logger.LogError(
                            "[AgentExec:ToolDiscovery] {Error} session={Session} round={Round}",
                            faultSummary,
                            request.SessionId,
                            round + 1);
                        var stalledFrame = ServerSentEventFrame.Json(
                            SseEventTypes.Error,
                            new
                            {
                                code = TerminalErrorCodes.ExecutionStalled,
                                message = faultSummary,
                                status = terminalStreamStatus,
                            });
                        await Append(stalledFrame);
                        yield return stalledFrame;
                        break;
                    }
                    _runtimeControl?.MarkSessionRunning(request.SessionId);
                }
                if (stopAfterTool)
                    break;

                // Commit the tool protocol round only after every advertised
                // tool call has a matching result. Frames may already have been
                // emitted, but incomplete provider history is never published.
                history.AddRange(toolRoundMessages);
                recovery?.Committed(assistantToolCalls);
                if (ptc?.StopMessage is { } stopMessage)
                {
                    terminalStreamStatus = "failed";
                    reply = stopMessage;
                    var stopped = ServerSentEventFrame.Json(SseEventTypes.Error, new { message = reply });
                    await Append(stopped);
                    yield return stopped;
                    break;
                }
                // 下一轮 LLM 调用，模型可根据工具结果继续生成
            }

            // ── 后处理：记忆写入 + JSONL + 历史裁剪 ─────────────────
            if (faultedByFuse && !string.IsNullOrWhiteSpace(faultSummary))
            {
                history.Add(new ChatMessage(ChatRole.Assistant, faultSummary));
            }
            if (terminalStreamStatus is null)
                TryEnqueueStreamJsonl(request, instance.AgentInstanceId, reply, usage);

            if (terminalStreamStatus is null
                && (template.Memory?.EnableSessionMemory == true
                 || template.Memory?.EnableWorkspaceMemory == true))
            {
                _memory.WriteBack(
                    reply,
                    request.SessionId,
                    request.WorkspaceId,
                    instance.AgentInstanceId,
                    instance.AgentInstanceId);
            }

            // Execution receipts belong in session diagnostics. AutoDream extracts durable, sourced notes.

            if (terminalStreamStatus is null
                && !request.SuppressContextAutoCompaction)
            {
                // T5：可选维护移到**终态之后** —— 不再让 done 帧与结果返回被维护耗时拖住
                // （事故实测最坏 20.760 s / 22.854 s 就发生在终态前的同步压缩上）。
                // 快照在此同步取（Turn 内），避免维护与后续 Turn 并发遍历同一个 List。
                var maintenanceSnapshot = history.ToList();
                _postTurnMaintenance.Schedule(
                    request.WorkspaceId,
                    request.SessionId,
                    "stream_post_turn_auto_compaction",
                    maintenanceCt => _contextManager.TrimHistoryAsync(
                        request.SessionId,
                        maintenanceSnapshot,
                        effectiveLlmConfig?.MaxContextTokens ?? 0,
                        preferDbContextWindow: true,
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
                    candidateKey: "stream:" + WarmPrefixCompaction.ComputeRevisionHash(maintenanceSnapshot));
            }
            _contextManager.TouchHistoryAccess(request.SessionId, sessionTimeout);
            _sessionManager.Touch(request.SessionId);
            _runtimeSessionStore.Touch(request.SessionId);

            // 子代理的 terminal 状态必须来自执行事实，而不是只看最终是否有文本。
            // 这能阻止 “工具超时/失败后 LLM 输出一段解释文本” 被上层误标为成功。
            var streamSuccess = terminalStreamStatus is null
                && terminalStreamError is null
                && (reply != "(no response)" || hasExecutedAnyTool);
            if (AgentExecutionOutcomePolicy.ShouldDowngradeSuccessfulExecution(streamSuccess, toolFailureCount, trailingToolFailureCount, reply))
            {
                _logger.LogWarning(
                    "[AgentExec:OutcomePolicy] Downgraded stream completion to Failed after {TrailingFailures} trailing tool failures. Session={Session}",
                    trailingToolFailureCount, request.SessionId);
                terminalStreamStatus = "failed";
                streamSuccess = false;
            }
            var exhausted = endedWithTools && streamRoundsStarted >= maxRounds && !faultedByFuse
                && terminalStreamStatus is null && terminalStreamError is null;
            loopCtx.Audit?.Guard("max_rounds", exhausted);
            loopCtx.Audit?.Guard("max_elapsed", terminalStreamStatus == "timed_out");
            var stopReason = terminalStreamStatus switch
            {
                "cancelled" => AgentLoopStopReason.Cancelled,
                "timed_out" => AgentLoopStopReason.MaxElapsedReached,
                "budget_exhausted" => AgentLoopStopReason.BudgetExhausted,
                _ when exhausted || hitToolLimit => AgentLoopStopReason.MaxRoundsReached,
                _ when !streamSuccess || faultedByFuse => AgentLoopStopReason.Failed,
                _ => AgentLoopStopReason.Done
            };
            // Hook 与审计共享最终结论，失败降级前不能发送成功通知。
            var postLoopCt = stopReason == AgentLoopStopReason.Done ? ct : CancellationToken.None;
            if (stopReason == AgentLoopStopReason.Done)
                await FireHooksAsync(h => h.OnCompletedAsync(loopCtx, reply, postLoopCt));
            await FireHooksAsync(h => h.OnLoopCompleteAsync(loopCtx, reply, stopReason, postLoopCt));
            if (stopReason == AgentLoopStopReason.Done)
                TryEnqueueSubconsciousConsolidationFallback(request, instance.AgentInstanceId, reply);

            _logger.LogInformation(
                "[AgentExec] STREAM end session={Session} replyLen={Len} usage={Usage}",
                request.SessionId, reply.Length, usage?.TotalTokens);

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
                        _logger.LogWarning(ex, "[AgentExec] Stream session archive failed");
                    }
                });
            }

            var finalUsage = usageBudgetTracker.CreateUsageSnapshot() ?? usage
                ?? new TokenUsageDto { ContextWindowTokens = effectiveLlmConfig?.MaxContextTokens ?? 0 };
            finalUsage = finalUsage with { ContextWindowTokens = usage?.ContextWindowTokens ?? effectiveLlmConfig?.MaxContextTokens };
            // 如果 LLM 未产生有效回复，但工具已执行，用最后工具结果作为回复
            if (reply == "(no response)" && hasExecutedAnyTool)
            {
                reply = lastToolResult;
            }
            _logger.LogDebug("[Diag] Stream done session={Session} replyLen={Len} totalToolCalls={Ttc}",
                request.SessionId, reply.Length, totalToolCalls);

            // 完成子代理运行归档（ADR-021）
            var streamError = streamSuccess
                ? null
                : terminalStreamError?.Message
                  ?? (terminalStreamStatus == "failed" ? reply : firstToolFailureSummary)
                  ?? "No response generated";
            await TryCompleteSubAgentRunAsync(
                streamSubAgentRunId, request.SessionId, streamSuccess,
                reply, streamError,
                streamRoundsStarted, totalToolCalls, perfTotalSw.ElapsedMilliseconds,
                toolFailureCount, toolOutputTruncatedCount, toolOutputChars, firstToolFailureSummary,
                terminalStreamStatus,
                request.ExecutionIdentity,
                CancellationToken.None);

                        // T-301: voice.enabled — 从 Agent 配置中读取。
            // 当 Agent 在消息中设置 voice 标记时自动触发 TTS 朗读。
            var voiceEnabled = true;
            var voiceTtsText = (string?)null;

            loopCtx.Audit?.Stop(stopReason);
            turnTimings.MarkCompleted();
            _logger.LogInformation(
                "[AgentExec:Perf] TURN_COMPLETE session={Session} total={Total}ms contextReady={ContextReady}ms providerTtft={Ttft}ms firstContent={FirstContent}ms model={Model}ms tools={Tool}ms rounds={Rounds} toolCalls={ToolCalls}",
                request.SessionId,
                turnTimings.ElapsedMs,
                turnTimings.ContextReadyMs,
                turnTimings.ProviderTtftMs,
                turnTimings.FirstContentFrameMs,
                turnTimings.ModelMs,
                turnTimings.ToolMs,
                streamRoundsStarted,
                totalToolCalls);

            var doneFrame = ServerSentEventFrame.Json(SseEventTypes.Done, new
            {
                reply,
                usage = finalUsage,
                prefixSnapshot = lastPrefixSnapshot,
                timings = turnTimings.ToPayload(),
                traceId = streamTrace.TraceId,
                sessionId = request.SessionId,
                messageId = request.MessageId,
                isError = terminalStreamError is not null || terminalStreamStatus is not null,
                error = terminalStreamError,
                errorId = terminalStreamError?.ErrorId,
                errorMessage = terminalStreamError?.Message
                    ?? (terminalStreamStatus is null ? null : reply),
                terminalStatus = terminalStreamStatus,
                errorLocation = terminalStreamError?.Location,
                errorTimestampUtc = terminalStreamError?.TimestampUtc,
                errorCode = terminalStreamError?.ErrorCode,
                // 界面按因果码本地化（标题/大概原因/建议动作），并可直接取 error.reportText / error.reportJson
                // 作为「复制诊断信息」「下载 JSON」的载荷（可诊断基础设施设计 §12）。
                causeCode = terminalStreamError?.CauseCode,
                causeTitle = terminalStreamError?.CauseTitle,
                causeShortCause = terminalStreamError?.CauseShortCause,
                remediationHint = terminalStreamError?.RemediationHint,
                retryable = terminalStreamError?.Retryable,
                causePhase = terminalStreamError?.CausePhase,
                errorReportVersion = terminalStreamError?.ReportVersion,
                errorEvidence = terminalStreamError?.EvidenceJson,
                toolFailureCount,
                trailingToolFailureCount,
                toolOutputTruncatedCount,
                toolOutputChars,
                toolFailureSummary = firstToolFailureSummary,
                voice = voiceEnabled ? new { enabled = true, tts_text = voiceTtsText } : new { enabled = false, tts_text = (string?)null },
            });
            await Append(doneFrame);
            streamCompletedSuccessfully =
                terminalStreamError is null && terminalStreamStatus is null;
            if (!faultedByFuse
                && terminalStreamError is null
                && terminalStreamStatus is null)
                _runtimeControl?.MarkSessionCompleted(request.SessionId);
            yield return doneFrame;
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                _logger.LogInformation("[AgentExec] STREAM cancelled session={Session}", request.SessionId);
                await FireHooksAsync(h => h.OnCancelledAsync(loopCtx, CancellationToken.None));
            }

            _controlRegistry.Remove(request.SessionId);
            _skillPackageRegistry.Remove(instance.AgentInstanceId);
            _contextManager.MarkSessionExecutionCompleted(request.SessionId);
            // 落库成本按轮观测：Append 在每个 yield 之前 await，若这里显著增长，才值得做有界批量写入。
            _logger.LogInformation(
                "[AgentExec:Perf] STREAM_PERSIST session={Session} appendCount={Count} appendTotalMs={Total}ms totalElapsed={Elapsed}ms",
                request.SessionId, pipelineDiagnostics.AppendCount, pipelineDiagnostics.AppendTotalMs,
                perfTotalSw.ElapsedMilliseconds);
            await RecordStreamPipelineDiagnosticsAsync(
                streamTrace,
                pipelineDiagnostics,
                streamCompletedSuccessfully
                    ? TelemetryMetricStatuses.Succeeded
                    : ct.IsCancellationRequested
                        ? TelemetryMetricStatuses.Cancelled
                        : TelemetryMetricStatuses.Recorded,
                CancellationToken.None);
        }
    }
}
