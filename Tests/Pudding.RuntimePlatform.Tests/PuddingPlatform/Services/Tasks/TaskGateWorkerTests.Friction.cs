using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

public sealed partial class TaskGateWorkerTests
{
    [TestMethod]
    public void Friction_Receipt_ToleratesMarkdownChineseAndJson()
    {
        var head = new string('a', 40);
        foreach (var text in new[]
        {
            $"- **branch**: \u0060feat/a\u0060\n**head_commit** = {head}\nchanged files summary: a.cs\nexecuted_checks: dotnet test 8/8",
            $"分支：feat/a；提交：{head}；改动文件：a.cs；验证：dotnet test 通过 8",
            GateJson.Serialize(new { branch = "feat/a", head_commit = head, changed_files_summary = "a.cs",
                executed_checks = "dotnet test 8 passed" })
        })
        {
            var receipt = TaskDeliveryReceipt.Parse(text);
            Assert.IsEmpty(receipt.Missing);
            Assert.AreEqual(head, receipt.HeadCommit);
            Assert.AreEqual("feat/a", receipt.Branch);
            Assert.AreEqual("a.cs", receipt.ChangedFilesSummary);
            Assert.Contains("dotnet test", receipt.ExecutedChecks!);
        }
    }

    [TestMethod]
    public void Friction_Receipt_ReportsInvalidMissingAndConflictingFields()
    {
        foreach (var text in new[] { null, "{bad", "branch: ../x\nhead_commit: invalid\nexecuted_checks: dotnet test",
            "branch: a\nbranch: b\ncommit: 1234567\ncommit: abcdef0\nchecks: 7 passed" })
            CollectionAssert.AreEqual(new[] { "branch", "head_commit", "changed_files_summary", "executed_checks" },
                TaskDeliveryReceipt.Parse(text).Missing);
        CollectionAssert.AreEqual(new[] { "changed_files_summary", "executed_checks" },
            TaskDeliveryReceipt.Parse("branch: main\nhead_commit: 1234567").Missing);
    }

    private TaskDiscussionService FrictionBoard()
    {
        var agents = new Mock<IWorkspaceAgentCatalog>();
        agents.As<IChatAgentLookup>().Setup(x => x.FindChatAgentAsync("ws", "writer", default))
            .ReturnsAsync(new ChatAgentEntry(new("writer", "Resident", null, null, true, false), null, null));
        return new(_factory, agents.Object);
    }

    [TestMethod]
    public async Task Friction_PeerDeliverable_RequiresGrantAndCannotDisplaceAssignee()
    {
        var id = new string('a', 32);
        await CardAsync(id, submit: false);
        var board = FrictionBoard();
        await board.PostPeerAsync("ws", id, "writer", "progress", "plain", default);
        await Assert.ThrowsAsync<TaskStoreException>(() => board.PostPeerAsync(
            "ws", id, "writer", "delivery", "no-grant", default, deliverable: true));
        await board.SetPeerAccessAsync("ws", id, "writer", "manager", true, default);
        await using var db = _factory.CreateDbContext();
        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.AgentId, "another"));
        await Assert.ThrowsAsync<TaskStoreException>(() => board.PostPeerAsync(
            "ws", id, "writer", "delivery", "other-assignee", default, deliverable: true));
        Assert.IsFalse(await db.TaskPostDetails.AnyAsync(d => d.Deliverable));
    }

    [TestMethod]
    public async Task Friction_Receipt_LogsOnlyMissingKeysAndKeepsLegacyPost()
    {
        await CardAsync(submit: false);
        var logger = new Mock<ILogger<TaskDiscussionService>>();
        var board = new TaskDiscussionService(_factory, logger: logger.Object);
        var saved = await board.PostAsAgentAsync("ws", "one", "writer",
            new("private-note", Deliverable: true), default);
        Assert.IsTrue(saved.Deliverable);
        var message = logger.Invocations.Single(call => call.Method.Name == "Log").Arguments[2]!.ToString()!;
        Assert.Contains("head_commit", message);
        Assert.DoesNotContain("private-note", message);
    }

    [TestMethod]
    [DataRow("ok")]
    [DataRow("fixed")]
    [DataRow("revoked")]
    [DataRow("wrong-branch")]
    [DataRow("untrusted")]
    [DataRow("short-base")]
    [DataRow("wrong-path")]
    public async Task Friction_PeerGrant_RealDeliveryTriggersOnlyTrustedChecks(string mode)
    {
        var id = new string('c', 32);
        var policy = await CardAsync(id, workflow: true);
        await DeliverAsync(policy, false);
        var tree = policy.Worktree;
        var branch = await GitAsync(tree, "branch", "--show-current");
        var board = FrictionBoard();
        await using var db = _factory.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        Task<TaskPeerAccess> Grant(string? dir, string? name) =>
            board.SetPeerAccessAsync("ws", id, "writer", "owner", true, default, dir, name);
        await Assert.ThrowsAsync<TaskStoreException>(() => Grant("relative", branch));
        await Assert.ThrowsAsync<TaskStoreException>(() => Grant(tree, null));
        await Assert.ThrowsAsync<TaskStoreException>(() => Grant(tree, "a/../b"));
        Assert.IsFalse(await db.TaskPeerAccessEvents.AnyAsync());
        Assert.IsTrue((await Grant(null, null)).Changed);
        Assert.IsFalse(await db.TaskExecutionBindings.AnyAsync());
        if (mode == "wrong-branch") branch = "wrong-branch";
        Assert.IsTrue((await Grant(tree, branch)).Changed);
        Assert.IsFalse((await Grant(tree, branch)).Changed);
        Assert.IsFalse((await Grant(null, null)).Changed);
        var binding = await db.TaskExecutionBindings.SingleAsync();
        Assert.AreEqual(tree, binding.Worktree);
        Assert.AreEqual(branch, binding.Branch);
        Assert.IsNull(binding.ExecutionId);
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
        Assert.IsNull((await db.WorkspaceTasks.SingleAsync()).ActiveAssignmentId);
        Task<TaskPost> Write(bool flag) => board.PostPeerAsync("ws", id, "writer", "legacy delivery",
            "receipt", default, deliverable: flag);
        Assert.IsTrue((await Write(true)).Deliverable);
        await Assert.ThrowsAsync<TaskStoreException>(() => Write(false));
        if (mode == "revoked")
        {
            await board.SetPeerAccessAsync("ws", id, "writer", "owner", false, default);
            await Assert.ThrowsAsync<TaskStoreException>(() => Write(true));
        }
        if (mode == "short-base") policy.BaseCommit = policy.BaseCommit[..8];
        policy.Worktree = mode switch { "fixed" => tree, "wrong-path" => _root.FullName, _ => "" };
        var fake = new StageFixture(id);
        await PollStageAsync(fake, peerWorktrees: new() { [id] = [mode == "untrusted" ? _root.FullName : tree] });
        var summary = await SummaryAsync(id);
        Assert.AreEqual("receipt", summary.ReplyTo);
        if (mode is "ok" or "fixed")
        {
            Assert.HasCount(2, fake.Calls, summary.Content);
            Assert.HasCount(2, fake.Reviews);
            Assert.Contains("交付预检通过", summary.Content);
        }
        else
        {
            Assert.IsEmpty(fake.Calls);
            Assert.IsEmpty(fake.Reviews);
            Assert.Contains("交付预检未通过", summary.Content);
        }
    }

    [TestMethod]
    [DataRow("ok")]
    [DataRow("changed-after-queue")]
    [DataRow("untrusted")]
    [DataRow("wrong-author")]
    [DataRow("wrong-head")]
    [DataRow("wrong-branch")]
    [DataRow("late")]
    [DataRow("ambiguous-retry")]
    [DataRow("different-plan")]
    [DataRow("short-base")]
    [DataRow("dirty")]
    public async Task Friction_Recovery_RequiresTrustedMatchingEvidenceAndOnlyQueues(string mode)
    {
        var card = await CardAsync(submit: false);
        var head = await GitAsync(card.Worktree, "rev-parse", "HEAD");
        var branch = await GitAsync(card.Worktree, "branch", "--show-current");
        var text = $"branch: {branch}\nhead_commit: {(mode == "wrong-head" ? card.BaseCommit : head)}";
        await using var db = _factory.CreateDbContext();
        var binding = await db.TaskExecutionBindings.SingleAsync();
        binding.Worktree = null;
        binding.Branch = mode == "wrong-branch" ? "other" : null;
        db.MessageDeliveries.Add(new() { DeliveryId = binding.DeliveryId, MessageId = "msg", TargetKind = "agent",
            TargetId = "writer", WorkspaceId = "ws", Status = "delivered" });
        var now = DateTimeOffset.UtcNow;
        (await db.TaskAssignmentAttempts.SingleAsync()).ActiveAtUtc = now.AddHours(-2);
        var run = await db.ExecutionRuns.SingleAsync();
        run.StartedAt = now.AddHours(-2).ToUnixTimeMilliseconds();
        if (mode == "ambiguous-retry")
        {
            run.Attempt = 2;
            run.StartedAt = null;
        }
        var active = await db.WorkspaceTasks.SingleAsync();
        if (mode == "different-plan")
            active.WritePlanJson = TaskWritePlans.Serialize(new(null, null, _root.FullName, null));
        active.UpdatedAtUtc = now.AddHours(-1);
        await db.SaveChangesAsync();
        var board = new TaskDiscussionService(_factory);
        var post = await board.PostAsAgentAsync("ws", "one", mode == "wrong-author" ? "someone" : "writer",
            new(text, Deliverable: true), default);
        if (mode != "late")
            await db.TaskComments.ExecuteUpdateAsync(s => s.SetProperty(c => c.CreatedAtUtc, now.AddMinutes(-90)));
        if (mode == "untrusted") _policies.Clear();
        if (mode == "short-base") card.BaseCommit = card.BaseCommit[..8];
        if (mode == "dirty") File.WriteAllText(Path.Combine(card.Worktree, "dirty"), "untracked");

        var options = Options.Create(new TaskAutoDispatchOptions { TrackerStallThreshold = TimeSpan.FromMinutes(5) });
        var tracker = new TaskExecutionTracker(_factory, options, TimeProvider.System);
        var decisions = await tracker.EvaluateAsync("ws", 10);
        Assert.AreEqual("legacy_execution_terminal_without_task_settlement", decisions.Single().Code);
        var repair = new TaskExecutionRepairCoordinator(_factory, new GoalOutboxSignal(), options, TimeProvider.System,
            NullLogger<TaskExecutionRepairCoordinator>.Instance, this);
        Assert.AreEqual(1, (await repair.RepairAsync("ws", decisions)).Repaired);
        Assert.AreEqual(0, (await repair.RepairAsync("ws", decisions)).Repaired);
        db.ChangeTracker.Clear();
        var task = await db.WorkspaceTasks.SingleAsync();
        binding = await db.TaskExecutionBindings.SingleAsync();
        Assert.IsNull(task.CompletionReceiptId);
        if (mode is "ok" or "changed-after-queue")
        {
            Assert.IsNotNull(task.CurrentGateRunId, task.BlockerReason);
            Assert.AreEqual(WorkspaceTaskStatus.InProgress, task.Status);
            Assert.AreEqual(card.Worktree, binding.Worktree);
            Assert.AreEqual(branch, binding.Branch);
            var snapshot = await db.Database.SqlQueryRaw<string>("SELECT snapshot_json Value FROM gate_runs").SingleAsync();
            Assert.Contains(head, snapshot);
            Assert.Contains(post.CommentId, snapshot);
            if (mode == "changed-after-queue") await DeliverAsync(card, true);
            await TickAsync(card);
            if (mode == "changed-after-queue")
            {
                Assert.AreEqual(0, _calls);
                Assert.AreEqual("attention:delivery_changed", await StatesAsync());
            }
            else
            {
                Assert.AreEqual("review:", await StatesAsync());
                await ReviewAsync();
                await TickAsync(card);
                Assert.AreEqual("settled:", await StatesAsync());
                await db.Entry(task).ReloadAsync();
                Assert.AreEqual(WorkspaceTaskStatus.Completed, task.Status);
                Assert.IsNotNull(task.CompletionReceiptId);
            }
        }
        else
        {
            Assert.IsNull(binding.Worktree);
            Assert.IsNull(task.CurrentGateRunId);
            Assert.AreEqual(WorkspaceTaskStatus.Blocked, task.Status);
            Assert.Contains("未能自动补录", task.BlockerReason!);
        }
    }
}
