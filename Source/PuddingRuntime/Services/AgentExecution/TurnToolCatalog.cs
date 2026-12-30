using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

internal sealed class TurnToolCatalog(AgentTurnOrchestrator services)
{
    internal HashSet<string> LoadTurnToolIds(RuntimeDispatchRequest request, PtcTurn? ptc)
    {
        var loadedToolIds = services._sessionManager.GetLoadedToolIds(request.SessionId);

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
                services._sessionManager.RememberLoadedToolIds(request.SessionId, missingPreload);
                foreach (var preloadedId in missingPreload)
                    loadedToolIds.Add(preloadedId);
                services._logger.LogInformation(
                    "[AgentExec] Preloaded {Count} tool(s) session={Session} tools={Tools}",
                    missingPreload.Count, request.SessionId, string.Join(",", missingPreload));
            }
        }
        return loadedToolIds;
    }

    /// <summary>
    /// 合并 DB 策略与代码模板策略。DB 为主（覆盖布尔标志），
    /// 但 DefaultToolNames / RequiresGrantToolNames 合并两源，不丢失代码内置的默认工具。
    /// 若无 DB 策略，直接使用模板策略。
    /// </summary>
    internal IReadOnlyList<LlmToolDefinition> BuildRuntimeToolDefinitions(
        CapabilityPolicy? capability,
        AgentTemplateDefinition? template,
        RuntimeDispatchRequest request)
    {
        var source = services._toolSchemaService is not null ? "tool-schema-service" : "legacy-skill-runtime";
        var tools = (services._toolSchemaService?.BuildLlmTools(capability, request.WorkspaceId, ToolCatalogContext(request))
                    ?? services._skillRuntime.BuildLlmTools(capability))
            .ToList();
        var registryToolCount = tools.Count;
        var removedSubAgentTool = false;

        var isSubAgent = request.ExecutionIdentity?.Kind == RuntimeExecutionKind.SubAgent;
        var canSubDelegate = ShouldExposeSubAgentTool(request);

        // Main agents keep the complete schema. Sub-agents only receive tools allowed by the
        // explicit exposure class, capability whitelist and delegation-depth gate.
        if (isSubAgent && !canSubDelegate)
        {
            removedSubAgentTool = tools.RemoveAll(t => t.Name.Equals("spawn_sub_agent", StringComparison.OrdinalIgnoreCase)) > 0;
        }
        if (isSubAgent)
        {
            tools.RemoveAll(t => t.SubAgentExposure == SubAgentExposure.MainAgentOnly);
            if (!canSubDelegate)
                tools.RemoveAll(t => t.SubAgentExposure == SubAgentExposure.DelegatedSubAgent);
        }

        if (template?.AllowedSkillIds is not { Count: > 0 })
        {
            services._logger.LogDebug(
                "[AgentExec:Tools] Runtime tool definitions session={Session} template={Template} source={Source} registryToolCount={RegistryToolCount} afterSubAgentGateCount={AfterSubAgentGateCount} finalToolCount={FinalToolCount} removedSubAgentTool={RemovedSubAgentTool} templateAllowedCount={TemplateAllowedCount} tools={Tools}",
                request.SessionId,
                request.AgentTemplateId,
                source,
                registryToolCount,
                tools.Count,
                tools.Count,
                removedSubAgentTool,
                0,
                SummarizeToolDefinitions(tools));
            return ApplyToolProfile(tools, request, capability, template);
        }

        var allowed = new HashSet<string>(template.AllowedSkillIds, StringComparer.OrdinalIgnoreCase);
        var owners = services._toolSchemaService?.ContextualPolicyOwners(ToolCatalogContext(request));
        var filtered = tools
            .Where(t => allowed.Contains(t.Name) || owners?.TryGetValue(t.Name, out var owner) == true && allowed.Contains(owner))
            .ToList();
        services._logger.LogDebug(
            "[AgentExec:Tools] Runtime tool definitions session={Session} template={Template} source={Source} registryToolCount={RegistryToolCount} afterSubAgentGateCount={AfterSubAgentGateCount} finalToolCount={FinalToolCount} removedSubAgentTool={RemovedSubAgentTool} templateAllowedCount={TemplateAllowedCount} tools={Tools}",
            request.SessionId,
            request.AgentTemplateId,
            source,
            registryToolCount,
            tools.Count,
            filtered.Count,
            removedSubAgentTool,
            template.AllowedSkillIds.Count,
            SummarizeToolDefinitions(filtered));
                return ApplyToolProfile(filtered, request, capability, template);
    }

    /// <summary>
    /// P0-6：在用户 Turn（一次 RuntimeDispatchRequest dispatch）边界一次性构建工具 catalog 与
    /// 初始可见清单。Buffered/Streaming 两条路径共用本 helper（禁止两路逻辑漂移）。catalog、
    /// capability 与每个工具的 schema 在 dispatch 内冻结；search_tools 激活只允许在 LLM round
    /// 边界单调追加可见定义，当前 provider request 绝不原地变化。
    /// committedToolIds = dispatch 开始时的 loadedToolIds 快照（CreatePlan committed 参数生产接线，
    /// 防可见集收缩）。冻结清单是 dispatch 生命周期内的临时对象：不落盘、不写回。
    /// </summary>
    internal FrozenToolManifest BuildFrozenToolManifest(
        CapabilityPolicy? capability,
        AgentTemplateDefinition? template,
        RuntimeDispatchRequest request,
        HashSet<string> loadedToolIds, PtcTurn? ptc = null)
    {
        if (ptc is { Hybrid: false }) return ptc.Manifest;
        // 工具曝光预算：长会话不能把全部已发现工具 schema 当固定前缀每轮发送。
        // 预算只在 dispatch（turn）冻结边界生效；同一 dispatch 内仍保持 append-only 只增。
        var exposureOptions = services._runtimeExecutionConfig?.GetOptions().ToolExposure;
        var exposureBudget = ToolExposurePlanner.ResolveBudget(exposureOptions);
        var mainAgent = request.ExecutionIdentity?.Kind != RuntimeExecutionKind.SubAgent
            && !request.SessionId.Contains("-sub-", StringComparison.OrdinalIgnoreCase)
            && request.DelegationDepth is not > 0;
        var dynamicCommitted = loadedToolIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The contextual registry includes auto-mounted packages. Discovery remains available
        // through search_tools. Never promote the entire registry at every conversation boundary.
        if (!mainAgent && services._toolSchemaService is not null)
            dynamicCommitted.UnionWith(services._toolSchemaService.ContextualToolNames(ToolCatalogContext(request)));
        var runtime = BuildRuntimeToolDefinitions(capability, template, request);
        var manifest = BuildFrozenToolManifestCore(
            ptc?.WithProgram(runtime) ?? runtime,
            ptc is null ? request.ToolDefinitions : ptc.WithProgram(request.ToolDefinitions ?? []),
            dynamicCommitted,
            services._sessionManager.GetVisibleToolOrder(request.SessionId),
            exposureBudget,
            services._sessionManager.GetToolUsageRecency(request.SessionId), mainAgent);
        // This is the dispatch-local copy. An evicted id must be discoverable
        // again, even if the session remembers a search in an earlier turn.
        loadedToolIds.ExceptWith(manifest.ExposurePlan.EvictedToolIds ?? []);
        services._sessionManager.RememberVisibleToolOrder(request.SessionId, manifest.VisibleTools.Select(tool => tool.Name));
        foreach (var merged in manifest.RuntimeMergedToolNames)
            services._logger.LogDebug("[AgentExec] Merged runtime tool: {Tool}", merged);
        if (exposureBudget is { IsEffective: true })
        {
            // 2026-10-25：工具定义占 prompt 的 13.2%（3 天 1.23 亿 token），但之前只打总量，
            // 不知道是哪些工具在吃。补 top-8 逐工具字节数，才能定向瘦身而不是乱删。
            // 每轮多 27 次小对象序列化，可忽略。
            var topToolBytes = manifest.VisibleTools
                .Select(tool => new KeyValuePair<string, long>(tool.Name, LlmRequestTextBudget.MeasureTool(tool)))
                .OrderByDescending(pair => pair.Value)
                .Take(8)
                .Select(pair => $"{pair.Key}:{pair.Value}");
            services._logger.LogInformation(
                "[AgentExec:ToolExposure] Budgeted tool surface session={Session} available={Available} visible={Visible} evicted={Evicted} visibleSchemaBytes={VisibleBytes} maxVisibleTools={MaxTools} maxVisibleToolBytes={MaxBytes} budgetApplied={BudgetApplied} budgetDeferred={BudgetDeferred} evictedTools={EvictedTools} topTools={TopTools}",
                request.SessionId,
                manifest.ExposurePlan.AvailableToolCount,
                manifest.VisibleTools.Count,
                manifest.ExposurePlan.EvictedToolCount,
                manifest.ExposurePlan.VisibleToolBytes,
                exposureBudget.Value.MaxVisibleTools,
                exposureBudget.Value.MaxVisibleToolBytes,
                manifest.ExposurePlan.BudgetApplied,
                manifest.ExposurePlan.BudgetDeferred,
                SummarizeToolNames(manifest.ExposurePlan.EvictedToolIds ?? []),
                string.Join(",", topToolBytes));
        }

        return manifest;
    }

    internal static ToolExecutionContext ToolCatalogContext(RuntimeDispatchRequest request) => new()
    {
        WorkspaceId = request.WorkspaceId, SessionId = request.SessionId,
        AgentInstanceId = request.AgentInstanceId ?? string.Empty, WorkingDirectory = request.WorkingDirectory,
        CapabilityPolicy = request.CapabilityPolicy,
    };

    // Only catalog mutation revokes/rebuilds definitions inside a turn. Ordinary search promotion
    // remains append-only. The in-flight provider request is never mutated.
    internal bool RefreshDynamicToolCatalog(CapabilityPolicy? capability, AgentTemplateDefinition? template,
        RuntimeDispatchRequest request, HashSet<string> loaded, ref long revision,
        ref FrozenToolManifest manifest, List<LlmToolDefinition> visible, PtcTurn? ptc = null)
    {
        if (ptc is { Hybrid: false } or { ToolsClosed: true }) return false;
        if (services._toolSchemaService is null) return false;
        var nextRevision = services._toolSchemaService.CatalogRevision;
        if (revision == nextRevision) return false;
        var runtime = BuildRuntimeToolDefinitions(capability, template, request);
        var oldNames = visible.Select(t => t.Name).ToArray();
        manifest = RefreshToolManifestCore(manifest, ptc?.WithProgram(runtime) ?? runtime,
            ptc is null ? request.ToolDefinitions : ptc.WithProgram(request.ToolDefinitions ?? []),
            services._toolSchemaService.ContextualToolNames(ToolCatalogContext(request)), loaded, visible);
        revision = nextRevision;
        services._sessionManager.RememberVisibleToolOrder(request.SessionId, visible.Select(t => t.Name));
        return !oldNames.SequenceEqual(visible.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
    }

    // Both search and pre-dispatch recovery only promote definitions at the round boundary.
    // A fresh provider response must pass the ordinary permission checks before execution.
    internal ToolExposurePromotion CommitToolPromotion(string sessionId, FrozenToolManifest manifest,
        HashSet<string> loaded, List<LlmToolDefinition> visible, IReadOnlyList<string> requested)
    {
        loaded.UnionWith(requested);
        var promotion = PromoteLoadedToolsForNextRound(manifest, loaded, visible);
        services._sessionManager.RememberLoadedToolIds(sessionId, loaded);
        services._sessionManager.TouchToolUsage(sessionId, requested);
        services._sessionManager.RememberVisibleToolOrder(sessionId, visible.Select(t => t.Name));
        return promotion;
    }

    internal static FrozenToolManifest RefreshToolManifestCore(
        FrozenToolManifest previous, IReadOnlyList<LlmToolDefinition> runtime,
        IReadOnlyList<LlmToolDefinition>? requestTools, IReadOnlyList<string> contextualNames,
        HashSet<string> loaded, List<LlmToolDefinition> visible)
    {
        // First enumeration can auto-mount host packages and bump the revision.
        // Only genuinely new exports need promotion. Re-adding the entire
        // contextual catalog here would undo the dispatch budget before round 1.
        var available = runtime.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        loaded.IntersectWith(available);
        available.ExceptWith(previous.RuntimeTools.Select(t => t.Name));
        loaded.UnionWith(contextualNames.Where(available.Contains));
        var rebuilt = BuildFrozenToolManifestCore(runtime, requestTools, loaded, mainAgent: previous.MainAgent)
            with { ExposurePlan = previous.ExposurePlan };
        var promoted = PromoteLoadedToolsForNextRound(rebuilt, loaded, visible);
        return rebuilt with { ExposurePlan = promoted.Plan, VisibleTools = visible.ToList() };
    }

    /// <summary>
    /// 冻结清单纯函数核：合并 DB 下发与运行时工具定义并生成冻结暴露计划。internal 供单测直接
    /// 验证（沿用 InternalsVisibleTo 约定）。committedToolIds 在内部做快照复制——构建完成后对
    /// 传入集合的变化（如 turn 内 search_tools 追加）不影响已冻结的 VisibleTools；P0-4c 的
    /// BuildLlmTools 排序稳定性由 CreatePlan 内部继续保证，此处不二次排序。
    /// </summary>
    internal static FrozenToolManifest BuildFrozenToolManifestCore(
        IReadOnlyList<LlmToolDefinition> runtimeTools,
        IReadOnlyList<LlmToolDefinition>? requestToolDefinitions,
        IReadOnlySet<string>? committedToolIds,
        IReadOnlyList<string>? previousVisibleToolIds = null,
        ToolExposurePlanner.ToolExposureBudget? exposureBudget = null,
        IReadOnlyDictionary<string, long>? toolUsageRecency = null,
        bool mainAgent = false)
    {
        var availableToolNames = runtimeTools
            .Select(t => t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allLlmTools = requestToolDefinitions is { Count: > 0 }
            ? requestToolDefinitions
                .Where(t => availableToolNames.Contains(t.Name))
                .ToList()
            : runtimeTools.ToList();

        // 合并运行时中 DB 未覆盖的工具（如 spawn_sub_agent）
        var runtimeMergedToolNames = new List<string>();
        if (requestToolDefinitions is { Count: > 0 })
        {
            var dbToolNames = allLlmTools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var rt in runtimeTools)
            {
                if (!dbToolNames.Contains(rt.Name))
                {
                    allLlmTools.Add(rt);
                    runtimeMergedToolNames.Add(rt.Name);
                }
            }
        }

        var committed = committedToolIds?.ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A dispatch starts with a small working set. Search still appends tools until this
        // dispatch ends. Respect stricter explicit caps and the operator's append-only choice.
        if (mainAgent && exposureBudget is { } b && b.IsEffective)
        {
            // Keep a previously paid-for start/read/wait bundle across a warm boundary.
            // Never grow on cold start, override a configured cap or bypass the byte budget.
            var warmLimit = Math.Clamp(previousVisibleToolIds?.Count ?? 0, 16, 19);
            exposureBudget = b with { MaxVisibleTools = b.MaxVisibleTools > 0
                ? Math.Min(warmLimit, b.MaxVisibleTools) : warmLimit };
        }
        var exposurePlan = ToolExposurePlanner.CreatePlan(allLlmTools, committed, committed,
            previousVisibleToolIds: previousVisibleToolIds,
            budget: exposureBudget,
            toolUsageRecency: toolUsageRecency, mainAgent: mainAgent);
        // Later search promotions must not restore unrelated deferred schemas.
        committed.ExceptWith(exposurePlan.EvictedToolIds ?? []);
        return new FrozenToolManifest(
            runtimeTools,
            allLlmTools,
            exposurePlan.VisibleTools.ToList(),
            committed,
            runtimeMergedToolNames,
            exposurePlan) { MainAgent = mainAgent, DiscoverableToolIds = availableToolNames };
    }

    /// <summary>
    /// 将 search_tools 已提交的工具定义在**轮边界**一次性提升到下一次 LLM invoke。当前 round 使用的
    /// 列表只有在工具结果完成后才调用本方法，因此满足「当前 round 冻结、下一 round 生效」。
    /// C01-B（行为层）：采用**稳定追加序**——既有定义不重建、**相对顺序不变**、不收缩；
    /// 新增定义只追加到末尾（不再对全量集合重新字母排序）。返回值携带本次轮边界提交的曝光事实
    /// （ExposureRevision / ChangeReason / MissingToolIds / 排序策略 epoch），供调用方观测与回归断言。
    /// </summary>
    internal static ToolExposurePromotion PromoteLoadedToolsForNextRound(
        FrozenToolManifest manifest,
        IReadOnlySet<string> loadedToolIds,
        List<LlmToolDefinition> currentVisibleTools)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(loadedToolIds);
        ArgumentNullException.ThrowIfNull(currentVisibleTools);

        // 稳定追加序基线 = 当前 round 已冻结的可见顺序（已提交曝光顺序），
        // 曝光纪元基线 = dispatch 冻结计划携带的已提交曝光事实（R2：与权限纪元分离）。
        var previousVisibleToolIds = currentVisibleTools
            .Select(tool => tool.Name)
            .ToList();
        var epoch = new ToolExposureEpoch(
            manifest.ExposurePlan.ExposureRevision,
            manifest.ExposurePlan.OrderingStrategyDeclared);

        var nextPlan = ToolExposurePlanner.CreatePlan(
            manifest.AllLlmTools,
            loadedToolIds,
            manifest.CommittedToolIds,
            previousVisibleToolIds: previousVisibleToolIds,
            epoch: epoch, mainAgent: manifest.MainAgent);

        var previousCount = currentVisibleTools.Count;
        // 轮边界一次性提交：既有项相对顺序不变（稳定追加序），新增项追加在末尾。
        if (!previousVisibleToolIds.SequenceEqual(
                nextPlan.VisibleTools.Select(tool => tool.Name),
                StringComparer.OrdinalIgnoreCase))
        {
            currentVisibleTools.Clear();
            currentVisibleTools.AddRange(nextPlan.VisibleTools);
        }

        return new ToolExposurePromotion(
            Math.Max(0, currentVisibleTools.Count - previousCount),
            nextPlan);
    }

    internal static string BuildToolDiscoveryStalledMessage(int consecutiveCalls)
        => "tool_discovery_stalled: search_tools was called " +
           $"{Math.Max(1, consecutiveCalls)} consecutive times without executing a discovered task tool. " +
           "The runtime stopped this loop to protect the round, token, and time budgets. " +
           "Verify that loaded tool definitions are visible on the next LLM round before resuming.";

    /// <summary>
    /// 根据执行场景（心跳 / 子代理）过滤工具定义，减少发送给 LLM 的 tool schema token 占用。
    /// 默认 profile 包含所有工具，保持向后兼容。
    /// </summary>
    internal IReadOnlyList<LlmToolDefinition> ApplyToolProfile(
        IReadOnlyList<LlmToolDefinition> tools,
        RuntimeDispatchRequest request,
        CapabilityPolicy? capability,
        AgentTemplateDefinition? template)
    {
        var profileName = ToolProfileConfig.ResolveProfile(request, capability, template);
        if (profileName is null)
            return tools;

        // D1 修复（选型 A「只增不减」）：heartbeat profile 对「已暴露集」只增不减。
        // session 已有已暴露工具集（committed/loaded append-only 非空，基准非瞬时态/非逐轮重算）→
        // 心跳 turn 不裁剪，暴露集与普通 turn 全量集保持一致，消除 30↔24 tool_spec_changed 抖动（v12 事件根因）；
        // 全新 session 无已暴露集 → 回退白名单过滤，保留省 token 意图。
        if (profileName == ToolProfileConfig.HeartbeatProfileName)
        {
            var exposedToolIds = services._sessionManager.GetLoadedToolIds(request.SessionId);
            if (!ToolProfileConfig.ShouldApplyHeartbeatToolFilter(exposedToolIds))
            {
                services._logger.LogInformation(
                    "[AgentExec:ToolProfile] Heartbeat profile kept full tool set (append-only exposure) session={Session} exposedToolCount={ExposedToolCount} toolCount={ToolCount}",
                    request.SessionId,
                    exposedToolIds.Count,
                    tools.Count);
                return tools;
            }
        }

        var filtered = tools
            .Where(t => ToolProfileConfig.ShouldInclude(profileName, t.Name))
            .ToList();

        if (filtered.Count < tools.Count)
        {
            services._logger.LogInformation(
                "[AgentExec:ToolProfile] Applied profile={Profile} session={Session} before={Before} after={After} removed={Removed}",
                profileName,
                request.SessionId,
                tools.Count,
                filtered.Count,
                tools.Count - filtered.Count);
        }

        return filtered;
    }

    internal static string SummarizeToolDefinitions(IReadOnlyList<LlmToolDefinition>? tools)
        => tools is { Count: > 0 }
            ? string.Join(",", tools.Select(t => t.Name).OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            : "";

    internal static string SummarizeToolNames(IEnumerable<string> tools)
        => string.Join(",", tools.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));

    internal static bool ShouldExposeSubAgentTool(RuntimeDispatchRequest request)
    {
        if (request.ExecutionIdentity?.Kind != RuntimeExecutionKind.SubAgent)
            return true;

        if (request.AllowSubDelegation != true)
            return false;

        var depth = Math.Max(0, request.DelegationDepth ?? 0);
        var maxDepth = request.MaxDelegationDepth ?? 1;
        return depth < maxDepth;
    }
}

/// <summary>
/// P0-6：dispatch 生命周期内的「Turn 冻结工具清单」——临时对象，不落盘、不写回。
/// VisibleTools 在构建时物化，同一 dispatch 内所有 LLM invoke 复用同一集合。
/// </summary>
internal sealed record FrozenToolManifest(
    IReadOnlyList<LlmToolDefinition> RuntimeTools,
    IReadOnlyList<LlmToolDefinition> AllLlmTools,
    IReadOnlyList<LlmToolDefinition> VisibleTools,
    IReadOnlySet<string> CommittedToolIds,
    IReadOnlyList<string> RuntimeMergedToolNames,
    ToolExposurePlan ExposurePlan)
{
    internal bool MainAgent { get; init; }
    internal required IReadOnlySet<string> DiscoverableToolIds { get; init; }
}

/// <summary>
/// 轮边界工具曝光提升结果（C01-B AC6）：<see cref="PromotedToolCount"/> 为本次追加的定义数，
/// <see cref="Plan"/> 为已提交的下一次 LLM invoke 曝光计划（含 ExposureRevision / ChangeReason）。
/// </summary>
internal readonly record struct ToolExposurePromotion(int PromotedToolCount, ToolExposurePlan Plan)
{
    /// <summary>本次提交后的曝光 revision（只在曝光集合变化时推进）。</summary>
    internal long ExposureRevision => Plan.ExposureRevision;

    /// <summary>本次曝光变化原因（none / tool_exposure_changed / ordering_strategy_changed / tool_definition_missing）。</summary>
    internal string ChangeReason => Plan.ChangeReason;

    /// <summary>本次是否产生新的曝光纪元（集合变化或一次性排序策略 epoch）。</summary>
    internal bool IsExposureEpochChange => Plan.ExposureSetChanged || Plan.OrderingStrategyChanged;

    /// <summary>既有曝光是否可精确重建（false = 有已缺失的工具定义，不谎称精确恢复，但不阻塞执行）。</summary>
    internal bool ExactRestore => Plan.ExactRestore;

    /// <summary>已缺失的工具定义 ID。</summary>
    internal IReadOnlyList<string> MissingToolIds => Plan.MissingToolIds ?? Array.Empty<string>();
}
