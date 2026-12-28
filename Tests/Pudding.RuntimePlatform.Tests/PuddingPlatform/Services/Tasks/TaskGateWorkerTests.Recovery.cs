using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    private async Task<TaskGatePolicy> PostCardAsync()
    {
        var policy = await CardAsync(workflow: true);
        policy.Workflow = null;
        await DeliverAsync(policy, false);
        return policy;
    }

    private async Task<TaskVerificationSubmission> QueuePostAsync(string actor = "writer",
        TaskCommentAuthorKind kind = TaskCommentAuthorKind.Agent, string author = "writer")
    {
        var post = await new TaskDiscussionService(_factory).WriteAsync("ws", "one", kind,
            author, new("delivery", Deliverable: true), default);
        return await new TaskCommandService(new SqliteWorkspaceTaskStore(_factory), _factory)
            .SubmitVerificationAsync("ws", "one", 1, actor, post.CommentId);
    }

    private sealed class PostGrants : IAgentManagementGrantChecker
    {
        internal AgentInstanceManifest Caller = new()
        {
            WorkspaceId = "ws", AgentInstanceId = "writer", CliBinding = new("local", "approver")
        };

        public Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct)
            => Task.FromResult<AgentInstanceManifest?>(Caller);
    }

    private TaskGateWorker RecoveryWorker(PostGrants? grants) => new(_factory, this, Compensation(), new(this),
        new ReviewJobStore(_factory), NullLogger<TaskGateWorker>.Instance, grants: grants);

    [TestMethod]
    public async Task GateRecovery_ScanCompensatesAssignmentAndRecoversOnlyExpiredLease()
    {
        var policy = await CardAsync(submit: false);
        using var worker = RecoveryWorker(null);
        await worker.ScanAsync(default);
        Assert.AreEqual("review:", await StatesAsync());
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET next_attempt_utc=datetime('now','-1 minute')");
        var lost = await TaskGateQueue.ClaimAsync(db, policy, 1, default);
        Assert.IsNotNull(lost);
        Assert.IsEmpty(await TaskGateQueue.CandidatesAsync(db, [policy], default));
        await ReviewAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET lease_until_utc=datetime('now','-1 minute')");
        await worker.ScanAsync(default);
        Assert.AreEqual("settled:", await StatesAsync());
        Assert.AreEqual(1, await db.ReviewJobs.CountAsync());
    }

    [TestMethod]
    public async Task PostRecovery_AgentDelivery_RequiresIndependentReview()
    {
        var policy = await PostCardAsync();
        var queued = await QueuePostAsync();
        var commands = new TaskCommandService(new SqliteWorkspaceTaskStore(_factory), _factory);
        Assert.AreEqual(queued, await commands.SubmitVerificationAsync("ws", "one", 1, "writer"));
        using var worker = RecoveryWorker(new());
        _policies.Clear();
        await worker.ScanAsync(default);
        _policies.AddRange([policy, policy]);
        await worker.ScanAsync(default);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual("queued:", await StatesAsync());
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT lease_generation Value FROM gate_runs").SingleAsync());
        Assert.AreEqual(0, _calls);

        // Hot reload: the existing request is claimed without a new post or a new revision.
        _policies.RemoveAt(1);
        policy.PostAgentActorId = "approver";
        await worker.ScanAsync(default);
        Assert.AreEqual("review:", await StatesAsync());
        Assert.IsNull((await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CompletionReceiptId);
        await ReviewAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET next_attempt_utc=datetime('now','-1 second')");
        await worker.ScanAsync(default);
        Assert.AreEqual("settled:", await StatesAsync());
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.AreEqual(queued.GateRunId, task.CurrentGateRunId);
        Assert.AreEqual(queued.DeliveryRevision, task.DeliveryRevision);
        Assert.AreEqual(WorkspaceTaskStatus.Completed, task.Status);
        Assert.IsNotNull(task.CompletionReceiptId);
        Assert.AreEqual(1, await db.ReviewJobs.CountAsync());
    }

    [TestMethod]
    [DataRow("not-enabled")]
    [DataRow("no-checker")]
    [DataRow("wrong-binding")]
    [DataRow("other-workspace")]
    [DataRow("other-agent")]
    [DataRow("frozen")]
    [DataRow("task-bound")]
    [DataRow("not-writer")]
    [DataRow("other-author")]
    [DataRow("other-initiator")]
    [DataRow("user-post")]
    [DataRow("denied-user")]
    public async Task PostRecovery_UnauthorizedActorCannotRunChecks(string mode)
    {
        var policy = await PostCardAsync();
        var grants = new PostGrants();
        policy.PostAgentActorId = mode == "not-enabled" ? null : "approver";
        grants.Caller = mode switch
        {
            "wrong-binding" => grants.Caller with { CliBinding = new("local", "other") },
            "other-workspace" => grants.Caller with { WorkspaceId = "other" },
            "other-agent" => grants.Caller with { AgentInstanceId = "other" },
            "frozen" => grants.Caller with { IsFrozen = true },
            "task-bound" => grants.Caller with { Lifecycle = "TaskBound", BoundTaskId = "one" },
            _ => grants.Caller
        };
        await using var db = _factory.CreateDbContext();
        if (mode == "not-writer")
            await db.AppUsers.ExecuteUpdateAsync(u => u.SetProperty(x => x.IsEnabled, false));
        if (mode == "denied-user")
        {
            db.AppUsers.Add(new() { UserId = "writer", Username = "writer", Email = "b", IsEnabled = false });
            await db.SaveChangesAsync();
        }
        await QueuePostAsync(mode == "other-initiator" ? "other" : "writer",
            mode == "user-post" ? TaskCommentAuthorKind.User : TaskCommentAuthorKind.Agent,
            mode == "other-author" ? "other" : "writer");
        using var worker = RecoveryWorker(mode == "no-checker" ? null : grants);
        await worker.ScanAsync(default);
        Assert.AreEqual("attention:post_author_mismatch", await StatesAsync());
        Assert.AreEqual(0, _calls);
        Assert.IsFalse(await db.ReviewJobs.AnyAsync());
        Assert.IsNull((await db.WorkspaceTasks.AsNoTracking().SingleAsync()).CompletionReceiptId);
    }

    [TestMethod]
    public async Task PostRecovery_RevokedOperatorAfterReviewCannotSettle()
    {
        var policy = await PostCardAsync();
        policy.PostAgentActorId = "approver";
        await QueuePostAsync();
        using var worker = RecoveryWorker(new());
        await worker.ScanAsync(default);
        Assert.AreEqual("review:", await StatesAsync());
        await ReviewAsync();
        await using var db = _factory.CreateDbContext();
        await db.AppUsers.ExecuteUpdateAsync(u => u.SetProperty(x => x.IsEnabled, false));
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET next_attempt_utc=datetime('now','-1 second')");
        await worker.ScanAsync(default);
        Assert.AreEqual("attention:post_author_mismatch", await StatesAsync());
        Assert.IsNull((await db.WorkspaceTasks.SingleAsync()).CompletionReceiptId);
    }

    [TestMethod]
    public async Task PostRecovery_NewDeliverableSupersedesOldGate_UserCanStillSubmit()
    {
        await PostCardAsync();
        var old = await QueuePostAsync();
        var next = await QueuePostAsync("approver");
        Assert.AreNotEqual(old.GateRunId, next.GateRunId);
        Assert.AreEqual(old.DeliveryRevision + 1, next.DeliveryRevision);
        using var worker = RecoveryWorker(null);
        await worker.ScanAsync(default);
        Assert.AreEqual("superseded:delivery_changed,review:", await StatesAsync());
    }

    [TestMethod]
    public async Task PostRecovery_StopRetriesCancelledLeases_WithoutPassingOldWorkflow()
    {
        var policy = await PostCardAsync();
        var service = Pipeline(false);
        var graph = await service.SeedIssueToCommitTemplateAsync("ws");
        var run = await service.StartRunAsync(new() { WorkspaceId = "ws", TaskId = "one", GraphId = graph.GraphId });
        await service.CancelRunAsync(run.RunId);
        await using var db = _factory.CreateDbContext();
        // Simulate an interruption between committing cancellation and releasing the two leases.
        foreach (var node in new[] { "fix-code", "run-tests" })
        {
            var path = Path.Combine(_root.FullName, node);
            await GitAsync(policy.Worktree, "worktree", "add", "-b", node, path);
            var status = node == "fix-code" ? PipelineNodeLifecycleStatus.Completed : PipelineNodeLifecycleStatus.Cancelled;
            Assert.AreEqual(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE pipeline_node_runs SET lease_id={node}, working_directory_path={path}, status={(int)status},
                    effective_isolation_mode=0, git_repository_root={policy.Worktree}, git_branch_name={node}
                WHERE run_id={run.RunId} AND node_id={node}
                """));
        }
        var queued = await QueuePostAsync("approver");
        Assert.AreEqual(queued.DeliveryRevision - 1, await db.Database.SqlQueryRaw<long>(
            "SELECT delivery_revision Value FROM task_workflow_plans").SingleAsync());
        var before = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.IsTrue((await TaskConclusionGate.ReadAsync(db, before, default)).Busy);
        var commands = new TaskCommandService(new SqliteWorkspaceTaskStore(_factory), _factory, service);
        var stopped = await commands.StopAsync("ws", "one", before.Version, "approver", default);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, stopped.Status);
        var after = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        var facts = await TaskConclusionGate.ReadAsync(db, after, default);
        Assert.IsFalse(facts.Busy);
        Assert.IsFalse(facts.WorkflowReady);
        Assert.IsNull(after.CompletionReceiptId);
        var cleaned = (await service.GetRunAsync(run.RunId))!;
        Assert.AreEqual(TaskPipelineRunStatus.Cancelled, cleaned.Status);
        Assert.IsTrue(cleaned.Nodes.All(n => n.LeaseId == null));
        foreach (var node in new[] { "fix-code", "run-tests" })
        {
            Assert.IsFalse(Directory.Exists(Path.Combine(_root.FullName, node)));
            await GitAsync(policy.Worktree, "show-ref", "--verify", "refs/heads/" + node);
        }
    }
}
