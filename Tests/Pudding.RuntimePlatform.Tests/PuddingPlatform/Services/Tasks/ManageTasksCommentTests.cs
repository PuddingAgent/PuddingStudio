using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass]
public sealed class ManageTasksCommentTests : ManageTasksToolTestBase
{
    protected override string WorkspaceId => "ws-1";
    private const string Id = "abcdef01000000000000000000000471";
    private const string Attempt = "attempt";

    private ToolExecutionContext Bound() => Context() with
    {
        ActiveTask = new()
        {
            WorkspaceId = WorkspaceId, AgentId = AgentId, TaskId = Id, AssignmentId = Attempt,
            Origin = "task.manual", Priority = "p2", ExecutionWindow = "inherit"
        },
        ExecutionIdentity = new()
        {
            Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = SessionId, RunId = "run",
            TraceId = null, TaskBoardRestricted = true, TaskBoardUserId = "writer"
        }
    };

    private async Task SeedAsync(bool assigned = true)
    {
        await using var db = Factory.CreateDbContext();
        db.WorkspaceTasks.Add(new()
        {
            TaskId = Id, TaskNumber = 471, WorkspaceId = WorkspaceId, Title = "review",
            Status = assigned ? WorkspaceTaskStatus.InProgress : WorkspaceTaskStatus.Ready,
            ActiveAssignmentId = assigned ? Attempt : null
        });
        if (assigned)
            db.TaskAssignmentAttempts.Add(new()
            {
                TaskId = Id, AttemptId = Attempt, WorkspaceId = WorkspaceId, AgentId = AgentId,
                Status = AssignmentAttemptStatus.InProgress
            });
        await db.SaveChangesAsync();
    }

    private Task<ToolExecutionResult> CallAsync(ToolExecutionContext context, string id = Id,
        string action = "comment", bool deliverable = true, ManageTasksTool? tool = null) =>
        (tool ?? Manage).ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = Guid.NewGuid().ToString("N"), Context = context,
            ArgumentsJson = JsonSerializer.Serialize(new { action, task_id = id, content = "evidence", deliverable })
        });

    private static string Error(ToolExecutionResult result)
    {
        Assert.IsFalse(result.Success, result.Output);
        return JsonDocument.Parse(result.Error!).RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    [TestMethod]
    public async Task ClaimedTurn_CanPostToItsOwnCardOnly_AndDoesNotAcquireBoardAccess()
    {
        await SeedAsync();
        var context = Bound();
        var plain = await CallAsync(context, deliverable: false);
        Assert.IsTrue(plain.Success, plain.Error);
        var delivery = await CallAsync(context, "#471");
        Assert.IsTrue(delivery.Success, delivery.Error);
        Assert.AreEqual("Forbidden", Error(await CallAsync(context, action: "update")));
        Assert.AreEqual("Forbidden", Error(await CallAsync(context, action: "comments")));
        var posts = (await new TaskDiscussionService(Factory).ReadAsync(WorkspaceId, Id, null, default)).Items;
        Assert.HasCount(2, posts);
        Assert.IsFalse(posts[0].Deliverable);
        Assert.IsTrue(posts[1].Deliverable);
        Assert.AreEqual(AgentId, posts[1].AuthorId);
        Assert.AreEqual(posts[1].CommentId, JsonDocument.Parse(delivery.Output!).RootElement.GetProperty("comment_id").GetString());
    }

    [TestMethod]
    public async Task ScopedWrite_RejectsStaleAttemptWrongTaskAndInvalidIdentity()
    {
        await SeedAsync();
        var c = Bound();
        var active = c.ActiveTask!;
        var identity = c.ExecutionIdentity!;
        foreach (var invalid in new[]
        {
            c with { ActiveTask = active with { WorkspaceId = "other" } },
            c with { ActiveTask = active with { AgentId = "other" } },
            c with { ActiveTask = active with { AssignmentId = "" } },
            c with { ActiveTask = null },
            c with { ExecutionIdentity = identity with { Kind = RuntimeExecutionKind.SubAgent } },
            c with { ExecutionIdentity = identity with { TaskBoardUserId = "reader" } },
            c with { PermissionEvidence = new("call", "denied") }
        })
            Assert.AreEqual("capability.missing", Error(await CallAsync(invalid)));
        Assert.AreEqual("task.not_found", Error(await CallAsync(c, new string('a', 32))));
        Assert.AreEqual("task.not_found", Error(await CallAsync(c with { ActiveTask = active with { AssignmentId = "old" } })));
        await using var db = Factory.CreateDbContext();
        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleasedAtUtc, DateTimeOffset.UtcNow));
        Assert.AreEqual("task.not_found", Error(await CallAsync(c)));
        Assert.IsFalse(await db.TaskComments.AnyAsync());
    }

    [TestMethod]
    public async Task ScopedDelivery_RequiresClaimAndCannotReplaceEvidenceDuringVerification()
    {
        await SeedAsync();
        await using var db = Factory.CreateDbContext();
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Assigned));
        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AssignmentAttemptStatus.Assigned));
        Assert.AreEqual("task.not_found", Error(await CallAsync(Bound())));
        var progress = await CallAsync(Bound(), deliverable: false);
        Assert.IsTrue(progress.Success, progress.Error);
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.InProgress)
            .SetProperty(t => t.CurrentGateRunId, "gate"));
        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AssignmentAttemptStatus.InProgress));
        Assert.AreEqual("task.state_conflict", Error(await CallAsync(Bound())));
        Assert.AreEqual(1, await db.TaskComments.CountAsync());
        Assert.IsFalse(await db.TaskPostDetails.AnyAsync(d => d.Deliverable));
    }

    [TestMethod]
    public async Task RegisteredPeer_WithoutBoardGrant_RechecksAccessOnEveryComment()
    {
        await SeedAsync(assigned: false);
        var grants = new Mock<IAgentManagementGrantChecker>();
        grants.Setup(g => g.ReadCallerAsync(WorkspaceId, AgentId, default))
            .ReturnsAsync(new AgentInstanceManifest { WorkspaceId = WorkspaceId, AgentInstanceId = AgentId, Capabilities = new() });
        var tool = new ManageTasksTool(new WorkspaceTaskAdminService(Factory), Options.Create(new WorkspaceTaskFeatureOptions()),
            NullLogger<ManageTasksTool>.Instance, grants.Object, new TaskDiscussionService(Factory));
        await using var db = Factory.CreateDbContext();
        async Task GrantAsync(bool granted)
        {
            db.TaskPeerAccessEvents.Add(new() { WorkspaceId = WorkspaceId, TaskId = Id, AgentId = AgentId,
                ManagerId = "manager", Granted = granted, CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        Assert.AreEqual("task.not_found", Error(await CallAsync(Context(), tool: tool)));
        await GrantAsync(true);
        var result = await CallAsync(Context(), "#471", tool: tool);
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("Forbidden", Error(await CallAsync(Context(), action: "update", tool: tool)));
        await GrantAsync(false);
        Assert.AreEqual("task.not_found", Error(await CallAsync(Context(), tool: tool)));
        Assert.AreEqual(1, await db.TaskPostDetails.CountAsync(d => d.Deliverable));
    }

    [TestMethod]
    public async Task Manager_CanPostWithoutAssignmentOrPeerRegistration()
    {
        await SeedAsync(assigned: false);
        var identity = Bound().ExecutionIdentity! with { TaskBoardRestricted = false };
        var context = Context() with { ExecutionIdentity = identity };
        var result = await CallAsync(context);
        Assert.IsTrue(result.Success, result.Error);
        Assert.IsTrue(JsonDocument.Parse(result.Output!).RootElement.GetProperty("deliverable").GetBoolean());
    }
}
