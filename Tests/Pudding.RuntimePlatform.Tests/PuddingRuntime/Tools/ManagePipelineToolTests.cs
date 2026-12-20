using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingRuntime.Services.Pipelines;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public class ManagePipelineToolTests
{
    private static ToolExecutionRequest Request(string json, bool enabled = true) => new()
    {
        ToolCallId = "call",
        ArgumentsJson = json,
        Context = new ToolExecutionContext
        {
            WorkspaceId = "w", SessionId = "s", AgentInstanceId = "agent",
            CapabilityPolicy = new CapabilityPolicy
            {
                AllowedToolNames = enabled ? ["search_tools", "manage_pipeline"] : ["search_tools"],
            }
        }
    };

    [TestMethod]
    [DataRow("workflow", true)]
    [DataRow("工作流", true)]
    [DataRow("pipeline", true)]
    [DataRow("manage_pipeline", true)]
    [DataRow("workflow", false)]
    public async Task DiscoverableOnlyWhenSelected(string query, bool enabled)
    {
        var services = new ServiceCollection();
        services.AddSingleton<SearchToolsTool>();
        services.AddSingleton<IPuddingToolRegistry>(sp => new PuddingToolRegistry(
            [sp.GetRequiredService<SearchToolsTool>(), new ManagePipelineTool(Mock.Of<ITaskPipelineService>())]));
        await using var provider = services.BuildServiceProvider();
        var result = await provider.GetRequiredService<SearchToolsTool>()
            .ExecuteAsync(Request(JsonSerializer.Serialize(new { query }), enabled));
        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output!);
        var ids = doc.RootElement.GetProperty("loaded_tool_ids").Deserialize<string[]>();
        CollectionAssert.AreEqual(enabled ? new[] { "manage_pipeline" } : Array.Empty<string>(), ids);
    }

    [TestMethod]
    public async Task ListsCurrentWorkspaceAndStartsInCurrentSession()
    {
        var service = new Mock<ITaskPipelineService>(MockBehavior.Strict);
        service.Setup(x => x.ListDefinitionsAsync("w", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        service.Setup(x => x.StartRunAsync(It.Is<StartPipelineRunRequest>(
            r => r.GraphId == "g" && r.WorkspaceId == "w" && r.RootSessionId == "s" && r.Actor == "agent:agent"),
            It.IsAny<CancellationToken>())).ReturnsAsync(Run("w"));
        var tool = new ManagePipelineTool(service.Object);
        var list = await tool.ExecuteAsync(Request("""{"action":"list_definitions"}"""));
        Assert.IsTrue(list.Success, list.Error);
        var start = await tool.ExecuteAsync(Request("""{"action":"start_run","graph_id":"g"}"""));
        Assert.IsTrue(start.Success, start.Error);
        service.VerifyAll();
    }

    [TestMethod]
    [DataRow("inspect_run")]
    [DataRow("cancel")]
    [DataRow("step_run")]
    [DataRow("approve_node")]
    public async Task ForeignRunIsNeitherReadBackNorChanged(string action)
    {
        var service = new Mock<ITaskPipelineService>(MockBehavior.Strict);
        service.Setup(x => x.GetRunAsync("r", It.IsAny<CancellationToken>())).ReturnsAsync(Run("other"));
        var result = await new ManagePipelineTool(service.Object).ExecuteAsync(
            Request(JsonSerializer.Serialize(new { action, run_id = "r", node_id = "n" })));
        Assert.IsFalse(result.Success);
        Assert.IsTrue(result.Error?.Contains("当前工作区") == true, result.Error);
        service.VerifyAll();
        service.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ChildAgentCannotOperateParentWorkflow()
    {
        var service = new Mock<ITaskPipelineService>(MockBehavior.Strict);
        var request = Request("""{"action":"list_definitions"}""");
        var result = await new ManagePipelineTool(service.Object).ExecuteAsync(request with
        {
            Context = request.Context with { DelegationDepth = 1 },
        });
        Assert.IsFalse(result.Success);
        service.VerifyNoOtherCalls();
    }

    private static TaskPipelineRunRecord Run(string workspace) => new()
    {
        RunId = "r", GraphId = "g", RevisionId = "rev", WorkspaceId = workspace,
    };
}
