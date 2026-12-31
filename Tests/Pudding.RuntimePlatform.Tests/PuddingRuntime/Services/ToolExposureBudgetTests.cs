using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Services;

/// <summary>
/// 工具曝光预算（有界可见集）回归：
/// 长会话不能把全部已发现工具 schema 当固定前缀每轮发送；预算内按「最近使用 → 上一轮可见顺序」
/// 保留非核心工具，核心工具永不淘汰，无 search_tools 恢复路径时不启用淘汰。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ToolExposureBudgetTests
{
    private static readonly HashSet<string> Core = new(StringComparer.OrdinalIgnoreCase)
    {
        ToolExposurePlanner.SearchToolId,
        "goal_read",
    };

    [TestMethod]
    public void LongHistoryEntropy_MatchesOriginalLineEncodingAcrossBufferBoundaries()
    {
        var prompt = new string('a', 16382) + "🙂";
        var lines = new[] { new string('x', 16383) + "😺", string.Concat(Enumerable.Repeat("工具结果😀", 9000)), "last" };
        var history = new List<ChatMessage> { new(ChatRole.System, prompt), new(ChatRole.User, "") };
        history.AddRange(lines.Select(line => new ChatMessage(ChatRole.User, line)));
        var snapshot = new ContextUsageSnapshotStore().MeasureLlmRequest("s", history, null);
        Assert.AreEqual(EntropyProbe.ComputeGzipRatio(prompt + Environment.NewLine), snapshot.SystemMessageEntropy);
        Assert.AreEqual(EntropyProbe.ComputeGzipRatio(string.Concat(lines.Select(line => line + Environment.NewLine))),
            snapshot.HistoryMessageEntropy);
    }

    [TestMethod]
    public void WarmBudget_ProtectsVisiblePrefixWithoutAdmittingWholeCatalog()
    {
        var catalog = Catalog(extraDeferred: 102, descriptionLength: 1500);
        var previous = new[] { "search_tools", "goal_read", "deferred_03" };
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null,
            catalog.Select(t => t.Name).ToHashSet(), previous, new(48, 65536, true));
        var visible = manifest.VisibleTools.ToList();
        CollectionAssert.AreEqual(previous, visible.Take(previous.Length).Select(t => t.Name).ToArray());
        Assert.IsTrue(visible.Count <= 48 && manifest.ExposurePlan.VisibleToolBytes <= 65536);
        Assert.IsTrue(manifest.ExposurePlan.EvictedToolIds!.Contains("deferred_99"));
        AgentExecutionService.PromoteLoadedToolsForNextRound(manifest,
            new HashSet<string> { "deferred_99" }, visible);
        Assert.AreEqual("deferred_99", visible[^1].Name);
    }

    [TestMethod]
    public void TurnMeasurements_MatchUncachedAcrossPromotionsProtocolAndSchemaChanges()
    {
        var store = new ContextUsageSnapshotStore();
        var properties = new List<ToolParameter> { new("a", "string", "old") };
        var tools = ContextUsageSnapshotStore.CreateTurnToolList(Catalog());
        tools[0] = tools[0] with { Parameters = new ToolParameterSchema(properties, []) };
        void Compare(string protocol)
        {
            var cached = store.MeasureLlmRequest("s", [], tools, "model", protocol);
            var expected = store.MeasureLlmRequest("s", [], tools.ToArray(), "model", protocol);
            Assert.AreEqual(expected.ToolDefinitionHash, cached.ToolDefinitionHash);
            Assert.AreEqual(expected.ToolDefinitionTokens, cached.ToolDefinitionTokens);
            Assert.AreEqual(expected.ToolDefinitionUtf8Bytes, cached.ToolDefinitionUtf8Bytes);
            Assert.AreEqual(expected.ToolDefinitionGzipBytes, cached.ToolDefinitionGzipBytes);
            Assert.AreEqual(expected.ToolDefinitionEntropy, cached.ToolDefinitionEntropy);
        }
        Compare("openai");
        Compare("openai");
        properties.Add(new("b", "number", "added"));
        Compare("openai");
        Compare("responses");
        tools.Add(Definition("new_export", 40));
        Compare("responses");
        tools.Reverse();
        Compare("responses");
        tools[0] = tools[0] with { Description = "updated" };
        Compare("responses");
    }

    [TestMethod]
    public void MainAgent_DeveloperCoreIsAuthorizedBoundedAndDiscoverable()
    {
        var catalog = Catalog().Concat(new[] { "file_read", "file_write", "file_patch", "shell", "agent_skill", "plugin_unload", "terminal_read", "spawn_sub_agent" }
            .Select(id => Definition(id, 40))).ToList();
        var first = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, mainAgent: true);
        var visible = first.VisibleTools.ToList();
        CollectionAssert.AreEquivalent(new[] { "search_tools" },
            visible.Select(d => d.Name).ToArray());
        AgentExecutionService.PromoteLoadedToolsForNextRound(first,
            new HashSet<string> { "deferred_01", "unavailable_tool" }, visible);
        Assert.IsTrue(visible.Any(d => d.Name == "deferred_01"));
        Assert.IsFalse(visible.Any(d => d.Name is "unavailable_tool" or "plugin_unload" or "terminal_read" or "spawn_sub_agent"));
        var resumed = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null,
            catalog.Select(t => t.Name).ToHashSet(), exposureBudget: new(48), mainAgent: true);
        Assert.IsTrue(resumed.VisibleTools.Count <= 16);
        Assert.IsTrue(resumed.VisibleTools.Any(d => d.Name == "shell"));
        var noSearch = catalog.Where(t => t.Name != "search_tools").ToArray();
        Assert.AreEqual(noSearch.Length, AgentExecutionService.BuildFrozenToolManifestCore(noSearch, null, null, mainAgent: true).VisibleTools.Count);
    }

    [TestMethod]
    public void MainAgent_TerminalPromotionSurvivesWarmBoundaryWithinBothBudgets()
    {
        var catalog = Catalog(extraDeferred: 25, includeTerminalFamily: true);
        var previous = new[] { "search_tools", "goal_read", "shell" }
            .Concat(Enumerable.Range(0, 13).Select(i => $"deferred_{i:00}")).ToArray();
        var first = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, previous,
            exposureBudget: new(48), mainAgent: true);
        var visible = first.VisibleTools.ToList();
        AgentExecutionService.PromoteLoadedToolsForNextRound(first, new HashSet<string> { "terminal_start" }, visible);
        var paid = visible.Select(t => t.Name).ToArray();
        Assert.HasCount(19, paid);
        CollectionAssert.AreEqual(previous, paid[..16]);
        CollectionAssert.AreEquivalent(new[] { "terminal_start", "terminal_read", "terminal_wait" }, paid[16..]);
        var warm = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, paid,
            exposureBudget: new(48), mainAgent: true);
        CollectionAssert.AreEqual(paid, warm.VisibleTools.Select(t => t.Name).ToArray());

        var strict = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, paid,
            exposureBudget: new(16), mainAgent: true);
        Assert.IsTrue(strict.VisibleTools.Count <= 16);
        var bytes = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, paid,
            exposureBudget: new(48, 1), mainAgent: true);
        Assert.HasCount(3, bytes.VisibleTools);
        var read = ToolExposurePlanner.CreatePlan(catalog, new HashSet<string> { "terminal_read" }, mainAgent: true);
        Assert.IsFalse(read.VisibleTools.Any(t => t.Name == "terminal_start"));
        var controls = ToolExposurePlanner.CreatePlan(catalog, new HashSet<string> { "terminal_cancel" }, mainAgent: true);
        Assert.IsTrue(controls.VisibleTools.Any(t => t.Name == "terminal_cancel"));
        Assert.IsFalse(controls.VisibleTools.Any(t => t.Name == "terminal_input"));
        var revoked = AgentExecutionService.BuildFrozenToolManifestCore(
            catalog.Where(t => t.Name != "terminal_start").ToList(), null, null, paid,
            exposureBudget: new(48), mainAgent: true);
        Assert.IsFalse(revoked.VisibleTools.Any(t => t.Name == "terminal_start"));
    }

    [TestMethod]
    public void Budget_EvictsLeastRecentlyUsedNonCoreTools_AndKeepsCore()
    {
        var catalog = Catalog();
        // 上一轮可见 12 个：core + deferred_00..09；deferred_20..22 最近刚用过。
        var previous = new List<string> { "search_tools", "goal_read" };
        previous.AddRange(Enumerable.Range(0, 10).Select(i => $"deferred_{i:00}"));
        var recency = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["deferred_20"] = 100,
            ["deferred_21"] = 101,
            ["deferred_22"] = 102,
        };

        var plan = ToolExposurePlanner.CreatePlan(
            catalog,
            loadedToolIds: catalog.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
            previousVisibleToolIds: previous,
            budget: new ToolExposurePlanner.ToolExposureBudget(MaxVisibleTools: 6),
            toolUsageRecency: recency);

        Assert.IsTrue(plan.BudgetApplied);
        Assert.AreEqual(6, plan.VisibleTools.Count, "预算上限必须扣住 total visible 数量");
        var visible = plan.VisibleTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CollectionAssert.IsSubsetOf(Core.ToArray(), visible.ToArray(), "核心工具永不淘汰");
        Assert.IsTrue(visible.Contains("deferred_22") && visible.Contains("deferred_21") && visible.Contains("deferred_20"),
            "最近使用的工具必须优先保留");
        Assert.IsFalse(visible.Contains("deferred_05"), "最久未使用的旧可见工具应被淘汰");
        Assert.AreEqual(catalog.Count - 6, plan.EvictedToolCount);
        CollectionAssert.DoesNotContain(plan.EvictedToolIds!.ToArray(), "search_tools");
        Assert.IsTrue(plan.VisibleToolBytes > 0);
        Assert.IsTrue(plan.ExposureSetChanged, "有界淘汰构成一次可归因的曝光集合变化");
    }

    [TestMethod]
    public void Budget_ByteAxis_TruncatesLargeSchemas()
    {
        var catalog = Catalog(descriptionLength: 400);
        var loaded = catalog.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var budget = new ToolExposurePlanner.ToolExposureBudget(MaxVisibleToolBytes: 1_500);
        var plan = ToolExposurePlanner.CreatePlan(catalog, loaded, budget: budget);

        Assert.IsTrue(plan.BudgetApplied);
        Assert.IsTrue(plan.EvictedToolCount > 0, "字节预算必须截断部分 schema");
        Assert.IsTrue(plan.VisibleToolBytes < 1_500 + 2 * 600,
            $"可见集不应明显越过字节预算（actual={plan.VisibleToolBytes}）");
        var visible = plan.VisibleTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CollectionAssert.IsSubsetOf(Core.ToArray(), visible.ToArray());
        Assert.IsTrue(plan.VisibleTools.Count < catalog.Count);
    }

    [TestMethod]
    public void Budget_NotApplied_WhenNoSearchToolsRecoveryPath()
    {
        var catalog = Catalog(extraDeferred: 30).Where(tool => tool.Name != ToolExposurePlanner.SearchToolId).ToList();
        var plan = ToolExposurePlanner.CreatePlan(
            catalog,
            budget: new ToolExposurePlanner.ToolExposureBudget(MaxVisibleTools: 5));

        Assert.IsFalse(plan.BudgetApplied, "无 search_tools 时淘汰会让工具永久不可达");
        Assert.AreEqual(catalog.Count, plan.VisibleTools.Count);
        Assert.AreEqual(0, plan.EvictedToolCount);
    }

    [TestMethod]
    public void Budget_CapabilityBundle_IsAllOrNothing()
    {
        var catalog = Catalog(extraDeferred: 22, includeTerminalFamily: true);
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "terminal_start" };
        var recency = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["terminal_start"] = 1_000,
        };
        var terminalFamily = new[]
        {
            "shell", "terminal_start", "terminal_read", "terminal_wait", "terminal_input", "terminal_cancel",
        };

        // core(2) + 6 个 terminal 工具 > 5 → 整包跳过，不得只放半个 terminal 族。
        var tooSmall = ToolExposurePlanner.CreatePlan(
            catalog,
            loadedToolIds: loaded,
            budget: new ToolExposurePlanner.ToolExposureBudget(MaxVisibleTools: 5),
            toolUsageRecency: recency);
        var tooSmallVisible = tooSmall.VisibleTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.IsFalse(tooSmallVisible.Overlaps(terminalFamily), "能力包不得被切半");

        // core(2) + 6 = 8 → 整包放行。
        var fits = ToolExposurePlanner.CreatePlan(
            catalog,
            loadedToolIds: loaded,
            budget: new ToolExposurePlanner.ToolExposureBudget(MaxVisibleTools: 8),
            toolUsageRecency: recency);
        var fitsVisible = fits.VisibleTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CollectionAssert.IsSubsetOf(terminalFamily, fitsVisible.ToArray(), "预算足够时必须整包保留");
    }

    [TestMethod]
    public void DispatchManifest_AppliesBudget_AndReportsVisibleBytes()
    {
        var catalog = Catalog(extraDeferred: 40);
        var loaded = catalog.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = ToolExposurePlanner.CreatePlan(catalog, loaded, budget: new ToolExposurePlanner.ToolExposureBudget(MaxVisibleTools: 12));
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(
            catalog,
            null,
            loaded,
            toolUsageRecency: new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
            exposureBudget: new ToolExposurePlanner.ToolExposureBudget(MaxVisibleTools: 12));

        Assert.IsTrue(manifest.ExposurePlan.BudgetApplied);
        Assert.AreEqual(plan.VisibleTools.Count, manifest.VisibleTools.Count);
        Assert.IsTrue(manifest.VisibleTools.Count <= 12);
        Assert.IsTrue(manifest.ExposurePlan.EvictedToolCount > 0);
    }

    [TestMethod]
    public void AutoMountRevision_KeepsBudget_SearchPromotesOnlyTheRequestedTool()
    {
        var catalog = Catalog(extraDeferred: 145);
        var contextual = catalog.Select(t => t.Name).ToArray();
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null,
            contextual.ToHashSet(), exposureBudget: new(MaxVisibleTools: 44));
        var visible = manifest.VisibleTools.ToList();
        var initial = visible.Select(t => t.Name).ToArray();
        Assert.AreEqual(44, initial.Length);
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refreshed = AgentExecutionService.RefreshToolManifestCore(
            manifest, catalog, null, contextual, loaded, visible);
        CollectionAssert.AreEqual(initial, visible.Select(t => t.Name).ToArray());
        Assert.AreEqual(147, refreshed.AllLlmTools.Count);

        Assert.AreEqual(1, ToolExposurePlanner.RegisterSearchResult("search_tools", true,
            """{"loaded_tool_ids":["deferred_99"]}""", loaded, catalog, out _, out _));
        foreach (var frozen in new[] { manifest, refreshed })
        {
            var next = frozen.VisibleTools.ToList();
            AgentExecutionService.PromoteLoadedToolsForNextRound(frozen, loaded, next);
            CollectionAssert.AreEqual(initial.Append("deferred_99").ToArray(), next.Select(t => t.Name).ToArray());
        }
    }

    [TestMethod]
    public void CatalogChange_AddsNewExportAndDropsRevokedToolWithoutRestoringEvictions()
    {
        var catalog = Catalog(extraDeferred: 40);
        var first = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null,
            catalog.Select(t => t.Name).ToHashSet(), exposureBudget: new(MaxVisibleTools: 8));
        var visible = first.VisibleTools.ToList();
        var loaded = new HashSet<string> { "deferred_00" };
        var changed = catalog.Where(t => t.Name != "deferred_00").Append(Definition("new_export", 10)).ToList();
        AgentExecutionService.RefreshToolManifestCore(first, changed, null,
            changed.Select(t => t.Name).ToArray(), loaded, visible);
        CollectionAssert.AreEqual(first.VisibleTools.Select(t => t.Name).Where(n => n != "deferred_00")
            .Append("new_export").ToArray(), visible.Select(t => t.Name).ToArray());
        Assert.IsFalse(loaded.Contains("deferred_00"));
    }

    private static List<LlmToolDefinition> Catalog(
        int extraDeferred = 24,
        int descriptionLength = 40,
        bool includeTerminalFamily = false)
    {
        var tools = new List<LlmToolDefinition>
        {
            Definition("search_tools", descriptionLength),
            Definition("goal_read", descriptionLength),
        };

        if (includeTerminalFamily)
        {
            foreach (var name in new[]
                     {
                         "shell", "terminal_start", "terminal_read", "terminal_wait", "terminal_input", "terminal_cancel",
                     })
                tools.Add(Definition(name, descriptionLength));
        }

        for (var i = 0; i < extraDeferred; i++)
            tools.Add(Definition($"deferred_{i:00}", descriptionLength));

        return tools;
    }

    private static LlmToolDefinition Definition(string name, int descriptionLength) => new()
    {
        Name = name,
        Description = new string('d', descriptionLength),
        Parameters = new ToolParameterSchema([], []),
    };
}
