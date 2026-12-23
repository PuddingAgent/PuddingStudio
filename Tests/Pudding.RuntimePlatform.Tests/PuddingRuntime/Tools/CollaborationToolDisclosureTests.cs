using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class CollaborationToolDisclosureTests
{
    private static LlmToolDefinition Def(string id) => new()
    {
        Name = id,
        Description = id,
        Parameters = new([], []),
    };

    private static string[] VisibleNames(IEnumerable<string> catalogIds, IEnumerable<string> loadedIds, bool mainAgent = true)
    {
        var catalog = catalogIds.Select(Def).ToArray();
        var plan = ToolExposurePlanner.CreatePlan(
            catalog,
            new HashSet<string>(loadedIds, StringComparer.OrdinalIgnoreCase),
            mainAgent: mainAgent);
        return plan.VisibleTools.Select(t => t.Name).ToArray();
    }

    private static ContextRequest Req(string message) => new()
    {
        UserMessage = message,
        WorkspaceId = "ws",
        SessionId = "s",
        Template = new AgentTemplateDefinition
        {
            TemplateId = "tpl",
            Name = "test",
            TemplateType = AgentTemplateType.Service,
        },
    };

    [TestMethod]
    public void TaskReadDiscoveryNeverActivatesWritesOrManagerTools()
    {
        var catalog = new[] { "search_tools", "task_list", "task_get", "task_claim", "task_update", "manage_tasks", "manage_agents" };

        var afterList = VisibleNames(catalog, ["task_list"]);
        CollectionAssert.AreEquivalent(new[] { "search_tools", "task_list", "task_get" }, afterList);

        var afterClaim = VisibleNames(catalog, ["task_claim"]);
        CollectionAssert.AreEquivalent(
            new[] { "search_tools", "task_list", "task_get", "task_claim", "task_update" },
            afterClaim);
    }

    [TestMethod]
    public void TodoSubAgentGoalAndMessagingBundlesPreserveReadWriteSafety()
    {
        var todoCatalog = new[] { "search_tools", "todo_read", "todo_write", "todo_check" };
        CollectionAssert.AreEquivalent(new[] { "search_tools", "todo_read" }, VisibleNames(todoCatalog, ["todo_read"]));
        CollectionAssert.AreEquivalent(
            new[] { "search_tools", "todo_read", "todo_write", "todo_check" },
            VisibleNames(todoCatalog, ["todo_write"]));

        var subCatalog = new[] { "search_tools", "spawn_sub_agent", "query_sub_agents" };
        CollectionAssert.AreEquivalent(new[] { "search_tools", "query_sub_agents" }, VisibleNames(subCatalog, ["query_sub_agents"]));
        CollectionAssert.AreEquivalent(
            new[] { "search_tools", "spawn_sub_agent", "query_sub_agents" },
            VisibleNames(subCatalog, ["spawn_sub_agent"]));

        var goalCatalog = new[] { "search_tools", "goal_read", "goal_update", "goal_start" };
        CollectionAssert.AreEquivalent(new[] { "search_tools", "goal_read" }, VisibleNames(goalCatalog, ["goal_read"]));
        CollectionAssert.AreEquivalent(new[] { "search_tools", "goal_read", "goal_update" }, VisibleNames(goalCatalog, ["goal_update"]));

        var msgCatalog = new[] { "search_tools", "list_agents", "send_message", "receive_messages", "list_feishu_recipients" };
        CollectionAssert.AreEquivalent(new[] { "search_tools", "receive_messages" }, VisibleNames(msgCatalog, ["receive_messages"]));
        CollectionAssert.AreEquivalent(
            new[] { "search_tools", "list_agents", "send_message", "receive_messages" },
            VisibleNames(msgCatalog, ["send_message"]));
    }

    [TestMethod]
    public async Task SearchToolsAliasesRecallRealLogQueriesAndSuppressGenericNoise()
    {
        var descriptors = new[]
        {
            new ToolDescriptor { ToolId = "manage_tasks", Name = "manage_tasks", Description = "看板 CRUD", ShortDescription = "管理全局任务看板", CatalogPath = "任务与工作流/任务看板", Category = ToolCategory.Orchestration },
            new ToolDescriptor { ToolId = "manage_agents", Name = "manage_agents", Description = "施工队管理", ShortDescription = "组建回收任务施工队", CatalogPath = "任务与工作流/施工队", Category = ToolCategory.Orchestration },
            new ToolDescriptor { ToolId = "list_agents", Name = "list_agents", Description = "列出可通信智能体", ShortDescription = "列出智能体", CatalogPath = "消息/通讯录", Category = ToolCategory.Query },
            new ToolDescriptor { ToolId = "list_dir", Name = "list_dir", Description = "列出目录", ShortDescription = "列出目录", CatalogPath = "文件/检索", Category = ToolCategory.Query },
            new ToolDescriptor { ToolId = "keyvault_list", Name = "keyvault_list", Description = "列出密钥", ShortDescription = "列出密钥条目", CatalogPath = "运维与安全/凭据", Category = ToolCategory.Query },
            new ToolDescriptor { ToolId = "receive_messages", Name = "receive_messages", Description = "读取收件箱", ShortDescription = "读取收件箱", CatalogPath = "消息/收发", Category = ToolCategory.Query },
            new ToolDescriptor { ToolId = "shell", Name = "shell", Description = "执行短命令", ShortDescription = "执行短命令", CatalogPath = "终端/命令", Category = ToolCategory.Execute },
            new ToolDescriptor { ToolId = "terminal_start", Name = "terminal_start", Description = "启动后台终端", ShortDescription = "启动终端任务", CatalogPath = "终端/后台任务", Category = ToolCategory.Execute },
        };

        var services = new ServiceCollection();
        services.AddSingleton<SearchToolsTool>();
        services.AddSingleton<IPuddingToolRegistry>(new FakeRegistry(descriptors));
        await using var provider = services.BuildServiceProvider();
        var tool = provider.GetRequiredService<SearchToolsTool>();
        var ctx = new ToolExecutionContext
        {
            WorkspaceId = "ws-test",
            AgentInstanceId = "agent-test",
            SessionId = "disclosure-alias-test",
        };

        async Task<string[]> SearchAsync(string query)
        {
            var result = await tool.ExecuteAsync(new ToolExecutionRequest
            {
                ToolCallId = "call-" + query,
                ArgumentsJson = JsonSerializer.Serialize(new { query }),
                Context = ctx,
            });
            using var doc = JsonDocument.Parse(result.Output ?? "{}");
            return doc.RootElement.GetProperty("loaded_tool_ids")
                .EnumerateArray().Select(e => e.GetString()!).ToArray();
        }

        CollectionAssert.Contains(await SearchAsync("task_comment"), "manage_tasks");
        CollectionAssert.Contains(await SearchAsync("crew"), "manage_agents");
        CollectionAssert.Contains(await SearchAsync("inbox"), "receive_messages");
        CollectionAssert.Contains(await SearchAsync("terminal_run"), "terminal_start");

        var roster = await SearchAsync("智能体名册 list agents");
        Assert.IsNotEmpty(roster);
        Assert.AreEqual("list_agents", roster[0]);
    }

    [TestMethod]
    public void SearchToolsTelemetryTracksZeroHitRepeatAndConversion()
    {
        SearchToolsTelemetry.ResetForTests();
        const string session = "telemetry-unit-test";

        var firstZero = SearchToolsTelemetry.RecordSearch(session, "search", "nonexistent_xyz", [], null);
        Assert.IsTrue(firstZero.IsZeroHit);
        Assert.IsFalse(firstZero.IsRepeat);

        var repeatZero = SearchToolsTelemetry.RecordSearch(session, "search", "nonexistent_xyz", [], null);
        Assert.IsTrue(repeatZero.IsZeroHit);
        Assert.IsTrue(repeatZero.IsRepeat);

        var hit = SearchToolsTelemetry.RecordSearch(session, "search", "kanban", ["manage_tasks", "task_list"], null);
        Assert.IsFalse(hit.IsZeroHit);
        Assert.AreEqual(2, hit.LoadedCount);
        Assert.AreEqual(0, hit.CalledCount);

        Assert.IsTrue(SearchToolsTelemetry.RecordToolCalled(session, "manage_tasks", null));
        Assert.IsFalse(SearchToolsTelemetry.RecordToolCalled(session, "manage_tasks", null));
        Assert.IsFalse(SearchToolsTelemetry.RecordToolCalled(session, "unrelated_tool", null));
    }

    [TestMethod]
    public void SituationalHintsAndMainLoopMicroContractsTrackCollaborationDomains()
    {
        var taskHint = MainAgentContext.Situational(Req("帮我看下任务看板"));
        StringAssert.Contains(taskHint, "task_list");
        StringAssert.Contains(taskHint, "manage_tasks");

        var todoHint = MainAgentContext.Situational(Req("整理一份拆解待办清单"));
        StringAssert.Contains(todoHint, "todo_write");

        var goalHint = MainAgentContext.Situational(Req("暂停当前目标并交接上下文"));
        StringAssert.Contains(goalHint, "goal_read");
        StringAssert.Contains(goalHint, "context_handoff");

        var pipeHint = MainAgentContext.Situational(Req("检查流水线事件订阅"));
        StringAssert.Contains(pipeHint, "manage_pipeline");

        var msgHint = MainAgentContext.Situational(Req("发一条飞书消息通知"));
        StringAssert.Contains(msgHint, "send_message");

        var neutral = MainAgentContext.Situational(Req("你好"));
        Assert.AreEqual(string.Empty, neutral);

        var boot = ToolLoopInstructionBuilder.BuildForMainAgent(new HashSet<string> { "search_tools" });
        Assert.DoesNotContain("task_update", boot);
        Assert.DoesNotContain("todo_write", boot);
        Assert.DoesNotContain("send_message", boot);
        Assert.DoesNotContain("spawn_sub_agent", boot);

        var expanded = ToolLoopInstructionBuilder.BuildForMainAgent(
            new HashSet<string> { "search_tools", "task_update", "todo_write", "send_message", "spawn_sub_agent" });
        StringAssert.Contains(expanded, "expected_version");
        StringAssert.Contains(expanded, "expected_revision");
        StringAssert.Contains(expanded, "intent=inform");
        StringAssert.Contains(expanded, "smart_*");
    }

    [TestMethod]
    public void MainAgentToolBriefsUsesThreeTierDisclosure()
    {
        var catalog = new (string Id, string? Purpose, string? Path)[]
        {
            ("search_tools", "列出或加载工具", "工具与技能/发现"),
            ("shell", "执行短命令", "终端/命令"),
            ("manage_tasks", "管理全局任务看板", "任务与工作流/任务看板"),
            ("todo_write", "替换待办", "任务与工作流/待办"),
            ("keyvault_list", "列出密钥条目", "运维与安全/凭据"),
        };

        var brief = MainAgentToolBriefs.Build(catalog, new HashSet<string> { "search_tools" });
        StringAssert.Contains(brief, "核心 search_tools 列出或加载工具、shell 执行短命令");
        StringAssert.Contains(brief, "常用 manage_tasks, todo_write");
        Assert.DoesNotContain("管理全局任务看板", brief);
        Assert.DoesNotContain("替换待办", brief);
        StringAssert.Contains(brief, "其他分类 运维与安全");
        Assert.DoesNotContain("keyvault_list", brief);
        StringAssert.Contains(brief, "names_only=true");
    }

    [TestMethod]
    public async Task SearchToolsNamesOnlyReturnsCompactNameArray()
    {
        var descriptors = new[]
        {
            new ToolDescriptor { ToolId = "manage_tasks", Name = "manage_tasks", Description = "看板 CRUD", ShortDescription = "管理全局任务看板", CatalogPath = "任务与工作流/任务看板", Category = ToolCategory.Orchestration },
            new ToolDescriptor { ToolId = "list_agents", Name = "list_agents", Description = "列出可通信智能体", ShortDescription = "列出智能体", CatalogPath = "消息/通讯录", Category = ToolCategory.Query },
        };

        var services = new ServiceCollection();
        services.AddSingleton<SearchToolsTool>();
        services.AddSingleton<IPuddingToolRegistry>(new FakeRegistry(descriptors));
        await using var provider = services.BuildServiceProvider();
        var tool = provider.GetRequiredService<SearchToolsTool>();
        var ctx = new ToolExecutionContext { WorkspaceId = "ws-test", AgentInstanceId = "agent-test", SessionId = "names-only-test" };

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-names-only",
            ArgumentsJson = """{"query":"*","namesOnly":true}""",
            Context = ctx,
        });
        using var doc = JsonDocument.Parse(result.Output ?? "{}");
        var names = doc.RootElement.GetProperty("names").EnumerateArray().Select(e => e.GetString()!).ToArray();
        CollectionAssert.AreEquivalent(new[] { "list_agents", "manage_tasks" }, names);
        Assert.AreEqual(0, doc.RootElement.GetProperty("catalog").EnumerateObject().Count());
    }

    private sealed class FakeRegistry(IReadOnlyList<ToolDescriptor> descriptors) : IPuddingToolRegistry
    {
        public IPuddingTool? GetTool(string toolId) => null;
        public IPuddingTool? GetTool(string toolId, ToolExecutionContext? context = null) => null;
        public ToolDescriptor? GetDescriptor(string toolId) =>
            descriptors.FirstOrDefault(d => d.ToolId.Equals(toolId, StringComparison.OrdinalIgnoreCase));
        public IReadOnlyList<ToolDescriptor> ListDescriptors() => descriptors;
        public IReadOnlyList<ToolDescriptor> ListAvailable(CapabilityPolicy? policy) => descriptors;
        public IReadOnlyList<ToolDescriptor> ListAvailable(CapabilityPolicy? policy, string? workspaceId = null) => descriptors;
        public IReadOnlyList<ToolDescriptor> ListAvailable(CapabilityPolicy? policy, ToolExecutionContext? context) => descriptors;
        public ToolExecutionResult Execute(string toolId, JsonElement args, ToolExecutionContext context) =>
            throw new NotSupportedException();
        public Task<ToolExecutionResult> ExecuteAsync(string toolId, JsonElement args, ToolExecutionContext context, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
