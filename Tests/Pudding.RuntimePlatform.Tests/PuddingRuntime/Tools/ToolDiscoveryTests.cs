using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Pudding.TestCommon;
using Pudding.ToolPlugins.Runtime;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Dtos;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Plugins;
using PuddingRuntime.Services.Tools;
using PuddingRuntime.Tools.Security.Crypto;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ToolDiscoveryTests
{
    [TestMethod]
    public void SearchTools_ListNeedsNoQuery()
    {
        var descriptor = ToolDescriptorFactory.Create(typeof(SearchToolsTool), typeof(SearchToolsArgs));

        Assert.IsEmpty(descriptor.Parameters.Required);
        CollectionAssert.IsSubsetOf(new[] { "action", "path", "offset", "query" },
            descriptor.Parameters.Properties.Select(p => p.Name).ToArray());
    }

    private sealed class CatalogTool(string id, string path, string label, string status = "Available") : IPuddingTool
    {
        public ToolDescriptor Descriptor { get; } = new()
        {
            ToolId = id, Name = id, CatalogPath = path, ShortDescription = label,
            Description = "仅执行时需要的详细说明，另见 git_status", RuntimeStatus = status,
            PermissionLevel = ToolPermissionLevel.Low,
        };
        public Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct = default)
            => throw new AssertFailedException("浏览目录不能执行工具");
    }

    private static ServiceProvider SearchProvider(params IPuddingTool[] tools) => new ServiceCollection()
        .AddSingleton<SearchToolsTool>()
        .AddSingleton<IPuddingToolRegistry>(sp => new PuddingToolRegistry([sp.GetRequiredService<SearchToolsTool>(), .. tools]))
        .BuildServiceProvider();

    private static ServiceProvider SearchProviderWithSessions(AgentSessionManager sessions, params IPuddingTool[] tools) => new ServiceCollection()
        .AddSingleton(sessions)
        .AddSingleton<SearchToolsTool>()
        .AddSingleton<IPuddingToolRegistry>(sp => new PuddingToolRegistry([sp.GetRequiredService<SearchToolsTool>(), .. tools]))
        .BuildServiceProvider();

    private static async Task<JsonElement> DiscoverAsync(IServiceProvider provider, object arguments,
        CapabilityPolicy? policy = null, IReadOnlySet<string>? ids = null, string sessionId = "s")
    {
        var result = await provider.GetRequiredService<SearchToolsTool>().ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "discovery", ArgumentsJson = JsonSerializer.Serialize(arguments),
            Context = new ToolExecutionContext
            {
                WorkspaceId = "ws", SessionId = sessionId, AgentInstanceId = "agent",
                CapabilityPolicy = policy, DiscoverableToolIds = ids,
            },
        });
        Assert.IsTrue(result.Success, result.Error);
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(result.Output) <= ToolResultContextPolicy.MaxInlineUtf8Bytes);
        return JsonSerializer.Deserialize<JsonElement>(result.Output);
    }

    [TestMethod]
    public async Task StudioCanReadShortDescriptionAndPathAlongsideFullDescription()
    {
        await using var provider = SearchProvider();
        var registry = provider.GetRequiredService<IPuddingToolRegistry>();
        var api = new ToolCatalogApiController(new PuddingToolCatalogService(registry), new ToolPermissionPolicyService());
        var result = (OkObjectResult)api.Get("search_tools").Result!;
        var item = (ToolCatalogItemDto)result.Value!;
        Assert.AreEqual("列出或加载工具", item.ShortDescription);
        Assert.AreEqual("工具与技能/发现", item.CatalogPath);
        Assert.AreEqual(registry.GetDescriptor(item.ToolId)!.Description, item.Description);
    }

    [TestMethod]
    public async Task DirectoryFiltersBeforeGroupingAndBrowsingDoesNotPromoteAnyTool()
    {
        await using var provider = SearchProvider(
            new CatalogTool("read_office_document", "办公软件/Office 工具", "读取办公文档"),
            new CatalogTool("git_status", "Git/状态与历史", "查看仓库状态"),
            new CatalogTool("git_push", "Git/远程", "推送提交"),
            new CatalogTool("unavailable", "未启用/设备", "设备操作", "Installed"),
            new CatalogTool("profile_hidden", "隐藏组/任务", "不可见"));
        var policy = new CapabilityPolicy
        {
            AllowedToolNames = ["search_tools", "read_office_document", "git_status", "unavailable", "profile_hidden"]
        };
        var frozen = new HashSet<string> { "search_tools", "read_office_document", "git_status", "git_push", "unavailable" };
        Task<JsonElement> Search(object args) => DiscoverAsync(provider, args, policy, frozen);
        var root = await Search(new { action = "list" });
        CollectionAssert.AreEquivalent(new[] { "Git", "办公软件", "工具与技能" }, root.GetProperty("groups").Deserialize<string[]>());
        Assert.AreEqual(0, root.GetProperty("catalog").EnumerateObject().Count());
        var office = await Search(new { action = "list", path = "办公软件" });
        var path = office.GetProperty("groups")[0].GetString();
        Assert.AreEqual("办公软件/Office 工具", path);
        var leaf = await Search(new { action = "list", path });
        Assert.AreEqual("读取办公文档", leaf.GetProperty("catalog").GetProperty("read_office_document").GetString());
        Assert.IsFalse(leaf.GetRawText().Contains("详细说明"));
        var git = await Search(new { action = "list", path = "Git" });
        CollectionAssert.AreEqual(new[] { "Git/状态与历史" }, git.GetProperty("groups").Deserialize<string[]>());
        var byPrefix = await Search(new { query = "git_*" });
        Assert.AreEqual(1, byPrefix.GetProperty("total").GetInt32());
        var loaded = new HashSet<string>();
        foreach (var page in new[] { root, office, leaf, git, byPrefix })
        {
            Assert.AreEqual(0, ToolExposurePlanner.RegisterSearchResult("search_tools", true,
                page.GetRawText(), loaded, [Definition("git_status"), Definition("read_office_document")], out _, out _));
            Assert.IsFalse(page.GetRawText().Contains("git_push"));
        }
        Assert.IsEmpty(loaded);
        foreach (var query in new[] { "git_status", "查看仓库状态" })
        {
            var match = await Search(new { query });
            CollectionAssert.AreEqual(new[] { "git_status" }, match.GetProperty("loaded_tool_ids").Deserialize<string[]>());
        }
        var denied = await Search(new { query = "profile_hidden" });
        Assert.AreEqual(0, denied.GetProperty("loaded_tool_ids").GetArrayLength());
        var revoked = await DiscoverAsync(provider, new { action = "list" }, policy, new HashSet<string>());
        Assert.AreEqual(0, revoked.GetProperty("total").GetInt32());
    }

    [TestMethod]
    public async Task NamedBatchLoadsExactDefinitionsInOrderWithoutUnrelatedOrHiddenTools()
    {
        await using var provider = SearchProvider(
            new CatalogTool("git_status", "Git/查看", "状态"),
            new CatalogTool("git_log", "Git/查看", "日志"),
            new CatalogTool("git_diff", "Git/查看", "比较"),
            new CatalogTool("git_show", "Git/查看", "内容"),
            new CatalogTool("git_push", "Git/远程", "推送"),
            new CatalogTool("unrelated", "其他/工具", "无关"));
        const string query = "git_show, git_status git_log git_diff git_status git_push";
        var ids = new HashSet<string> { "search_tools", "git_show", "git_status", "git_log", "git_diff", "unrelated" };
        var result = await DiscoverAsync(provider, new { query }, ids: ids);
        CollectionAssert.AreEqual(new[] { "git_show", "git_status", "git_log", "git_diff" },
            result.GetProperty("loaded_tool_ids").Deserialize<string[]>());
        var capped = await DiscoverAsync(provider, new { query, max_results = 2 }, ids: ids);
        CollectionAssert.AreEqual(new[] { "git_show", "git_status" },
            capped.GetProperty("loaded_tool_ids").Deserialize<string[]>());
    }

    [TestMethod]
    public async Task ThousandToolsStayOutOfBootAndPaginateWithoutMissingOrPartialEntries()
    {
        var tools = Enumerable.Range(0, 1000)
            .Select(i => new CatalogTool($"office_{i:0000}", "办公软件/Office 工具/文档", "查看文档")).ToArray();
        await using var provider = SearchProvider(tools);
        var service = new PuddingToolSchemaService(provider.GetRequiredService<IPuddingToolRegistry>());
        var runtime = service.BuildLlmTools(null);
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(runtime, null, null, mainAgent: true);
        Assert.HasCount(1, manifest.VisibleTools);
        Assert.HasCount(1001, manifest.DiscoverableToolIds);
        string Brief(IEnumerable<LlmToolDefinition> definitions) => MainAgentToolBriefs.Build(
            definitions.Select(t => (t.Name, t.ShortDescription, t.CatalogPath)), new HashSet<string> { "search_tools" });
        Assert.AreEqual(Brief(runtime.Where(t => t.Name is "search_tools" or "office_0000")), Brief(runtime));
        StringAssert.Contains(Brief(runtime), "办公软件");
        Assert.IsFalse(Brief(runtime).Contains("office_"));
        var manyRoots = Brief(runtime.Select(t => t with { CatalogPath = "分类" + t.Name + "/子目录" }));
        StringAssert.Contains(manyRoots, "更多分类用 action=list");
        Assert.IsLessThan(1000, manyRoots.Length);
        var seen = new List<string>();
        int? offset = 0;
        do
        {
            var page = await DiscoverAsync(provider, new { action = "list", path = "办公软件/Office 工具/文档", offset });
            Assert.AreEqual(1000, page.GetProperty("total").GetInt32());
            Assert.AreEqual(0, page.GetProperty("loaded_tool_ids").GetArrayLength());
            seen.AddRange(page.GetProperty("catalog").EnumerateObject().Select(p => p.Name));
            var next = page.GetProperty("next_offset").Deserialize<int?>();
            Assert.IsTrue(next == null || next > offset);
            offset = next;
        } while (offset.HasValue);
        CollectionAssert.AreEqual(tools.Select(t => t.Descriptor.ToolId).ToArray(), seen.ToArray());
    }

    [TestMethod]
    public void ExposurePlanner_Defers_NonCore_Tools_And_Loads_Search_Matches()
    {
        var tools = new List<LlmToolDefinition>
        {
            Definition("search_tools"),
            Definition("goal_read"),
        };
        tools.AddRange(Enumerable.Range(0, 28).Select(index => Definition($"deferred_{index:00}")));

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var initial = ToolExposurePlanner.CreatePlan(tools, loaded);

        Assert.IsTrue(initial.DeferredLoadingEnabled);
        CollectionAssert.AreEquivalent(
            new[] { "goal_read", "search_tools" },
            initial.VisibleTools.Select(tool => tool.Name).ToArray());
        Assert.AreEqual(28, initial.DeferredToolCount);

        var added = ToolExposurePlanner.RegisterSearchResult(
            "search_tools",
            success: true,
            """{"loaded_tool_ids":["deferred_17","unknown_tool"]}""",
            loaded,
            tools,
            out _,
            out var unavailable);
        var nextRound = ToolExposurePlanner.CreatePlan(tools, loaded);

        Assert.AreEqual(1, added);
        // 目录里有、可曝光集里没有的 id 必须被交出来。过去它被静默丢弃：
        // search_tools 承诺「下一轮可见」，而提升被整段跳过，模型只能反复重试。
        CollectionAssert.Contains(unavailable.ToList(), "unknown_tool");
        CollectionAssert.Contains(nextRound.VisibleTools.Select(tool => tool.Name).ToArray(), "deferred_17");
        CollectionAssert.DoesNotContain(nextRound.VisibleTools.Select(tool => tool.Name).ToArray(), "unknown_tool");
    }

    [TestMethod]
    public void ExposurePlanner_Keeps_Small_Tool_Sets_Unchanged()
    {
        var tools = Enumerable.Range(0, 8)
            .Select(index => Definition($"tool_{index}"))
            .ToList();

        var plan = ToolExposurePlanner.CreatePlan(tools);

        Assert.IsFalse(plan.DeferredLoadingEnabled);
        CollectionAssert.AreEquivalent(
            tools.Select(tool => tool.Name).ToArray(),
            plan.VisibleTools.Select(tool => tool.Name).ToArray());
    }

    [TestMethod]
    public void ExposurePlanner_CommittedToolIds_KeepToolsVisible_WhenLoadedEmpty()
    {
        var tools = new List<LlmToolDefinition>
        {
            Definition("search_tools"),
            Definition("goal_read"),
        };
        tools.AddRange(Enumerable.Range(0, 28).Select(index => Definition($"deferred_{index:00}")));

        // loadedToolIds 为空（如进程内会话工具面尚未恢复），但 committedToolIds
        // 携带 session 已提交的工具集合 → 可见集不收缩，仍暴露已授权工具。
        var committed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "deferred_07",
            "deferred_19",
        };
        var plan = ToolExposurePlanner.CreatePlan(tools, committedToolIds: committed);

        Assert.IsTrue(plan.DeferredLoadingEnabled);
        var visible = plan.VisibleTools.Select(tool => tool.Name).ToArray();
        CollectionAssert.Contains(visible, "deferred_07");
        CollectionAssert.Contains(visible, "deferred_19");
        CollectionAssert.Contains(visible, "goal_read");
        CollectionAssert.Contains(visible, "search_tools");
        CollectionAssert.DoesNotContain(visible, "deferred_03");
    }

    [TestMethod]
    public void ExposurePlanner_LoadedAndCommitted_Union_IsAuthorizedSet()
    {
        var tools = new List<LlmToolDefinition>
        {
            Definition("search_tools"),
            Definition("goal_read"),
        };
        tools.AddRange(Enumerable.Range(0, 28).Select(index => Definition($"deferred_{index:00}")));

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "deferred_01" };
        var committed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "deferred_02" };

        var plan = ToolExposurePlanner.CreatePlan(tools, loaded, committed);

        var visible = plan.VisibleTools.Select(tool => tool.Name).ToArray();
        CollectionAssert.Contains(visible, "deferred_01");
        CollectionAssert.Contains(visible, "deferred_02");
        CollectionAssert.DoesNotContain(visible, "deferred_03");
    }

    [TestMethod]
    public void ExposurePlanner_CommittedToolIds_DoNotChange_SmallSet_Behavior()
    {
        var tools = Enumerable.Range(0, 8)
            .Select(index => Definition($"tool_{index}"))
            .ToList();

        var plan = ToolExposurePlanner.CreatePlan(
            tools,
            committedToolIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tool_3" });

        // 阈值内路径不受 committedToolIds 影响：不启用延迟加载，全量可见
        Assert.IsFalse(plan.DeferredLoadingEnabled);
        CollectionAssert.AreEquivalent(
            tools.Select(tool => tool.Name).ToArray(),
            plan.VisibleTools.Select(tool => tool.Name).ToArray());
    }

    [TestMethod]
    public void ExposurePlanner_WithoutSearchTools_FailsOpen_ToFullSet()
    {
        var tools = Enumerable.Range(0, 30)
            .Select(index => Definition($"tool_{index}"))
            .ToList();

        // availableTools 无 search_tools → fail-open 返回全量（现有行为不回归）
        var plan = ToolExposurePlanner.CreatePlan(tools);

        Assert.IsFalse(plan.DeferredLoadingEnabled);
        CollectionAssert.AreEquivalent(
            tools.Select(tool => tool.Name).ToArray(),
            plan.VisibleTools.Select(tool => tool.Name).ToArray());
    }

    [TestMethod]
    public async Task SearchTools_LoadsCliQuotaFromModelsPackageOnlyWhenGranted()
    {
        var models = HostToolPackage.ReadInstalled(Path.Combine(RepoLayout.Root, "Source", "PuddingHost", "ToolPackages"))
            .Single(p => p.Id == "pudding.models");
        var services = new ServiceCollection();
        services.AddSingleton(sp => new HostToolContributions(sp, [models]));
        HostToolContributions.Register(services);
        services.AddPuddingToolRegistry();
        services.AddPuddingToolsFromAssembly(typeof(CliQuotaTool).Assembly);
        await using var provider = services.BuildServiceProvider();

        var permissions = provider.GetRequiredService<IToolPermissionPolicyService>();
        var catalog = provider.GetRequiredService<IPuddingToolCatalogService>();
        var api = new CapabilityApiController(catalog, permissions);
        var response = api.Get("cap-cli-quota", CancellationToken.None).Result as OkObjectResult;
        var capability = response?.Value as CapabilityDto;
        Assert.IsNotNull(capability);
        Assert.AreEqual(models.Id, capability.SourceId);
        Assert.AreEqual("cli_quota", capability.ToolName);

        var query = new { query = "cli_quota" };
        var allowed = permissions.BuildCapabilityPolicy(catalog.ListTools(), ["search_tools", capability.ToolName], false);
        var loaded = await DiscoverAsync(provider, query, allowed);
        CollectionAssert.AreEqual(new[] { "cli_quota" }, loaded.GetProperty("loaded_tool_ids").Deserialize<string[]>());

        var restricted = permissions.BuildCapabilityPolicy(catalog.ListTools(), ["search_tools"], false);
        var denied = await DiscoverAsync(provider, query, restricted);
        Assert.AreEqual(0, denied.GetProperty("loaded_tool_ids").GetArrayLength());
    }

    [TestMethod]
    public async Task SearchTools_Returns_Only_Capability_Visible_Matches()
    {
        var services = new ServiceCollection();
        services.AddSingleton<SearchToolsTool>();
        services.AddSingleton<AllowedDatabaseTool>();
        services.AddSingleton<HiddenDatabaseTool>();
        services.AddSingleton<IPuddingToolRegistry>(sp => new PuddingToolRegistry(
            [
                sp.GetRequiredService<SearchToolsTool>(),
                sp.GetRequiredService<AllowedDatabaseTool>(),
                sp.GetRequiredService<HiddenDatabaseTool>(),
            ],
            new ToolPermissionPolicyService()));

        await using var provider = services.BuildServiceProvider();
        var tool = provider.GetRequiredService<SearchToolsTool>();
        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "search-call-1",
            ArgumentsJson = """{"query":"database","maxResults":10}""",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "workspace-1",
                SessionId = "session-1",
                AgentInstanceId = "agent-1",
                CapabilityPolicy = new CapabilityPolicy
                {
                    AllowedToolNames = ["search_tools", "allowed_database"],
                },
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        using var document = JsonDocument.Parse(result.Output);
        var loadedIds = document.RootElement
            .GetProperty("loaded_tool_ids")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        CollectionAssert.AreEqual(new[] { "allowed_database" }, loadedIds);
        Assert.IsFalse(result.Output.Contains("hidden_database", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SearchTools_CryptoSm_ReturnsRequiredParamsContainingAction()
    {
        await using var provider = SearchProvider(new CryptoSmTool());

        var json = await DiscoverAsync(provider, new { query = "crypto_sm" });
        var result = JsonSerializer.Deserialize<SearchToolsResult>(json.GetRawText());

        Assert.IsNotNull(result);
        Assert.HasCount(1, result.Matches);
        var match = result.Matches[0];
        Assert.AreEqual("crypto_sm", match.ToolId);
        Assert.IsNotNull(match.RequiredParams);
        CollectionAssert.Contains(match.RequiredParams, "action");
        Assert.IsNotNull(match.ParamsHint);
        StringAssert.Contains(match.ParamsHint, "action");
    }

    [TestMethod]
    public async Task SearchTools_ToolWithoutRequiredParams_ReturnsEmptyArrayNotNull()
    {
        await using var provider = SearchProvider(new AllowedDatabaseTool());

        var json = await DiscoverAsync(provider, new { query = "allowed_database" });
        var matchEl = json.GetProperty("matches")[0];
        var reqProp = matchEl.GetProperty("required_params");

        Assert.AreEqual(JsonValueKind.Array, reqProp.ValueKind);
        Assert.AreEqual(0, reqProp.GetArrayLength());

        var result = JsonSerializer.Deserialize<SearchToolsResult>(json.GetRawText());
        Assert.IsNotNull(result);
        Assert.IsNotNull(result.Matches[0].RequiredParams);
        Assert.IsEmpty(result.Matches[0].RequiredParams);
    }

    [TestMethod]
    public async Task SearchTools_RequiredParams_EnforcesMaxCountAnd256CharLimit()
    {
        var manyParams = Enumerable.Range(1, 20).Select(i => $"p{i:D2}").ToArray();
        var longParams = Enumerable.Range(1, 12).Select(i => $"very_long_required_param_name_{i:D2}_padding").ToArray();
        await using var provider = SearchProvider(
            new ParamSummaryTool("many_required_tool", manyParams),
            new ParamSummaryTool("long_required_tool", longParams));

        var manyJson = await DiscoverAsync(provider, new { query = "many_required_tool" });
        var manyMatch = JsonSerializer.Deserialize<SearchToolsResult>(manyJson.GetRawText())!.Matches[0];
        Assert.HasCount(SearchToolsTool.MaxRequiredParamCount, manyMatch.RequiredParams);
        CollectionAssert.AreEqual(manyParams.Take(SearchToolsTool.MaxRequiredParamCount).ToArray(), manyMatch.RequiredParams);
        Assert.IsNotNull(manyMatch.ParamsHint);
        Assert.IsLessThanOrEqualTo(SearchToolsTool.MaxRequiredParamsTotalChars, manyMatch.ParamsHint.Length);

        var longJson = await DiscoverAsync(provider, new { query = "long_required_tool" });
        var longMatch = JsonSerializer.Deserialize<SearchToolsResult>(longJson.GetRawText())!.Matches[0];
        Assert.IsNotEmpty(longMatch.RequiredParams);
        Assert.IsLessThan(longParams.Length, longMatch.RequiredParams.Length);
        Assert.IsNotNull(longMatch.ParamsHint);
        Assert.IsLessThanOrEqualTo(SearchToolsTool.MaxRequiredParamsTotalChars, longMatch.ParamsHint.Length);
    }

    [TestMethod]
    public async Task SearchTools_List_ReturnsGroupCountsAndSampleToolIdRespectingFilters()
    {
        await using var provider = SearchProvider(
            new CatalogTool("git_status", "Git/状态与历史", "查看仓库状态"),
            new CatalogTool("git_log", "Git/状态与历史", "查看提交历史"),
            new CatalogTool("git_commit", "Git/提交", "提交变更"),
            new CatalogTool("git_push", "Git/远程", "推送提交"),
            new CatalogTool("git_unavailable", "Git/远程", "未启用工具", "Installed"),
            new CatalogTool("git_hidden", "Git/隐藏", "不可发现工具"),
            new CatalogTool("read_office_document", "办公软件/Office 工具", "读取办公文档"));
        var policy = new CapabilityPolicy
        {
            AllowedToolNames =
            [
                "search_tools", "git_status", "git_log", "git_commit",
                "git_unavailable", "git_hidden", "read_office_document"
            ]
        };
        var discoverable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "search_tools", "git_status", "git_log", "git_commit",
            "git_push", "git_unavailable", "read_office_document"
        };

        var rootJson = await DiscoverAsync(provider, new { action = "list" }, policy, discoverable);
        var root = JsonSerializer.Deserialize<SearchToolsListResult>(rootJson.GetRawText());
        Assert.IsNotNull(root);
        CollectionAssert.AreEquivalent(new[] { "Git", "办公软件", "工具与技能" }, root.Groups);
        Assert.HasCount(root.Groups.Length, root.GroupDetails);
        var gitDetail = root.GroupDetails.Single(d => d.Path == "Git");
        Assert.AreEqual(3, gitDetail.Count);
        Assert.AreEqual("git_commit", gitDetail.SampleToolId);
        var officeDetail = root.GroupDetails.Single(d => d.Path == "办公软件");
        Assert.AreEqual(1, officeDetail.Count);
        Assert.AreEqual("read_office_document", officeDetail.SampleToolId);
        Assert.IsFalse(rootJson.GetRawText().Contains("git_push", StringComparison.Ordinal));
        Assert.IsFalse(rootJson.GetRawText().Contains("git_hidden", StringComparison.Ordinal));
        Assert.IsFalse(rootJson.GetRawText().Contains("git_unavailable", StringComparison.Ordinal));

        var gitJson = await DiscoverAsync(provider, new { action = "list", path = "Git" }, policy, discoverable);
        var git = JsonSerializer.Deserialize<SearchToolsListResult>(gitJson.GetRawText());
        Assert.IsNotNull(git);
        CollectionAssert.AreEquivalent(new[] { "Git/提交", "Git/状态与历史" }, git.Groups);
        Assert.AreEqual(2, git.GroupDetails.Single(d => d.Path == "Git/状态与历史").Count);
        Assert.AreEqual("git_log", git.GroupDetails.Single(d => d.Path == "Git/状态与历史").SampleToolId);
        Assert.AreEqual(1, git.GroupDetails.Single(d => d.Path == "Git/提交").Count);
        Assert.AreEqual("git_commit", git.GroupDetails.Single(d => d.Path == "Git/提交").SampleToolId);

        var leafJson = await DiscoverAsync(provider, new { action = "list", path = "Git/状态与历史" }, policy, discoverable);
        var leaf = JsonSerializer.Deserialize<SearchToolsListResult>(leafJson.GetRawText());
        Assert.IsNotNull(leaf);
        Assert.IsEmpty(leaf.Groups);
        Assert.IsEmpty(leaf.GroupDetails);
        Assert.HasCount(2, leaf.Catalog);

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in new[] { rootJson, gitJson, leafJson })
        {
            Assert.AreEqual(0, ToolExposurePlanner.RegisterSearchResult(
                "search_tools", true, page.GetRawText(), loaded,
                [Definition("git_status"), Definition("git_log"), Definition("git_commit")], out _, out _));
        }
        Assert.IsEmpty(loaded);
    }

    [TestMethod]
    public async Task SearchTools_List_ManyGroups_PaginatesGroupsAndDetailsInLockstepWithinBudget()
    {
        var tools = Enumerable.Range(0, 220)
            .SelectMany(i => new[]
            {
                new CatalogTool($"grp_{i:000}_b", $"分类_{i:000}/子目录", "工具B"),
                new CatalogTool($"grp_{i:000}_a", $"分类_{i:000}/子目录", "工具A"),
            })
            .ToArray();
        await using var provider = SearchProvider(tools);

        var seenGroups = new List<string>();
        var seenDetails = new List<SearchToolsGroupDetail>();
        int? offset = 0;
        var pageCount = 0;
        do
        {
            pageCount++;
            var pageJson = await DiscoverAsync(provider, new { action = "list", offset });
            var page = JsonSerializer.Deserialize<SearchToolsListResult>(pageJson.GetRawText());
            Assert.IsNotNull(page);
            Assert.AreEqual(221, page.Total);
            Assert.HasCount(page.Groups.Length, page.GroupDetails);
            for (var i = 0; i < page.Groups.Length; i++)
                Assert.AreEqual(page.Groups[i], page.GroupDetails[i].Path);
            seenGroups.AddRange(page.Groups);
            seenDetails.AddRange(page.GroupDetails);
            Assert.IsTrue(page.NextOffset is null || page.NextOffset > offset);
            offset = page.NextOffset;
        } while (offset.HasValue);

        Assert.IsGreaterThan(1, pageCount, "221 groups should span multiple pages within 8 KiB budget");
        Assert.HasCount(221, seenGroups);
        Assert.HasCount(221, seenGroups.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        var sampleGroup = seenDetails.Single(d => d.Path == "分类_042");
        Assert.AreEqual(2, sampleGroup.Count);
        Assert.AreEqual("grp_042_a", sampleGroup.SampleToolId);
    }

    [TestMethod]
    public async Task SearchTools_ActionLoaded_ReturnsCurrentRoundVisibleToolsReadOnlyWithParamSummary()
    {
        var sessions = new AgentSessionManager();
        await using var provider = SearchProviderWithSessions(
            sessions,
            new CryptoSmTool(),
            new CatalogTool("git_status", "Git/状态与历史", "查看仓库状态"),
            new CatalogTool("revoked_tool", "安全/内部", "已撤权工具"),
            new CatalogTool("hidden_tool", "隐藏/内部", "不可发现工具"));

        sessions.RememberVisibleToolOrder("session-loaded-1",
            ["search_tools", "crypto_sm", "git_status", "revoked_tool", "hidden_tool", "crypto_sm"]);

        var policy = new CapabilityPolicy
        {
            AllowedToolNames = ["search_tools", "crypto_sm", "git_status", "hidden_tool"]
        };
        var discoverable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "search_tools", "crypto_sm", "git_status", "revoked_tool"
        };

        var json = await DiscoverAsync(provider, new { action = "loaded" }, policy, discoverable, sessionId: "session-loaded-1");
        var loadedResult = JsonSerializer.Deserialize<SearchToolsLoadedResult>(json.GetRawText());
        Assert.IsNotNull(loadedResult);
        Assert.AreEqual("loaded", loadedResult.Action);
        Assert.AreEqual(3, loadedResult.Total);
        Assert.IsNull(loadedResult.NextOffset);
        CollectionAssert.AreEqual(new[] { "search_tools", "crypto_sm", "git_status" }, loadedResult.VisibleToolIds);
        Assert.IsFalse(json.GetRawText().Contains("revoked_tool", StringComparison.Ordinal));
        Assert.IsFalse(json.GetRawText().Contains("hidden_tool", StringComparison.Ordinal));

        var cryptoMatch = loadedResult.Matches.Single(m => m.ToolId == "crypto_sm");
        CollectionAssert.Contains(cryptoMatch.RequiredParams, "action");
        Assert.IsNotNull(cryptoMatch.ParamsHint);
        StringAssert.Contains(cryptoMatch.ParamsHint, "action");

        // 只读性：RegisterSearchResult 不得把 action=loaded 的输出当作新加载事件写入 loaded 集合
        var loadedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.AreEqual(0, ToolExposurePlanner.RegisterSearchResult(
            "search_tools", true, json.GetRawText(), loadedSet,
            [Definition("search_tools"), Definition("crypto_sm"), Definition("git_status")], out _, out _));
        Assert.IsEmpty(loadedSet);

        // 其他无记录会话返回空列表
        var otherJson = await DiscoverAsync(provider, new { action = "loaded" }, policy, discoverable, sessionId: "session-empty");
        var other = JsonSerializer.Deserialize<SearchToolsLoadedResult>(otherJson.GetRawText());
        Assert.IsNotNull(other);
        Assert.AreEqual(0, other.Total);
        Assert.IsEmpty(other.VisibleToolIds);
        Assert.IsEmpty(other.Matches);
    }

    [TestMethod]
    public async Task SearchTools_ActionLoaded_FallsBackToRememberedLoadedIds_AndExcludesBudgetEvicted()
    {
        var sessions = new AgentSessionManager();
        await using var provider = SearchProviderWithSessions(
            sessions,
            new CatalogTool("git_status", "Git/状态与历史", "查看仓库状态"),
            new CatalogTool("read_office_document", "办公软件/Office 工具", "读取办公文档"),
            new CatalogTool("old_evicted_tool", "办公软件/旧工具", "被预算淘汰"));

        // 场景 1：仅记住 loadedToolIds、尚未记录 visibleToolOrder → 回退展示 loadedToolIds（确定性排序）
        sessions.RememberLoadedToolIds("s-fallback", ["read_office_document", "git_status"]);
        var fallbackJson = await DiscoverAsync(provider, new { action = "loaded" }, sessionId: "s-fallback");
        var fallback = JsonSerializer.Deserialize<SearchToolsLoadedResult>(fallbackJson.GetRawText());
        Assert.IsNotNull(fallback);
        CollectionAssert.AreEqual(new[] { "git_status", "read_office_document" }, fallback.VisibleToolIds);

        // 场景 2：预算淘汰后 visibleToolOrder 仅剩本轮可见集 → 以 visibleToolOrder 为准，不谎报已淘汰工具
        sessions.RememberLoadedToolIds("s-evicted", ["git_status", "old_evicted_tool"]);
        sessions.RememberVisibleToolOrder("s-evicted", ["search_tools", "git_status"]);
        var evictedJson = await DiscoverAsync(provider, new { action = "loaded" }, sessionId: "s-evicted");
        var evicted = JsonSerializer.Deserialize<SearchToolsLoadedResult>(evictedJson.GetRawText());
        Assert.IsNotNull(evicted);
        CollectionAssert.AreEqual(new[] { "search_tools", "git_status" }, evicted.VisibleToolIds);
        Assert.IsFalse(evictedJson.GetRawText().Contains("old_evicted_tool", StringComparison.Ordinal));

        // 场景 3：无 AgentSessionManager 注册时平滑降级为空，不抛异常
        await using var bareProvider = SearchProvider(new CatalogTool("git_status", "Git/状态与历史", "查看仓库状态"));
        var bareJson = await DiscoverAsync(bareProvider, new { action = "loaded" }, sessionId: "s-bare");
        var bare = JsonSerializer.Deserialize<SearchToolsLoadedResult>(bareJson.GetRawText());
        Assert.IsNotNull(bare);
        Assert.AreEqual(0, bare.Total);
        Assert.IsEmpty(bare.VisibleToolIds);
    }

    [TestMethod]
    public async Task SearchTools_ActionLoaded_PaginatesLargeVisibleSetWithinBudget()
    {
        var sessions = new AgentSessionManager();
        var tools = Enumerable.Range(0, 120)
            .Select(i => new CatalogTool($"loaded_tool_{i:000}", "批处理/测试", $"工具说明_{i:000}"))
            .ToArray();
        await using var provider = SearchProviderWithSessions(sessions, tools);
        var expectedOrder = tools.Select(t => t.Descriptor.ToolId).ToArray();
        sessions.RememberVisibleToolOrder("s-large", expectedOrder);

        var seen = new List<string>();
        int? offset = 0;
        var pages = 0;
        do
        {
            pages++;
            var pageJson = await DiscoverAsync(provider, new { action = "loaded", offset }, sessionId: "s-large");
            var page = JsonSerializer.Deserialize<SearchToolsLoadedResult>(pageJson.GetRawText());
            Assert.IsNotNull(page);
            Assert.AreEqual(120, page.Total);
            Assert.HasCount(page.VisibleToolIds.Length, page.Matches);
            seen.AddRange(page.VisibleToolIds);
            Assert.IsTrue(page.NextOffset is null || page.NextOffset > offset);
            offset = page.NextOffset;
        } while (offset.HasValue);

        Assert.IsGreaterThan(1, pages, "120 visible tools should paginate within 8 KiB budget");
        CollectionAssert.AreEqual(expectedOrder, seen.ToArray());
    }

    [TestMethod]
    public void FrozenManifest_DiscoveredTool_IsPromoted_AtNextLlmRoundBoundary()
    {
        var runtime = new List<LlmToolDefinition> { Definition("search_tools"), Definition("goal_read") };
        runtime.AddRange(Enumerable.Range(0, 28).Select(index => Definition($"deferred_{index:00}")));

        // committedToolIds = dispatch 开始时的 loadedToolIds 快照（生产由 BuildFrozenToolManifest 传入）
        var committed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(runtime, null, committed);

        Assert.IsTrue(manifest.ExposurePlan.DeferredLoadingEnabled);
        Assert.AreEqual(28, manifest.ExposurePlan.DeferredToolCount);

        // 当前 LLM round 内 search_tools 命中：loadedToolIds append-only 追加。
        var added = ToolExposurePlanner.RegisterSearchResult(
            "search_tools",
            success: true,
            """{"loaded_tool_ids":["deferred_05"]}""",
            committed,
            runtime, out _, out _);
        Assert.AreEqual(1, added);

        // 当前 provider request 已冻结：执行 search_tools 时不能原地修改该 round 的 schema。
        CollectionAssert.DoesNotContain(
            manifest.VisibleTools.Select(tool => tool.Name).ToArray(),
            "deferred_05");

        // 下一 LLM round：显式单调提升，不等待下一个外部用户 Turn。
        var roundVisibleTools = manifest.VisibleTools.ToList();
        var promoted = AgentExecutionService.PromoteLoadedToolsForNextRound(
            manifest,
            committed,
            roundVisibleTools);

        Assert.AreEqual(1, promoted.PromotedToolCount);
        CollectionAssert.Contains(
            roundVisibleTools.Select(tool => tool.Name).ToArray(),
            "deferred_05");

        // C01-B AC6：轮边界提交返回结构化曝光事实。
        Assert.AreEqual(1, promoted.ExposureRevision, "曝光集合变化 → ExposureRevision 从 0 推进到 1");
        Assert.IsTrue(promoted.IsExposureEpochChange, "集合变化必须可观测为曝光纪元变更");
        StringAssert.Contains(promoted.ChangeReason, "tool_exposure_changed");
        // R4：稳定追加序相对 legacy 全量字母序发生偏差 → 必须是一次显式 epoch（一次且仅一次）。
        StringAssert.Contains(promoted.ChangeReason, "ordering_strategy_changed");
        // 稳定追加序：既有可见项相对顺序不变，新增项只追加到末尾。
        CollectionAssert.AreEqual(
            manifest.VisibleTools.Select(tool => tool.Name).ToArray(),
            roundVisibleTools
                .Take(manifest.VisibleTools.Count)
                .Select(tool => tool.Name)
                .ToArray(),
            "既有项相对顺序不得改变（稳定追加序）");
        Assert.AreEqual(
            "deferred_05",
            roundVisibleTools[^1].Name,
            "新增定义只允许追加到末尾");
    }

    [TestMethod]
    public void ToolDiscoveryLoopTracker_Fuses_ChangedQueries_And_Resets_OnTaskTool()
    {
        var tracker = new ToolDiscoveryLoopTracker(maxConsecutiveCalls: 3);

        Assert.IsFalse(tracker.Observe("search_tools"));
        Assert.IsFalse(tracker.Observe("SEARCH_TOOLS"));
        Assert.IsTrue(tracker.Observe("search_tools"));
        Assert.AreEqual(3, tracker.ConsecutiveCalls);

        Assert.IsFalse(tracker.Observe("file_read"));
        Assert.AreEqual(0, tracker.ConsecutiveCalls);
        Assert.IsFalse(tracker.Observe("search_tools"));
    }

    [TestMethod]
    public void FrozenManifest_CommittedSnapshot_IsDefensiveCopy_AndWiredIntoPlan()
    {
        var runtime = new List<LlmToolDefinition> { Definition("search_tools"), Definition("goal_read") };
        runtime.AddRange(Enumerable.Range(0, 28).Select(index => Definition($"deferred_{index:00}")));

        var committed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "deferred_09" };
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(runtime, null, committed);

        // committed 参数生产接线生效：loadedToolIds 为空时 committed 工具仍可见（不收缩）
        CollectionAssert.Contains(
            manifest.VisibleTools.Select(tool => tool.Name).ToArray(),
            "deferred_09");

        // 冻结语义：构建后再改传入集合（模拟 turn 内 search_tools 追加）不影响已冻结清单
        committed.Add("deferred_21");
        CollectionAssert.DoesNotContain(
            manifest.VisibleTools.Select(tool => tool.Name).ToArray(),
            "deferred_21");
        Assert.AreEqual(1, manifest.CommittedToolIds.Count);
    }

    [TestMethod]
    public void FrozenManifest_MergesRuntimeOnlyTools_AndFiltersRequestDefinitions()
    {
        var runtime = new List<LlmToolDefinition>
        {
            Definition("spawn_sub_agent"),
            Definition("goal_read"),
            Definition("search_tools"),
        };
        var request = new List<LlmToolDefinition>
        {
            Definition("goal_read"),
            Definition("db_only_tool"),
        };

        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(
            runtime,
            request,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        // DB 下发中被 runtime 过滤掉的 db_only_tool 不进 allLlmTools；runtime 独有工具被合并
        var allNames = manifest.AllLlmTools.Select(tool => tool.Name).ToArray();
        CollectionAssert.DoesNotContain(allNames, "db_only_tool");
        CollectionAssert.Contains(allNames, "spawn_sub_agent");
        CollectionAssert.Contains(allNames, "search_tools");
        Assert.AreEqual(2, manifest.RuntimeMergedToolNames.Count);

        // 阈值内（2 ≤ 24）不启用延迟加载，全量可见
        Assert.IsFalse(manifest.ExposurePlan.DeferredLoadingEnabled);
        CollectionAssert.AreEquivalent(
            allNames,
            manifest.VisibleTools.Select(tool => tool.Name).ToArray());
    }

    [TestMethod]
    public void ExposurePlanner_SubAgentPreload_PutsReadBundleInVisibleSet()
    {
        // 接近真实的子代理工具面：核心管理类 + 一大堆其它 + 干活三件套。
        var tools = new List<LlmToolDefinition>
        {
            Definition("search_tools"),
            Definition("goal_read"),
            Definition("send_message"),
            Definition("sleep"),
            Definition("spawn_sub_agent"),
        };
        tools.AddRange(Enumerable.Range(0, 30).Select(index => Definition($"deferred_{index:00}")));
        tools.Add(Definition("file_read"));
        tools.Add(Definition("file_search"));
        tools.Add(Definition("search_grep"));

        // 修复前的子代理：新 session 已加载集为空，干活三件套全落在 deferred。
        var withoutPreload = ToolExposurePlanner.CreatePlan(
            tools, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var withoutVisible = withoutPreload.VisibleTools.Select(tool => tool.Name).ToArray();
        CollectionAssert.DoesNotContain(withoutVisible, "file_read");
        CollectionAssert.DoesNotContain(withoutVisible, "file_search");
        CollectionAssert.DoesNotContain(withoutVisible, "search_grep");

        // 修复后：派发方声明 PreloadToolIds，首轮就在可见集里，不必额外跑一轮 search_tools。
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "file_read", "file_search", "search_grep",
        };
        var withPreload = ToolExposurePlanner.CreatePlan(tools, loaded);
        var withVisible = withPreload.VisibleTools.Select(tool => tool.Name).ToArray();
        CollectionAssert.Contains(withVisible, "file_read");
        CollectionAssert.Contains(withVisible, "file_search");
        CollectionAssert.Contains(withVisible, "search_grep");
        // 核心管理面的语义不变
        CollectionAssert.Contains(withVisible, "search_tools");
        CollectionAssert.Contains(withVisible, "goal_read");
    }

    [TestMethod]
    public void CoreToolIds_DoesNotContain_SubAgentWorkingSet()
    {
        // 设计决定：read 三件套通过 PreloadToolIds 按需预加载，**不**塞进全局核心集。
        // CoreToolIds 是所有 agent 共用的常量，往里面加东西会让每个 agent 的首轮前缀变化，
        // 并且让主代理也白白多背 schema。本用例把这条决定钉死。
        var core = ToolExposurePlanner.CoreToolIds.ToList();
        CollectionAssert.DoesNotContain(core, "file_read");
        CollectionAssert.DoesNotContain(core, "file_search");
        CollectionAssert.DoesNotContain(core, "search_grep");
        CollectionAssert.Contains(core, "search_tools");
    }

    private static LlmToolDefinition Definition(string name) => new()
    {
        Name = name,
        Description = $"Description for {name}",
        Parameters = new ToolParameterSchema([], []),
    };

    [Tool(
        "allowed_database",
        "Allowed database query",
        "Read records from the project database.",
        ToolCategory.Query,
        ToolPermissionLevel.Low,
        ToolSafetyFlags.ReadOnly)]
    private sealed class AllowedDatabaseTool : PuddingToolBase<EmptyArgs>
    {
        protected override Task<ToolExecutionResult> ExecuteCoreAsync(
            EmptyArgs args,
            ToolExecutionContext context,
            CancellationToken ct) => Task.FromResult(ToolExecutionResult.Ok("ok"));
    }

    [Tool(
        "hidden_database",
        "Hidden database administration",
        "Administer hidden database records.",
        ToolCategory.Query,
        ToolPermissionLevel.Low,
        ToolSafetyFlags.ReadOnly)]
    private sealed class HiddenDatabaseTool : PuddingToolBase<EmptyArgs>
    {
        protected override Task<ToolExecutionResult> ExecuteCoreAsync(
            EmptyArgs args,
            ToolExecutionContext context,
            CancellationToken ct) => Task.FromResult(ToolExecutionResult.Ok("ok"));
    }

    private sealed record EmptyArgs;

    private sealed class ParamSummaryTool(string id, string[] requiredParams) : IPuddingTool
    {
        public ToolDescriptor Descriptor { get; } = new()
        {
            ToolId = id,
            Name = id,
            Description = $"Tool {id} with required params.",
            ShortDescription = id,
            PermissionLevel = ToolPermissionLevel.Low,
            Parameters = new ToolParameterSchema(
                requiredParams.Select(p => new ToolParameter(p, "string", p)).ToArray(),
                requiredParams),
        };

        public Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct = default)
            => Task.FromResult(ToolExecutionResult.Ok("ok"));
    }
}
