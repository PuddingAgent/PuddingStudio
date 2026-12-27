using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    private async Task<(TaskAgentClaimRequest Request, ExecutionLease Lease)> StartOwnerAsync()
    {
        var f = await LaunchFixtureAsync();
        await using var provider = f.Provider;
        var launch = await f.Launcher.LaunchAsync(new() { WorkspaceId = "ws", Title = "仅回复 Hello, world!" },
            "user", null, default);
        await using var db = _factory.CreateDbContext();
        var binding = await db.TaskExecutionBindings.SingleAsync();
        var delivery = await db.MessageDeliveries.SingleAsync(d => d.DeliveryId == binding.DeliveryId);
        delivery.Status = "delivered";
        var expires = DateTimeOffset.UtcNow.AddMinutes(2);
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var run = new ExecutionRunEntity
        {
            CommandId = "owner-command", RunId = "owner-run", ConversationId = launch.SessionId, TurnId = "owner-turn",
            Attempt = 1, Status = "running", StartedAt = start, WorkerId = "worker", LeaseUntil = expires.ToUnixTimeMilliseconds()
        };
        db.ExecutionRuns.Add(run);
        db.ChatExecutionCommands.Add(new()
        {
            WorkspaceId = "ws", UserId = "user", AgentInstanceId = launch.AgentId, SessionId = launch.SessionId,
            CommandId = run.CommandId, TurnId = run.TurnId, Status = "running", AttemptCount = 1,
            LeaseOwner = run.WorkerId, LeaseUntil = run.LeaseUntil, StartedAt = start, CreatedAt = start,
            MessageId = "owner-message", UserMessageId = "dispatch", BatchId = "batch",
            ClientRequestId = TaskOwnerTurn.RequestId(binding.DeliveryId),
            MetadataJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["origin"] = "task.manual", ["task_id"] = launch.Task.TaskId, ["assignment_id"] = binding.AssignmentId,
                ["expected_version"] = launch.Task.Version.ToString(),
                [MessageFabricTurnMetadata.CliAssignmentId] = binding.AssignmentId,
                [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.ReplyExpected] = "false",
                [MessageFabricTurnMetadata.FromKind] = "system", [MessageFabricTurnMetadata.FromId] = "task-orchestrator",
                [MessageFabricTurnMetadata.MessageId] = delivery.MessageId,
                [MessageFabricTurnMetadata.DeliveryId] = delivery.DeliveryId
            })
        });
        await db.SaveChangesAsync();
        return (new()
        {
            WorkspaceId = "ws", AgentId = launch.AgentId, TaskId = launch.Task.TaskId, AssignmentId = binding.AssignmentId,
            ExpectedVersion = launch.Task.Version, ExecutionId = run.RunId, SessionId = launch.SessionId
        }, new(run.CommandId, run.WorkerId, "ws", launch.SessionId, run.TurnId, run.RunId, run.FencingToken, expires)
            { TraceId = null });
    }

    private async Task FinishOwnerAsync(string reply = "Hello, world!", string? change = null)
    {
        await using var db = _factory.CreateDbContext();
        var run = await db.ExecutionRuns.SingleAsync();
        var command = await db.ChatExecutionCommands.SingleAsync();
        run.Status = command.Status = change == "failed" ? "failed" : "succeeded";
        run.CompletedAt = command.CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        run.TerminalSequence = command.TerminalSequence = 7;
        if (change == "chat") command.MetadataJson = "{}";
        if (change == "another-delivery") command.ClientRequestId = "unrelated";
        if (change == "new-attempt") command.AttemptCount++;
        db.ConversationEvents.Add(new()
        {
            ConversationId = command.SessionId, Sequence = 7, WorkspaceId = "ws", EventId = "reply",
            TurnId = command.TurnId, CommandId = command.CommandId, RunId = change == "wrong-run" ? "other" : run.RunId,
            Type = ConversationEventTypes.TurnCompleted, Payload = JsonSerializer.Serialize(new { kind = "Completed", reply })
        });
        await db.SaveChangesAsync();
    }

    private async Task<TaskExecutionView> ReadOwnerViewAsync(string taskId)
    {
        var task = await new SqliteWorkspaceTaskStore(_factory).GetTaskAsync("ws", taskId, default);
        var reader = new TaskExecutionViewReader(_factory, null, TimeSpan.FromMinutes(5), null);
        return (await reader.ReadAsync([task!], default))[taskId];
    }

    private async Task<int> ProjectOwnerAsync()
    {
        var service = new TaskCompletionSettlementService(_factory, Mock.Of<IAgentAvailabilityProjectionStore>(),
            Options.Create(new CompletionSettlementOptions()), TimeProvider.System, NullLogger<TaskCompletionSettlementService>.Instance);
        await using var provider = new ServiceCollection().AddScoped(_ => _factory.CreateDbContext())
            .AddSingleton(Mock.Of<IMessageSystem>()).AddSingleton(Mock.Of<IImageGenerationService>())
            .AddSingleton(new VisionArtifactStorageService(PuddingDataPaths.FromRoot(_root),
                NullLogger<VisionArtifactStorageService>.Instance)).AddSingleton(service).BuildServiceProvider();
        return await new ConversationReplyProjectionWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConversationReplyProjectionWorker>.Instance).ProjectBatchAsync();
    }

    [TestMethod]
    public async Task OwnerTurn_LaunchClaimsRunningLease_ReplyRequestsReviewExactlyOnce()
    {
        var (claim, lease) = await StartOwnerAsync();
        var commands = new TaskAgentCommandService(_factory, new ManualAlwaysAllowFence());
        await commands.ClaimOwnerTurnAsync(claim, lease, default);
        await commands.ClaimOwnerTurnAsync(claim, lease, default);
        var running = await ReadOwnerViewAsync(claim.TaskId);
        Assert.AreEqual(lease.RunId, running.ActiveExecutions.Single().RunId);
        Assert.IsNull(running.AssignedPendingAgent);
        await FinishOwnerAsync();
        Assert.AreEqual(1, await ProjectOwnerAsync());
        Assert.AreEqual(0, await ProjectOwnerAsync());
        var view = await ReadOwnerViewAsync(claim.TaskId);
        Assert.AreEqual("Waiting", view.BoardBucket);
        Assert.AreEqual(claim.AssignmentId, view.OwnerReply?.AssignmentId);
        Assert.DoesNotContain("Hello, world!", JsonSerializer.Serialize(view));
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == claim.TaskId);
        Assert.AreEqual(WorkspaceTaskStatus.NeedsReview, task.Status);
        Assert.IsNull(task.ActiveAssignmentId);
        Assert.AreEqual(claim.ExpectedVersion + 2, task.Version);
        Assert.IsNotNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskAccepted));
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.DecisionCode == "owner_reply_ready"));
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
    }

    [TestMethod]
    public async Task OwnerTurn_LegacyAckAndRepairTimeout_ShowProofWithoutMutatingCard()
    {
        var (claim, _) = await StartOwnerAsync();
        await FinishOwnerAsync();
        var view = await ReadOwnerViewAsync(claim.TaskId);
        Assert.AreEqual(claim.AssignmentId, view.OwnerReply?.AssignmentId);
        Assert.IsNull(view.AssignedPendingAgent);
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == claim.TaskId);
        var attempt = await db.TaskAssignmentAttempts.SingleAsync();
        attempt.Status = AssignmentAttemptStatus.Failed;
        attempt.ReleasedAtUtc = DateTimeOffset.UtcNow;
        task.Status = WorkspaceTaskStatus.Blocked;
        task.BlockerKind = "assignment_execution_missing";
        task.ActiveAssignmentId = null;
        task.Version++;
        await db.SaveChangesAsync();
        view = await ReadOwnerViewAsync(claim.TaskId);
        Assert.AreEqual("Attention", view.BoardBucket);
        Assert.AreEqual(claim.AgentId, view.OwnerReply?.AgentId);
        Assert.AreEqual(claim.ExecutionId, view.LastExecution?.RunId);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, (await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == claim.TaskId)).Status);
        Assert.IsNull((await db.TaskExecutionBindings.SingleAsync()).ExecutionId);
    }

    [TestMethod]
    public async Task OwnerTurn_OnlyLiveAttemptOfOriginalCommandCanRebind()
    {
        var (claim, lease) = await StartOwnerAsync();
        var commands = new TaskAgentCommandService(_factory, new ManualAlwaysAllowFence());
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => commands.ClaimOwnerTurnAsync(claim,
            lease with { FencingToken = lease.FencingToken + 1 }, default));
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => commands.ClaimOwnerTurnAsync(
            claim with { ExpectedVersion = claim.ExpectedVersion + 1 }, lease, default));
        await commands.ClaimOwnerTurnAsync(claim, lease, default);
        await using var db = _factory.CreateDbContext();
        var old = await db.ExecutionRuns.SingleAsync();
        old.Status = "lease_lost";
        old.CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        (await db.ChatExecutionCommands.SingleAsync()).AttemptCount++;
        var next = new ExecutionRunEntity
        {
            CommandId = old.CommandId, ConversationId = old.ConversationId, TurnId = old.TurnId,
            RunId = "retried", Status = "running", Attempt = 2, WorkerId = old.WorkerId,
            StartedAt = old.CompletedAt, LeaseUntil = old.LeaseUntil
        };
        db.ExecutionRuns.Add(next);
        await db.SaveChangesAsync();
        await Assert.ThrowsExactlyAsync<TaskStoreException>(() => commands.ClaimOwnerTurnAsync(claim, lease, default));
        await commands.ClaimOwnerTurnAsync(claim with { ExecutionId = next.RunId },
            lease with { RunId = next.RunId, FencingToken = next.FencingToken }, default);
        Assert.AreEqual(next.RunId, (await db.TaskExecutionBindings.SingleAsync()).ExecutionId);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskAccepted));
    }

    [TestMethod]
    [DataRow("failed")]
    [DataRow("chat")]
    [DataRow("another-delivery")]
    [DataRow("new-attempt")]
    [DataRow("wrong-run")]
    [DataRow("empty")]
    [DataRow("changed")]
    public async Task OwnerTurn_UnrelatedOrStaleReply_DoesNotReleaseAssignment(string change)
    {
        var (claim, lease) = await StartOwnerAsync();
        var commands = new TaskAgentCommandService(_factory, new ManualAlwaysAllowFence());
        await commands.ClaimOwnerTurnAsync(claim, lease, default);
        await FinishOwnerAsync(change == "empty" ? " " : "Result", change);
        await using var db = _factory.CreateDbContext();
        if (change == "changed")
        {
            (await db.WorkspaceTasks.SingleAsync(t => t.TaskId == claim.TaskId)).Version++;
            await db.SaveChangesAsync();
        }
        await ProjectOwnerAsync();
        Assert.AreEqual(claim.AssignmentId, (await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == claim.TaskId)).ActiveAssignmentId);
        Assert.IsNull((await ReadOwnerViewAsync(claim.TaskId)).OwnerReply);
    }
}
