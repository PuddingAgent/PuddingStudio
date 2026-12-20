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
[TestCategory("Component.PuddingRuntime")]
public sealed class MainAgentToolBriefsTests
{
    private static LlmToolDefinition Definition<T, TArgs>()
    {
        var descriptor = ToolDescriptorFactory.Create<T, TArgs>();
        return new()
        {
            Name = descriptor.ToolId, Description = descriptor.Description, ShortDescription = descriptor.ShortDescription, CatalogPath = descriptor.CatalogPath,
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
    public void BuiltInsDeclareShortPurposeAndCategoryWithoutChangingWireDefinitions()
    {
        var tools = typeof(SearchToolsTool).Assembly.GetTypes()
            .Select(t => Attribute.GetCustomAttribute(t, typeof(ToolAttribute))).OfType<ToolAttribute>().ToArray();
        Assert.IsNotEmpty(tools);
        foreach (var tool in tools)
        {
            Assert.IsTrue(tool.ShortDescription is { Length: > 0 and <= 12 }, tool.Id);
            Assert.IsTrue(tool.CatalogPath?.Split('/') is { Length: >= 2 } parts &&
                parts.All(p => !string.IsNullOrWhiteSpace(p)), tool.Id);
        }
        foreach (var tool in Catalog())
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(tool.ShortDescription), tool.Name);
            Assert.IsFalse(string.IsNullOrWhiteSpace(tool.CatalogPath), tool.Name);
            Assert.AreEqual(JsonSerializer.Serialize(tool with { ShortDescription = null, CatalogPath = null }),
                JsonSerializer.Serialize(tool));
        }
    }

    [TestMethod]
    public void ColdStartOnlyExposesDiscoveryAndPromotionPreservesFullOriginalContracts()
    {
        var catalog = Catalog();
        var first = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, null, mainAgent: true);
        var visible = first.VisibleTools.ToList();
        CollectionAssert.AreEqual(new[] { "search_tools" }, visible.Select(t => t.Name).ToArray());
        var ids = new HashSet<string> { "file_patch", "smart_plan", "spawn_sub_agent" };
        var promotion = AgentExecutionService.PromoteLoadedToolsForNextRound(first, ids, visible);
        Assert.HasCount(4, visible);
        foreach (var tool in visible)
            Assert.AreSame(catalog.Single(d => d.Name == tool.Name), tool);
        var warm = AgentExecutionService.BuildFrozenToolManifestCore(catalog, null, ids,
            visible.Select(d => d.Name).ToList(), new ToolExposurePlanner.ToolExposureBudget(14), mainAgent: true);
        Assert.AreEqual(JsonSerializer.Serialize(visible), JsonSerializer.Serialize(warm.VisibleTools));
        Assert.AreEqual(warm.ExposurePlan.VisibleToolBytes, promotion.Plan.VisibleToolBytes);
        foreach (var tool in ToolExposurePlanner.CreatePlan(catalog).VisibleTools)
            Assert.AreSame(catalog.Single(d => d.Name == tool.Name), tool);
    }

    [TestMethod]
    public void LoadingGitStatusDoesNotAlsoLoadHistoryOrDiff()
    {
        var tools = new[] { "search_tools", "git_status", "git_log", "git_diff", "git_push" }
            .Select(id => new LlmToolDefinition { Name = id, Description = id, Parameters = new([], []) }).ToArray();
        var next = ToolExposurePlanner.CreatePlan(tools, new HashSet<string> { "git_status" }, mainAgent: true);
        CollectionAssert.AreEquivalent(new[] { "search_tools", "git_status" }, next.VisibleTools.Select(t => t.Name).ToArray());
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
        {
            var plan = ToolExposurePlanner.CreatePlan([Definition<SearchToolsTool, SearchToolsArgs>(), custom],
                new HashSet<string> { "shell" }, mainAgent: true);
            Assert.AreSame(custom, plan.VisibleTools.Single(t => t.Name == "shell"));
        }
    }
}
