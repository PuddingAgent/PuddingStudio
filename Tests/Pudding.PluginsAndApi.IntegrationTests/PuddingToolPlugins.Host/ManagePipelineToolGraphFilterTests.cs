using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using PuddingCode.Pipelines;
using PuddingCode.Tools;
using PuddingPipelineDsl;
using PuddingRuntime.Services.Pipelines;

namespace PuddingToolPlugins.HostTests;

/// <summary>
/// manage_pipeline 的查询类动作与变更类动作共用同一个参数包，过去只取自己认识的那几个字段，
/// 其余静默丢弃：调用方传了 <c>graph_id</c> 当作过滤条件，拿到的却是整个工作区的数据，
/// 结果看起来完全合法（2026-12-12 用同一请求两次调用的返回体 sha256 逐字节相同证明）。
/// 这两条契约锁住修复：带 graph_id 只回该图，不带 graph_id 回全量。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingToolPlugins.Host")]
public sealed class ManagePipelineToolGraphFilterTests
{
    // 工具用 PipelineDslJson.Options 序列化（枚举写成字符串）；反序列化必须用同一套选项，
    // 否则会在 sourceKind / status 上报「值无法转换」。
    private static readonly JsonSerializerOptions s_json = PipelineDslJson.Options;

    [TestMethod]
    public async Task ListTriggers_HonoursGraphIdFilter()
    {
        var pipelines = TriggersReturning(Trigger("t-mine", "wf-mine"), Trigger("t-other", "wf-other"));

        var result = await InvokeAsync(pipelines.Object, """{"action":"list_triggers","graph_id":"wf-mine"}""");

        Assert.IsTrue(result.Success, result.Error);
        CollectionAssert.AreEqual(new[] { "t-mine" }, TriggerIds(result.Output));
    }

    [TestMethod]
    public async Task ListTriggers_WithoutGraphId_ReturnsAll()
    {
        var pipelines = TriggersReturning(Trigger("t-mine", "wf-mine"), Trigger("t-other", "wf-other"));

        var result = await InvokeAsync(pipelines.Object, """{"action":"list_triggers"}""");

        Assert.IsTrue(result.Success, result.Error);
        CollectionAssert.AreEqual(new[] { "t-mine", "t-other" }, TriggerIds(result.Output));
    }

    [TestMethod]
    public async Task ListRuns_HonoursGraphIdFilter()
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
            .ReturnsAsync(new TaskPipelineRunPage
            {
                Items = new TaskPipelineRunRecord[]
                {
                    Run("run-mine", "wf-mine"),
                    Run("run-other", "wf-other"),
                },
                Total = 2,
                Offset = 0,
                Limit = 50,
            });

        var result = await InvokeAsync(pipelines.Object, """{"action":"list_runs","graph_id":"wf-mine"}""");

        Assert.IsTrue(result.Success, result.Error);
        CollectionAssert.AreEqual(new[] { "run-mine" }, RunIds(result.Output));
    }

    private static Mock<ITaskPipelineService> TriggersReturning(params TaskPipelineTriggerRecord[] triggers)
    {
        var pipelines = new Mock<ITaskPipelineService>();
        pipelines
            .Setup(p => p.ListTriggersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(triggers);
        return pipelines;
    }

    private static Task<ToolExecutionResult> InvokeAsync(ITaskPipelineService pipelines, string argumentsJson)
        => new ManagePipelineTool(pipelines).ExecuteAsync(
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

    private static string[] TriggerIds(string output)
        => JsonSerializer.Deserialize<List<TaskPipelineTriggerRecord>>(output, s_json)!
            .Select(t => t.TriggerId)
            .ToArray();

    private static string[] RunIds(string output)
        => JsonSerializer.Deserialize<List<TaskPipelineRunRecord>>(output, s_json)!
            .Select(r => r.RunId)
            .ToArray();

    private static TaskPipelineTriggerRecord Trigger(string triggerId, string graphId) => new()
    {
        TriggerId = triggerId,
        WorkspaceId = "ws-1",
        GraphId = graphId,
        EventType = "task.created",
        UpdatedAtUtc = DateTimeOffset.UnixEpoch,
    };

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
