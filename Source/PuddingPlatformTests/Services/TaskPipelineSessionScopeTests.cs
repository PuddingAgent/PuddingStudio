using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Pipelines;
using PuddingPlatform.Services.Pipelines;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    [TestMethod]
    public async Task ListRuns_FiltersConversationBeforeLimitingAndKeepsTaskScope()
    {
        var service = new SqliteTaskPipelineService(
            _dbFactory!, new WorkspaceIsolationManager(), new ScriptedPipelineNodeRunner(),
            NullLogger<SqliteTaskPipelineService>.Instance, workspaceRootResolver: _ => _tempDir);
        await service.SeedIssueToCommitTemplateAsync("studio");
        Task<TaskPipelineRunRecord> Start(string session, string task) =>
            service.StartRunAsync(new StartPipelineRunRequest
            {
                WorkspaceId = "studio", GraphId = "template-issue-to-commit",
                RootSessionId = session, TaskId = task, Title = "Chat"
            });
        var first = await Start("chat-a", "task-a");
        await Start("chat-b", "task-b");
        Assert.AreEqual(first.RunId, (await service.ListRunsAsync("studio", limit: 1, rootSessionId: "chat-a")).Single().RunId);
        Assert.AreEqual(0, (await service.ListRunsAsync("studio", "task-b", rootSessionId: "chat-a")).Count);
        Assert.AreEqual(0, (await service.ListRunsAsync("other", rootSessionId: "chat-a")).Count);
        Assert.AreEqual(2, (await service.ListRunsAsync("studio")).Count);
    }
}
