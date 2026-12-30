using System.Text.Json;
using PuddingCode.Platform;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Provider-independent tool exposure planning. It only changes which standard top-level
/// function definitions are sent on a round; provider-specific message-level tool declarations
/// deliberately do not belong here.
///
/// C01-B（行为层纵切）：
/// - 曝光集合排序策略为 <see cref="OrderingStrategyStableAppend"/>（稳定追加序）：以「既有已提交顺序」为基，
///   新增工具只追加到末尾，**不再对全量集合重新字母排序**（legacy 行为）；
/// - <see cref="ToolExposurePlan.ExposureRevision"/> 只在**曝光集合**变化时推进，与权限纪元
///   （<c>PermissionEpoch</c>，见 <see cref="SessionCompositionRecord.PermissionEpoch"/>）互相独立：
///   工具按需发现不得被记为权限变化；
/// - 排序策略相对 legacy（全量字母序）真正产生偏差时，作为**一次性显式 epoch** 上报
///   <see cref="CompositionChangeReasons.OrderingStrategyChanged"/>，禁止静默改序（R4）；
/// - 既有曝光引用了当前 catalog 已不存在的工具定义时，不谎称精确恢复
///   （<see cref="CompositionChangeReasons.ToolDefinitionMissing"/> + <c>ExactRestore = false</c>），
///   但不阻塞执行（R7）。
/// </summary>
internal static class ToolExposurePlanner
{
    internal const string SearchToolId = "search_tools";
    internal const int MaxToolsPerSearch = 8;
    internal const int DeferredLoadingThreshold = 24;

    /// <summary>
    /// 单次请求可见工具预算（含核心工具）。0 = 该轴不限制。
    /// 核心工具永不淘汰；被淘汰的非核心工具仍留在 catalog，可被 <c>search_tools</c> 重新加载。
    /// </summary>
    internal readonly record struct ToolExposureBudget(
        int MaxVisibleTools = 0,
        long MaxVisibleToolBytes = 0,
        bool EvictOnlyAtSessionStart = false)
    {
        internal bool IsEffective => MaxVisibleTools > 0 || MaxVisibleToolBytes > 0;
    }

    /// <summary>
    /// 把运行时配置投影成曝光预算。关闭/两轴都为 0 时返回 null（保持既有全量行为）。
    /// </summary>
    internal static ToolExposureBudget? ResolveBudget(ToolExposureOptions? options)
    {
        if (options is not { Enabled: true })
            return null;

        var maxTools = Math.Max(0, options.MaxVisibleTools);
        var maxBytes = Math.Max(0, options.MaxVisibleToolBytes);
        return maxTools == 0 && maxBytes == 0
            ? null
            : new ToolExposureBudget(maxTools, maxBytes, options.EvictOnlyAtSessionStart);
    }

    /// <summary>曝光排序策略标识：稳定追加序（既有项相对顺序不变，新增项只追加到末尾）。</summary>
    internal const string OrderingStrategyStableAppend = "stable_append";

    /// <summary>核心工具集（永不从可见集收缩，L1 TOOLS 索引与 CreatePlan 共用）。</summary>
    internal static readonly HashSet<string> CoreToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        SearchToolId,
        "ask_user_question",
        "plugin_catalog",
        "plugin_search",
        "plugin_unload",
        "plugin_diagnostics",
        "goal_read",
        "goal_update",
        "send_message",
        "receive_messages",
        "agent_status",
        "agent_diagnostics",
        "spawn_sub_agent",
        "query_sub_agents",
        "list_llm_providers",
        "sleep",
    };

    // 主智能体冷启动保留工具检索和用户提问，其余工具按需加载。
    internal static readonly HashSet<string> MainToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        SearchToolId, "ask_user_question", "shell", "file_read", "file_write", "file_patch", "list_dir",
        "file_search", "search_grep", "agent_skill", "search_memory",
        "goal_read",
    };

    // 主智能体冷启动仅暴露名称的常用协作/任务工具（不带短描述，也不自动加载完整 Schema）。
    // 只有当前会话已授权目录里实际存在的工具才会被展示。
    internal static readonly HashSet<string> MainCommonToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // 多智能体协作与施工队
        "manage_agents", "spawn_sub_agent", "query_sub_agents", "list_agents",
        "send_message", "receive_messages", "agent_status", "sleep",
        // 任务看板（管理者与执行者）
        "manage_tasks", "task_list", "task_get", "task_comments", "task_claim", "task_update", "task_goal_start", "publish_artifact",
        // 工作流与事件订阅
        "manage_pipeline", "event_subscribe",
        // 目标生命周期与私有 goal.md 写入
        "goal_update", "goal_start", "goal_pause", "goal_resume", "goal_cancel",
        // 拆解 TODO
        "todo_read", "todo_write", "todo_check",
        // SmartWorkflow 角色化委托
        "smart_plan", "smart_explore", "smart_research", "smart_develop",
        "smart_review", "smart_test", "smart_deploy",
        // 辅助交接、自检与飞书寻址
        "context_handoff", "test_tool", "list_feishu_recipients",
    };

    /// <summary>
    /// 计算一次曝光计划。纯函数：不持有会话状态，曝光纪元由调用方以
    /// <paramref name="epoch"/>（已提交基线）传入并在轮边界提交。
    /// </summary>
    /// <param name="availableTools">dispatch 冻结的可用工具定义全量（catalog）。</param>
    /// <param name="loadedToolIds">进程内渐进发现的已加载工具集合。</param>
    /// <param name="committedToolIds">dispatch 开始时的已提交（append-only）工具集合快照。</param>
    /// <param name="activationThreshold">延迟加载激活阈值。</param>
    /// <param name="previousVisibleToolIds">
    /// 上一次已提交的可见工具顺序（稳定追加序的基线）。为空表示「本次为会话首个计划」，
    /// 按 canonical（字母序）确定顺序，且不构成任何顺序变更事件。
    /// </param>
    /// <param name="epoch">调用方持有的已提交曝光纪元基线。</param>
    /// <param name="budget">可见集预算（null/无效 = 不限制，保持既有只增行为）。</param>
    /// <param name="toolUsageRecency">
    /// 工具最近使用序号（越大越新）。预算淘汰时按「最近使用 → 上一轮可见顺序 → canonical」排序；
    /// null 表示没有使用信号（重启后首轮），此时按既有顺序保序。
    /// </param>
    internal static ToolExposurePlan CreatePlan(
        IReadOnlyList<LlmToolDefinition> availableTools,
        IReadOnlySet<string>? loadedToolIds = null,
        IReadOnlySet<string>? committedToolIds = null,
        int activationThreshold = DeferredLoadingThreshold,
        IReadOnlyList<string>? previousVisibleToolIds = null,
        ToolExposureEpoch epoch = default,
        ToolExposureBudget? budget = null,
        IReadOnlyDictionary<string, long>? toolUsageRecency = null,
        bool mainAgent = false)
    {
        ArgumentNullException.ThrowIfNull(availableTools);

        // canonical 顺序（legacy 全量字母序）：仅作为新会话的初始顺序与追加项的确定性次序，
        // 不再用于对既有集合重排（稳定追加序）。
        var canonicalTools = availableTools
            .OrderBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var availableIds = canonicalTools
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        IReadOnlySet<string> loaded = loadedToolIds
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlySet<string> committed = committedToolIds
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A discovered capability is exposed as one bounded bundle at the round boundary.
        // Only the already-authorized catalog may supply definitions. This does not grant
        // permission or execute a tool. In particular, read discovery never activates writes.
        var activated = new HashSet<string>(loaded, StringComparer.OrdinalIgnoreCase);
        activated.UnionWith(committed);
        if (previousVisibleToolIds is not null)
            activated.UnionWith(previousVisibleToolIds);
        activated.IntersectWith(availableIds);
        // 仅保留已按需加载的常用工具。目录列名本身绝不激活定义或关联工具。
        var coreIds = mainAgent
            ? MainToolIds.Where(id => id is SearchToolId or "ask_user_question" || activated.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : CoreToolIds;
        // This private definition exists only in an admitted hybrid turn. Names alone never activate it.
        if (mainAgent && canonicalTools.Any(PtcTurn.IsHybridDefinition)) coreIds.Add("run_code");
        if (mainAgent) activated.ExceptWith(coreIds);
        ExpandCapabilityBundles(activated, availableIds, mainAgent);

        List<LlmToolDefinition> visible;
        bool deferredLoadingEnabled;
        if ((!mainAgent && canonicalTools.Count <= Math.Max(1, activationThreshold))
            || canonicalTools.All(tool => !tool.Name.Equals(SearchToolId, StringComparison.OrdinalIgnoreCase)))
        {
            visible = canonicalTools;
            deferredLoadingEnabled = false;
        }
        else
        {
            // 不收缩：已授权集 = loaded ∪ committed（committedToolIds 是 session 已提交的不可变工具集合，
            // 跨会话清理/重启水合后保持），避免任一来源缩回时可见集收缩导致 provider prefix 漂移。
            var filtered = canonicalTools
                .Where(tool => coreIds.Contains(tool.Name)
                    || activated.Contains(tool.Name))
                .ToList();

            // search_tools is the recovery path. If it disappears because of a registration or
            // capability mismatch, fail open to the already-authorized full set instead of making
            // deferred tools permanently unreachable.
            if (filtered.All(tool => !tool.Name.Equals(SearchToolId, StringComparison.OrdinalIgnoreCase)))
            {
                visible = canonicalTools;
                deferredLoadingEnabled = false;
            }
            else
            {
                visible = filtered;
                deferredLoadingEnabled = true;
            }
        }

        IReadOnlyList<LlmToolDefinition> evictedTools = Array.Empty<LlmToolDefinition>();
        var budgetApplied = false;
        var budgetDeferred = false;
        // 预算是「投递面」上限而不是权限收缩：只在有 search_tools 恢复路径时启用淘汰，
        // 否则被淘汰的工具将永久不可达。
        if (deferredLoadingEnabled && budget is { IsEffective: true })
        {
            // Keep the paid-for prefix when the operator defers eviction. This does not give
            // a newly mounted catalog unlimited space. Explicit search promotions still append
            // at the next round boundary, without a second budget pass.
            budgetDeferred = budget.Value.EvictOnlyAtSessionStart
                && previousVisibleToolIds is { Count: > 0 };
            var protectedIds = coreIds;
            if (budgetDeferred)
            {
                protectedIds = new HashSet<string>(coreIds, StringComparer.OrdinalIgnoreCase);
                protectedIds.UnionWith(previousVisibleToolIds!);
            }
            visible = ApplyBudget(visible, previousVisibleToolIds, toolUsageRecency, budget.Value,
                protectedIds, out var evicted);
            evictedTools = evicted;
            budgetApplied = !budgetDeferred || evicted.Count > 0;
        }

        return BuildPlan(
            canonicalTools.Count,
            visible,
            deferredLoadingEnabled,
            previousVisibleToolIds,
            epoch,
            availableIds,
            evictedTools,
            budgetApplied,
            budgetDeferred);
    }

    /// <summary>
    /// 预算内选择：核心工具永不淘汰；非核心候选按「最近使用 → 上一轮可见顺序 → canonical」排序，
    /// 依次填入直到工具数或 schema 字节数触顶。返回保序后的可见列表，并输出被淘汰定义（canonical 顺序）。
    /// </summary>
    private static List<LlmToolDefinition> ApplyBudget(
        IReadOnlyList<LlmToolDefinition> canonicalVisible,
        IReadOnlyList<string>? previousVisibleToolIds,
        IReadOnlyDictionary<string, long>? toolUsageRecency,
        ToolExposureBudget budget,
        IReadOnlySet<string> coreIds,
        out IReadOnlyList<LlmToolDefinition> evicted)
    {
        var maxCount = budget.MaxVisibleTools > 0 ? budget.MaxVisibleTools : int.MaxValue;
        var maxBytes = budget.MaxVisibleToolBytes > 0 ? budget.MaxVisibleToolBytes : long.MaxValue;

        var previousIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (previousVisibleToolIds is not null)
        {
            for (var i = 0; i < previousVisibleToolIds.Count; i++)
            {
                var id = previousVisibleToolIds[i];
                if (!string.IsNullOrWhiteSpace(id))
                    previousIndex.TryAdd(id.Trim(), i);
            }
        }

        long RecencyOf(LlmToolDefinition tool) =>
            toolUsageRecency is not null && toolUsageRecency.TryGetValue(tool.Name, out var value)
                ? value
                : long.MinValue;

        int VisibleIndexOf(LlmToolDefinition tool) =>
            previousIndex.TryGetValue(tool.Name, out var index) ? index : int.MaxValue;

        var core = canonicalVisible.Where(tool => coreIds.Contains(tool.Name)).ToList();
        var ranked = canonicalVisible
            .Where(tool => !coreIds.Contains(tool.Name))
            .OrderByDescending(RecencyOf)
            .ThenBy(VisibleIndexOf)
            .ThenBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selected = new List<LlmToolDefinition>(Math.Min(canonicalVisible.Count, Math.Max(core.Count, 1)));
        var selectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long usedBytes = 0;
        foreach (var tool in core)
        {
            selected.Add(tool);
            selectedNames.Add(tool.Name);
            usedBytes += LlmRequestTextBudget.MeasureTool(tool);
        }

        // 核心工具自身超出预算时仍保留（search_tools/送信等不可移除），由调用方日志暴露超限。
        // 非核心按「能力包」整体取舍：禁止把 terminal_* / git_* / 读写族切成半包
        //（与 ExpandCapabilityBundles 的整包激活性一致，避免只暴露一半语义）。
        var groups = new List<List<LlmToolDefinition>>();
        var groupIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in ranked)
        {
            var key = BundleKeyOf(tool.Name);
            if (!groupIndex.TryGetValue(key, out var index))
            {
                index = groups.Count;
                groupIndex[key] = index;
                groups.Add([]);
            }

            groups[index].Add(tool);
        }

        foreach (var group in groups)
        {
            if (selected.Count + group.Count > maxCount)
                continue;

            long groupBytes = 0;
            foreach (var tool in group)
                groupBytes += LlmRequestTextBudget.MeasureTool(tool);
            if (usedBytes + groupBytes > maxBytes)
                continue;

            foreach (var tool in group)
            {
                selected.Add(tool);
                selectedNames.Add(tool.Name);
            }

            usedBytes += groupBytes;
        }

        evicted = canonicalVisible
            .Where(tool => !selectedNames.Contains(tool.Name))
            .ToList();
        return selected;
    }

    /// <summary>
    /// 能力包成员表：加载任一成员即整包激活（见 <see cref="ExpandCapabilityBundles"/>），
    /// 预算淘汰时也整包保留/整包淘汰。未列入表的工具各自成组（单例包）。
    /// </summary>
    private static readonly string[][] CapabilityBundleMembers =
    [
        ["file_read", "file_search", "search_grep"],
        ["file_write", "file_patch"],
        ["code_explore", "code_symbol_search"],
        ["shell", "terminal_start", "terminal_read", "terminal_wait", "terminal_input", "terminal_cancel"],
        ["git_status", "git_diff", "git_log"],
        ["task_list", "task_get", "task_comments", "task_claim", "task_update"],
        ["todo_read", "todo_write", "todo_check"],
        ["spawn_sub_agent", "query_sub_agents"],
        ["goal_read", "goal_update"],
        ["list_agents", "send_message", "receive_messages"],
    ];

    private static string BundleKeyOf(string toolName)
    {
        foreach (var members in CapabilityBundleMembers)
        {
            if (members.Contains(toolName, StringComparer.OrdinalIgnoreCase))
                return "bundle:" + members[0];
        }

        return "tool:" + toolName.ToLowerInvariant();
    }

    private static void ExpandCapabilityBundles(HashSet<string> activated, IReadOnlySet<string> available, bool mainAgent)
    {
        // Evaluate triggers before adding dependencies: adding read helpers must never
        // cascade into editing, code exploration, shell access, or Git mutations.
        var edit = activated.Overlaps(["file_write", "file_patch"]);
        var code = !mainAgent && activated.Overlaps(["code_explore", "code_symbol_search"]);
        var read = edit || code || activated.Overlaps(["file_read", "file_search", "search_grep"]);
        var terminal = activated.Overlaps([
            "shell", "terminal_start", "terminal_read", "terminal_wait", "terminal_input", "terminal_cancel"]);
        var gitRead = !mainAgent && activated.Overlaps(["git_status", "git_diff", "git_log"]);

        if (read)
            AddAvailable("file_read", "file_search", "search_grep");
        if (edit)
            AddAvailable("file_write", "file_patch");
        if (code)
            AddAvailable("code_explore", "code_symbol_search");
        // A main-agent start needs observation, not input/cancel. Explicitly discovered
        // controls stay in activated. A read of an existing job never implies a new start.
        if (mainAgent && activated.Contains("terminal_start"))
            AddAvailable("terminal_read", "terminal_wait");
        else if (!mainAgent && terminal)
            AddAvailable("shell", "terminal_start", "terminal_read", "terminal_wait", "terminal_input", "terminal_cancel");
        if (gitRead)
            AddAvailable("git_status", "git_diff", "git_log");

        // Collaboration & task bundles: keep strict read-never-activates-write and never mix
        // worker tools with manager tools (manage_tasks / manage_agents).
        var taskWrite = activated.Overlaps(["task_claim", "task_update"]);
        var taskRead = taskWrite || activated.Overlaps(["task_list", "task_get", "task_comments"]);
        if (taskRead)
            AddAvailable("task_list", "task_get", "task_comments");
        if (taskWrite)
            AddAvailable("task_claim", "task_update");

        if (activated.Overlaps(["todo_write", "todo_check"]))
            AddAvailable("todo_read", "todo_write", "todo_check");
        if (activated.Contains("spawn_sub_agent"))
            AddAvailable("query_sub_agents");
        if (activated.Contains("goal_update"))
            AddAvailable("goal_read");
        if (activated.Contains("send_message"))
            AddAvailable("list_agents", "receive_messages");

        void AddAvailable(params string[] ids)
        {
            foreach (var id in ids)
                if (available.Contains(id))
                    activated.Add(id);
        }
    }

    /// <summary>
    /// 生成计划：稳定追加序 + 曝光纪元 / 原因计算（单一实现，避免多路径漂移）。
    /// </summary>
    private static ToolExposurePlan BuildPlan(
        int availableToolCount,
        IReadOnlyList<LlmToolDefinition> canonicalVisible,
        bool deferredLoadingEnabled,
        IReadOnlyList<string>? previousVisibleToolIds,
        ToolExposureEpoch epoch,
        IReadOnlySet<string> availableIds,
        IReadOnlyList<LlmToolDefinition>? evictedTools = null,
        bool budgetApplied = false,
        bool budgetDeferred = false)
    {
        var ordered = OrderStableAppend(canonicalVisible, previousVisibleToolIds);
        var orderedNames = ordered.Select(tool => tool.Name).ToArray();
        var canonicalNames = canonicalVisible.Select(tool => tool.Name).ToArray();

        var hasPrevious = previousVisibleToolIds is { Count: > 0 };

        // 曝光集合是否变化（按名字集合比较，与顺序无关）。
        var setChanged = hasPrevious && !SetEqualsIgnoringCase(previousVisibleToolIds!, orderedNames);

        // 排序相对 legacy（全量字母序）是否已产生偏差：这是「排序策略切换」的可观测判据。
        var orderDeviatesFromLegacy = !orderedNames
            .SequenceEqual(canonicalNames, StringComparer.OrdinalIgnoreCase);

        // R4：策略切换只允许作为一次显式 epoch 上报（已声明过则不再重复上报）。
        var orderingEpoch = hasPrevious && orderDeviatesFromLegacy && !epoch.OrderingStrategyDeclared;

        // 既有曝光引用了当前 catalog 已不存在的定义：不谎称精确恢复，但不阻塞执行（R7）。
        var missingToolIds = hasPrevious
            ? previousVisibleToolIds!
                .Where(id => !string.IsNullOrWhiteSpace(id) && !availableIds.Contains(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();

        var changeReason = BuildChangeReason(orderingEpoch, setChanged, missingToolIds.Length > 0);

        // 与出站请求同一口径（LlmRequestTextBudget.MeasureTools）的可见 schema 字节数；
        // 预算淘汰后它应显著低于淘汰前，供 dispatch 日志与回归断言使用。
        var visibleToolBytes = canonicalVisible.Sum(LlmRequestTextBudget.MeasureTool);
        var evictedNames = evictedTools?.Select(tool => tool.Name).ToArray() ?? Array.Empty<string>();

        return new ToolExposurePlan(
            ordered,
            availableToolCount,
            deferredLoadingEnabled,
            ExposureRevision: epoch.ExposureRevision + (setChanged ? 1L : 0L),
            OrderingStrategy: OrderingStrategyStableAppend,
            OrderingStrategyDeclared: epoch.OrderingStrategyDeclared || orderingEpoch,
            OrderingStrategyChanged: orderingEpoch,
            ExposureSetChanged: setChanged,
            ChangeReason: changeReason,
            ExactRestore: missingToolIds.Length == 0,
            MissingToolIds: missingToolIds,
            VisibleToolBytes: visibleToolBytes,
            BudgetApplied: budgetApplied,
            EvictedToolIds: evictedNames,
            BudgetDeferred: budgetDeferred);
    }

    /// <summary>
    /// 稳定追加序：以 <paramref name="previousVisibleToolIds"/> 的相对顺序为基（仍存在的项保持原相对顺序），
    /// 其余（新增项 / 首次出现的项）按 canonical 字母序追加到末尾。绝不重排既有项。
    /// </summary>
    private static List<LlmToolDefinition> OrderStableAppend(
        IReadOnlyList<LlmToolDefinition> canonicalVisible,
        IReadOnlyList<string>? previousVisibleToolIds)
    {
        if (previousVisibleToolIds is not { Count: > 0 })
            return canonicalVisible.ToList();

        var byName = new Dictionary<string, LlmToolDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in canonicalVisible)
            byName[tool.Name] = tool;

        var ordered = new List<LlmToolDefinition>(canonicalVisible.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in previousVisibleToolIds)
        {
            if (!string.IsNullOrWhiteSpace(id)
                && byName.TryGetValue(id, out var tool)
                && seen.Add(tool.Name))
            {
                ordered.Add(tool);
            }
        }

        // 追加项保持 canonical 次序（确定性）。
        foreach (var tool in canonicalVisible)
        {
            if (seen.Add(tool.Name))
                ordered.Add(tool);
        }

        return ordered;
    }

    private static bool SetEqualsIgnoringCase(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var leftSet = left
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rightSet = right
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return leftSet.SetEquals(rightSet);
    }

    private static string BuildChangeReason(bool orderingEpoch, bool setChanged, bool definitionMissing)
    {
        var reasons = new List<string>(3);
        if (orderingEpoch)
            reasons.Add(CompositionChangeReasons.OrderingStrategyChanged);
        if (setChanged)
            reasons.Add(CompositionChangeReasons.ExposureChanged);
        if (definitionMissing)
            reasons.Add(CompositionChangeReasons.ToolDefinitionMissing);
        return reasons.Count == 0 ? CompositionChangeReasons.None : string.Join(',', reasons);
    }

    /// <summary>
    /// 解析 search_tools 输出并登记新加载工具。
    /// <paramref name="addedToolIds"/> 返回本次**新**加载的 ID，供调用方推进最近使用序
    /// （预算淘汰时新加载工具必须优先保留）；
    /// <paramref name="unavailableToolIds"/> 返回「search_tools 列出了、但不在本次可曝光定义集中」的 ID。
    ///
    /// 后者的存在理由：这类 ID 过去被**静默丢弃**——search_tools 回执承诺「下一轮可见」，
    /// 而提升被整段跳过，模型于是反复调用同一搜索直到 tool_discovery_stalled 熔断。
    /// 调用方必须把它记进日志，否则「加载了却看不见」这条故障链无从诊断。
    /// </summary>
    internal static int RegisterSearchResult(
        string toolName,
        bool success,
        string? output,
        ISet<string> loadedToolIds,
        IReadOnlyList<LlmToolDefinition> availableTools,
        out IReadOnlyList<string> addedToolIds,
        out IReadOnlyList<string> unavailableToolIds)
    {
        ArgumentNullException.ThrowIfNull(loadedToolIds);
        ArgumentNullException.ThrowIfNull(availableTools);
        addedToolIds = Array.Empty<string>();
        unavailableToolIds = Array.Empty<string>();

        if (!success
            || !toolName.Equals(SearchToolId, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(output))
        {
            return 0;
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            if (!document.RootElement.TryGetProperty("loaded_tool_ids", out var ids)
                || ids.ValueKind != JsonValueKind.Array)
            {
                return 0;
            }

            var availableIds = availableTools
                .Select(tool => tool.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<string>();
            var unavailable = new List<string>();
            foreach (var item in ids.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;

                var toolId = item.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(toolId)
                    || toolId.Equals(SearchToolId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!availableIds.Contains(toolId))
                {
                    // 目录里有、可曝光集里没有：不得静默丢弃，否则上层无法解释「为什么加载没生效」。
                    unavailable.Add(toolId);
                    continue;
                }

                if (loadedToolIds.Add(toolId))
                    added.Add(toolId);
            }

            addedToolIds = added;
            unavailableToolIds = unavailable;
            return added.Count;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}

/// <summary>
/// 调用方持有的已提交曝光纪元基线（C01-B AC4/AC6）：
/// <see cref="ExposureRevision"/> 为已提交的曝光 revision（只在曝光集合变化时 +1），
/// <see cref="OrderingStrategyDeclared"/> 表示稳定追加序 epoch 是否已显式声明过
/// （只允许声明一次，避免每轮重复上报 <see cref="CompositionChangeReasons.OrderingStrategyChanged"/>）。
/// </summary>
internal readonly record struct ToolExposureEpoch(
    long ExposureRevision = 0,
    bool OrderingStrategyDeclared = false);

/// <summary>
/// 一次曝光计划及其已提交事实（C01-B AC4/AC6）。
/// </summary>
/// <param name="VisibleTools">已提交的下一次 LLM invoke 可见定义（稳定追加序）。</param>
/// <param name="AvailableToolCount">dispatch 冻结的可用定义总数。</param>
/// <param name="DeferredLoadingEnabled">是否启用延迟加载（search_tools 恢复路径）。</param>
/// <param name="ExposureRevision">本次计划生效的曝光 revision（集合变化才推进）。</param>
/// <param name="OrderingStrategy">排序策略标识（当前恒为 <see cref="ToolExposurePlanner.OrderingStrategyStableAppend"/>）。</param>
/// <param name="OrderingStrategyDeclared">稳定追加序 epoch 是否已声明。</param>
/// <param name="OrderingStrategyChanged">本次是否为**一次性**排序策略切换 epoch。</param>
/// <param name="ExposureSetChanged">曝光集合是否变化。</param>
/// <param name="ChangeReason">本次曝光变化原因（none / tool_exposure_changed / ordering_strategy_changed / tool_definition_missing 的组合）。</param>
/// <param name="ExactRestore">既有曝光是否可被精确重建（false = 存在已缺失的工具定义）。</param>
/// <param name="MissingToolIds">已缺失的工具定义 ID（不谎称精确恢复，但不阻塞执行）。</param>
/// <param name="VisibleToolBytes">可见工具 schema 的序列化字节数（与 <c>LlmRequestTextBudget.MeasureTools</c> 同口径）。</param>
/// <param name="BudgetApplied">本次是否应用了可见集预算（预算内淘汰）。</param>
/// <param name="EvictedToolIds">因预算未进入本轮可见集的非核心工具 ID（仍可被 search_tools 重新加载）。</param>
internal sealed record ToolExposurePlan(
    IReadOnlyList<LlmToolDefinition> VisibleTools,
    int AvailableToolCount,
    bool DeferredLoadingEnabled,
    long ExposureRevision = 0,
    string OrderingStrategy = ToolExposurePlanner.OrderingStrategyStableAppend,
    bool OrderingStrategyDeclared = false,
    bool OrderingStrategyChanged = false,
    bool ExposureSetChanged = false,
    string ChangeReason = CompositionChangeReasons.None,
    bool ExactRestore = true,
    IReadOnlyList<string>? MissingToolIds = null,
    long VisibleToolBytes = 0,
    bool BudgetApplied = false,
    IReadOnlyList<string>? EvictedToolIds = null,
    bool BudgetDeferred = false)
{
    internal int DeferredToolCount => Math.Max(0, AvailableToolCount - VisibleTools.Count);

    /// <summary>因预算被淘汰的非核心工具数量（仍可由 search_tools 重新加载）。</summary>
    internal int EvictedToolCount => EvictedToolIds?.Count ?? 0;
}
