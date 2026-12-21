using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Pipelines;
using PuddingPlatform.Services.Pipelines;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services;

/// <summary>
/// 运行列表分页契约：limit/offset 翻页、total 与分页同口径、HasMore 精确表示「还有更早的运行」。
/// </summary>
public sealed partial class TaskPipelineServiceTests
{
    private SqliteTaskPipelineService NewService() => new(
        _dbFactory!, new WorkspaceIsolationManager(), new ScriptedPipelineNodeRunner(),
        NullLogger<SqliteTaskPipelineService>.Instance, workspaceRootResolver: _ => _tempDir);

    private static StartPipelineRunRequest StartRequest(string workspace, string? taskId, string session, string title) => new()
    {
        WorkspaceId = workspace,
        GraphId = "template-issue-to-commit",
        TaskId = taskId,
        RootSessionId = session,
        Title = title,
    };

    [TestMethod]
    public async Task ListRunsPage_PagesThroughAllRunsWithTotalAndHasMore()
    {
        var service = NewService();
        await service.SeedIssueToCommitTemplateAsync("studio");
        for (var i = 0; i < 5; i++)
            await service.StartRunAsync(StartRequest("studio", null, "chat-a", $"Run {i}"));

        var first = await service.ListRunsPageAsync("studio", limit: 2, offset: 0);
        Assert.AreEqual(5, first.Total);
        Assert.AreEqual(2, first.Items.Count);
        Assert.AreEqual(0, first.Offset);
        Assert.AreEqual(2, first.Limit);
        Assert.IsTrue(first.HasMore);

        var second = await service.ListRunsPageAsync("studio", limit: 2, offset: 2);
        var last = await service.ListRunsPageAsync("studio", limit: 2, offset: 4);
        Assert.AreEqual(2, second.Items.Count);
        Assert.IsTrue(second.HasMore);
        Assert.AreEqual(1, last.Items.Count);
        Assert.IsFalse(last.HasMore);
        Assert.AreEqual(5, last.Total);

        var seen = first.Items.Concat(second.Items).Concat(last.Items).Select(r => r.RunId).ToList();
        Assert.AreEqual(5, seen.Distinct().Count(), "同刻写入的运行翻页时不得重复或漏行");

        var beyond = await service.ListRunsPageAsync("studio", limit: 2, offset: 99);
        Assert.AreEqual(0, beyond.Items.Count);
        Assert.AreEqual(5, beyond.Total);
        Assert.IsFalse(beyond.HasMore, "越过末尾仍应报出真实总数");
    }

    [TestMethod]
    public async Task ListRunsPage_TotalHonoursTaskAndSessionFilters()
    {
        var service = NewService();
        await service.SeedIssueToCommitTemplateAsync("studio");
        var first = await service.StartRunAsync(StartRequest("studio", "task-a", "chat-a", "a1"));
        await service.CancelRunAsync(first.RunId);
        await service.StartRunAsync(StartRequest("studio", "task-b", "chat-a", "b1"));
        await service.StartRunAsync(StartRequest("studio", "task-a", "chat-b", "a2"));

        var page = await service.ListRunsPageAsync("studio", taskId: "task-a", limit: 1, offset: 0, rootSessionId: "chat-a");

        Assert.AreEqual(1, page.Total, "total 必须与分页共用 task/session 过滤条件");
        Assert.AreEqual(1, page.Items.Count);
        Assert.IsFalse(page.HasMore);
    }

    [TestMethod]
    public async Task ListRunsPage_ClampsLimitAndOffset()
    {
        var service = NewService();
        await service.SeedIssueToCommitTemplateAsync("studio");
        await service.StartRunAsync(StartRequest("studio", null, "chat-a", "only"));

        var page = await service.ListRunsPageAsync("studio", limit: 0, offset: -5);

        Assert.AreEqual(1, page.Limit);
        Assert.AreEqual(0, page.Offset);
        Assert.AreEqual(1, page.Items.Count);
    }

    [TestMethod]
    public async Task ListRuns_DelegatesToFirstPage()
    {
        var service = NewService();
        await service.SeedIssueToCommitTemplateAsync("studio");
        await service.StartRunAsync(StartRequest("studio", null, "chat-a", "one"));
        await service.StartRunAsync(StartRequest("studio", null, "chat-a", "two"));

        var page = await service.ListRunsPageAsync("studio", limit: 1);
        var list = await service.ListRunsAsync("studio", limit: 1);

        CollectionAssert.AreEqual(
            page.Items.Select(r => r.RunId).ToList(),
            list.Select(r => r.RunId).ToList());
    }
}
