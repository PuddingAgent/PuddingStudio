using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using PuddingCode.Pipelines;
using PuddingCode.Tools;
using PuddingRuntime.Services.Pipelines;

namespace PuddingToolPlugins.HostTests;

/// <summary>
/// <c>list_runs</c> 回完整运行记录（内嵌 definition / nodes / edgeDecisions），2026-12-13 实测
/// 11 条即 766,876 字符、均 69,716 chars/run，满载 50 条约 350 万字符 —— 单次调用足以压垮上下文。
/// <c>list_runs_summary</c> 只回标量字段，并把「是否触到上限」显式交给调用方：
/// 服务侧 <c>ListRunsAsync</c> 只有 <c>limit</c>、没有游标也没有总数，这是唯一可得的截断信号。
/// </summary>
[TestClass]
public sealed class ManagePipelineToolRunSummaryTests
{
    [TestMethod]
    public async Task Summary_OmitsHeavyPayload()
    {
        var result = await InvokeAsync(RunsReturning(Run("run-1", "wf-a")), """{"action":"list_runs_summary"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        var item = doc.RootElement.GetProperty("items")[0];

        Assert.AreEqual("run-1", item.GetProperty("runId").GetString());
        Assert.AreEqual(0, item.GetProperty("nodeCount").GetInt32());
        Assert.IsFalse(item.TryGetProperty("definition", out _), "摘要不应内嵌 definition");
        Assert.IsFalse(item.TryGetProperty("nodes", out _), "摘要不应内嵌 nodes");
        Assert.IsFalse(item.TryGetProperty("edgeDecisions", out _), "摘要不应内嵌 edgeDecisions");
    }

    [TestMethod]
    public async Task Summary_ReportsTruncatedWhenServiceReturnsFullLimit()
    {
        var result = await InvokeAsync(
            RunsReturning(Run("run-1", "wf-a"), Run("run-2", "wf-a")),
            """{"action":"list_runs_summary","limit":2}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);

        Assert.AreEqual(2, doc.RootElement.GetProperty("limit").GetInt32());
        Assert.AreEqual(2, doc.RootElement.GetProperty("returned").GetInt32());
        Assert.IsTrue(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task Summary_NotTruncatedBelowLimit()
    {
        var result = await InvokeAsync(
            RunsReturning(Run("run-1", "wf-a"), Run("run-2", "wf-a")),
            """{"action":"list_runs_summary","limit":5}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);

        Assert.AreEqual(2, doc.RootElement.GetProperty("returned").GetInt32());
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    /// <summary>
    /// 截断判断必须用**过滤前**的条数：服务已经按 limit 截到 2 条，过滤再筛掉 1 条，
    /// 若用过滤后的 1 条判断就会把「更早的运行已不可达」误报成未截断。
    /// </summary>
    [TestMethod]
    public async Task Summary_TruncationUsesPreFilterCount()
    {
        var result = await InvokeAsync(
            RunsReturning(Run("run-1", "wf-a"), Run("run-2", "wf-b")),
            """{"action":"list_runs_summary","limit":2,"graph_id":"wf-a"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);

        Assert.AreEqual(2, doc.RootElement.GetProperty("scanned").GetInt32());
        Assert.AreEqual(1, doc.RootElement.GetProperty("returned").GetInt32());
        Assert.IsTrue(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task Summary_HonoursGraphIdFilter()
    {
        var result = await InvokeAsync(
            RunsReturning(Run("run-1", "wf-a"), Run("run-2", "wf-b")),
            """{"action":"list_runs_summary","graph_id":"wf-a"}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);

        Assert.AreEqual(1, doc.RootElement.GetProperty("returned").GetInt32());
        Assert.AreEqual("run-1", doc.RootElement.GetProperty("items")[0].GetProperty("runId").GetString());
    }

    /// <summary>
    /// action 的 DescriptionAttribute 就是模型看到的工具说明。2026-12-15 实测：加进 switch 的
    /// <c>list_runs_summary</c> 当时漏写进这份枚举（limit 参数的说明反而引用了它），模型因此从
    /// schema 里看不到这个动作。本测试守住「有分支 ⇒ 有声明」。
    /// </summary>
    [TestMethod]
    public void ActionDescription_AdvertisesListRunsSummary()
    {
        var property = typeof(ManagePipelineArgs).GetProperty(nameof(ManagePipelineArgs.Action))!;
        var attribute = (System.ComponentModel.DescriptionAttribute)property
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)[0];

        var listed = attribute.Description.Split('：')[1]
            .Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        CollectionAssert.Contains(listed, "list_runs_summary");
        CollectionAssert.Contains(listed, "list_runs");
    }
    private static Mock<ITaskPipelineService> RunsReturning(params TaskPipelineRunRecord[] runs)
    {
        var pipelines = new Mock<ITaskPipelineService>();
        pipelines
            .Setup(p => p.ListRunsAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(runs);
        return pipelines;
    }

    private static Task<ToolExecutionResult> InvokeAsync(Mock<ITaskPipelineService> pipelines, string argumentsJson)
        => new ManagePipelineTool(pipelines.Object).ExecuteAsync(
            new ToolExecutionRequest
            {
                ToolCallId = "call-1",
                ArgumentsJson = argumentsJson,
                Context = new ToolExecutionContext
                {
                    WorkspaceId = "ws-1",
                    SessionId = "session-1",
                    AgentInstanceId = "agent-1",
                },
            },
            CancellationToken.None);

    private static TaskPipelineRunRecord Run(string runId, string graphId) => new()
    {
        RunId = runId,
        GraphId = graphId,
        RevisionId = "rev-1",
        WorkspaceId = "ws-1",
        CreatedAtUtc = DateTimeOffset.UnixEpoch,
        UpdatedAtUtc = DateTimeOffset.UnixEpoch,
    };
}
