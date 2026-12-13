using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Services;

[TestClass]
public sealed class MainAgentToolBriefsTests
{
    private static LlmToolDefinition Definition<T, TArgs>()
    {
        var descriptor = ToolDescriptorFactory.Create<T, TArgs>();
        return new()
        {
            Name = descriptor.ToolId, Description = descriptor.Description,
            Parameters = descriptor.Parameters, SubAgentExposure = descriptor.SubAgentExposure
        };
    }

    private static LlmToolDefinition[] Catalog() =>
    [
        Definition<AgentSkillTool, AgentSkillArgs>(), Definition<GoalReadTool, GoalReadArgs>(),
        Definition<HostShellTool, HostShellToolArgs>(), Definition<ListDirectoryTool, ListDirectoryArgs>(),
        Definition<FileReadTool, FileReadArgs>(), Definition<FileWriteTool, FileWriteArgs>(),
        Definition<FileSearchTool, FileSearchArgs>(), Definition<FilePatchTool, FilePatchArgs>(),
        Definition<SearchGrepTool, SearchGrepArgs>(), Definition<MemoryLibraryTool, SearchMemoryArgs>(),
        Definition<SearchToolsTool, SearchToolsArgs>(), Definition<SmartPlanTool, SmartPlanArgs>(),
        Definition<SubAgentTool, SubAgentToolArgs>(), Definition<ManageTasksTool, ManageTasksArgs>(),
        Definition<ListAgentsTool, ListAgentsArgs>(), Definition<TerminalStartTool, TerminalStartArgs>(),
        Definition<TerminalReadTool, TerminalReadArgs>(), Definition<TerminalWaitTool, TerminalWaitArgs>()
    ];

    [TestMethod]
    public void BriefsChangeOnlyDescriptionsAndRetainConstraints()
    {
        var catalog = Catalog();
        foreach (var original in catalog)
        {
            var brief = MainAgentToolBriefs.Project(original);
            Assert.AreNotSame(original, brief, original.Name);
            Assert.AreEqual(original.Name, brief.Name);
            Assert.AreEqual(original.SubAgentExposure, brief.SubAgentExposure);
            Assert.AreSame(original.Parameters.Required, brief.Parameters.Required);
            CollectionAssert.AreEqual(original.Parameters.Properties.Select(p => (p.Name, p.Type)).ToArray(),
                brief.Parameters.Properties.Select(p => (p.Name, p.Type)).ToArray());
            Assert.IsTrue(JsonSerializer.SerializeToUtf8Bytes(brief).Length < JsonSerializer.SerializeToUtf8Bytes(original).Length, original.Name);
            Assert.AreSame(brief, MainAgentToolBriefs.Project(brief));
        }
        var wire = catalog.Select(MainAgentToolBriefs.Project).ToDictionary(t => t.Name);
        string Hint(string tool, string key) => wire[tool].Parameters.Properties.Single(p => p.Name == key).Description;
        StringAssert.Contains(Hint("file_patch", "operations"), "old_text");
        StringAssert.Contains(Hint("file_patch", "dry_run"), "默认写入");
        StringAssert.Contains(Hint("file_write", "reason"), "必填");
        StringAssert.Contains(Hint("agent_skill", "action"), "guidance");
        StringAssert.Contains(Hint("shell", "shell"), "wsl");
        StringAssert.Contains(Hint("search_tools", "query"), "原样");
        StringAssert.Contains(wire["manage_tasks"].Description, "不可逆");
        StringAssert.Contains(Hint("spawn_sub_agent", "tasks"), "task_id");
    }

    [TestMethod]
    public void BootPromotionAndBudgetUseSameBriefsWithoutChangingRegistryOrSubAgents()
    {
        var catalog = Catalog();
        var original = JsonSerializer.Serialize(catalog);
        var manifest = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, mainAgent: true);
        var visible = manifest.VisibleTools.ToList();
        Assert.AreEqual(11, visible.Count);
        var prefix = JsonSerializer.Serialize(visible);
        var ids = new HashSet<string> { "manage_tasks", "smart_plan", "spawn_sub_agent" };
        var promotion = AgentExecutionService.PromoteLoadedToolsForNextRound(manifest, ids, visible);
        Assert.AreEqual(14, visible.Count);
        Assert.AreEqual(prefix, JsonSerializer.Serialize(visible.Take(11)));
        var frozen = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, ids,
            visible.Select(d => d.Name).ToList(), new ToolExposurePlanner.ToolExposureBudget(14), mainAgent: true);
        Assert.AreEqual(JsonSerializer.Serialize(visible), JsonSerializer.Serialize(frozen.VisibleTools));
        Assert.AreEqual(frozen.ExposurePlan.VisibleToolBytes, promotion.Plan.VisibleToolBytes);
        var full = ToolExposurePlanner.CreatePlan(catalog, null, null);
        foreach (var tool in full.VisibleTools)
            Assert.AreSame(catalog.Single(d => d.Name == tool.Name), tool);
        Assert.AreEqual(original, JsonSerializer.Serialize(catalog));
    }

    [TestMethod]
    public void CustomDescriptionsRawSchemasAndContractChangesArePreservedVerbatim()
    {
        var shell = Definition<HostShellTool, HostShellToolArgs>();
        var schema = shell.Parameters;
        foreach (var custom in new[]
        {
            shell with { Description = "Local policy" },
            shell with { Parameters = schema with { RawJsonSchema = JsonSerializer.SerializeToElement(new { additionalProperties = false }) } },
            shell with { Parameters = schema with { Required = ["command", "reason"] } },
            shell with { Parameters = schema with { Properties = [.. schema.Properties, new ToolParameter("extra", "string", "local")] } }
        })
            Assert.AreSame(custom, MainAgentToolBriefs.Project(custom));
    }
}
