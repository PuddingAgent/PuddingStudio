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
/// <c>list_runs_summary</c> 只回标量字段，并把分页事实交给调用方：
/// <c>total</c> 是同过滤条件的总条数，<c>truncated</c> 严格等于「本页之后还有更早的运行」。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingToolPlugins.Host")]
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
    public async Task Summary_ReportsMoreWhenTotalExceedsPage()
    {
        var result = await InvokeAsync(
            RunsReturning(total: 3, Run("run-1", "wf-a"), Run("run-2", "wf-a")),
            """{"action":"list_runs_summary","limit":2}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);

        Assert.AreEqual(2, doc.RootElement.GetProperty("limit").GetInt32());
        Assert.AreEqual(0, doc.RootElement.GetProperty("offset").GetInt32());
        Assert.AreEqual(3, doc.RootElement.GetProperty("total").GetInt32());
        Assert.AreEqual(2, doc.RootElement.GetProperty("returned").GetInt32());
        Assert.IsTrue(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    /// <summary>
    /// 到底了的判据是 <c>offset + scanned == total</c>：恰好落在最后一页时即使
    /// 返回条数等于 limit 也不能报 truncated（旧实现靠「条数 == 上限」猜，会误报）。
    /// </summary>
    [TestMethod]
    public async Task Summary_LastPageIsNotTruncated()
    {
        var result = await InvokeAsync(
            RunsReturning(total: 3, Run("run-2", "wf-a"), Run("run-3", "wf-a")),
            """{"action":"list_runs_summary","limit":2,"offset":1}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);

        Assert.AreEqual(1, doc.RootElement.GetProperty("offset").GetInt32());
        Assert.AreEqual(3, doc.RootElement.GetProperty("total").GetInt32());
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task Summary_ForwardsLimitAndOffsetToService()
    {
        var pipelines = new Mock<ITaskPipelineService>();
        int capturedLimit = -1, capturedOffset = -1;
        pipelines
            .Setup(p => p.ListRunsPageAsync(
                "ws-1", null, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), null))
            .Callback<string, string?, int, int, CancellationToken, string?>((_, _, limit, offset, _, _) =>
            {
                capturedLimit = limit;
                capturedOffset = offset;
            })
            .ReturnsAsync(new TaskPipelineRunPage { Items = [], Total = 0, Offset = 4, Limit = 10 });

        var result = await InvokeAsync(pipelines, """{"action":"list_runs_summary","limit":10,"offset":4}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(10, capturedLimit);
        Assert.AreEqual(4, capturedOffset);
    }

    [TestMethod]
    public async Task ListRuns_ForwardsLimitAndOffsetToService()
    {
        var pipelines = new Mock<ITaskPipelineService>();
        pipelines
            .Setup(p => p.ListRunsPageAsync(
                "ws-1", null, 7, 3, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new TaskPipelineRunPage
            {
                Items = [Run("run-4", "wf-a")], Total = 9, Offset = 3, Limit = 7,
            });

        var result = await InvokeAsync(pipelines, """{"action":"list_runs","limit":7,"offset":3}""");

        Assert.IsTrue(result.Success, result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreEqual("run-4", doc.RootElement[0].GetProperty("runId").GetString());
        pipelines.Verify(p => p.ListRunsPageAsync(
            "ws-1", null, 7, 3, It.IsAny<CancellationToken>(), null), Times.Once);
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
            RunsReturning(total: 3, Run("run-1", "wf-a"), Run("run-2", "wf-b")),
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
        => RunsReturning(runs.Length, runs);

    private static Mock<ITaskPipelineService> RunsReturning(int total, params TaskPipelineRunRecord[] runs)
    {
        var pipelines = new Mock<ITaskPipelineService>();
        pipelines
            .Setup(p => p.ListRunsPageAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>()))
            .ReturnsAsync((string _, string? _, int limit, int offset, CancellationToken _, string? _) =>
                new TaskPipelineRunPage { Items = runs, Total = total, Offset = offset, Limit = limit });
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
