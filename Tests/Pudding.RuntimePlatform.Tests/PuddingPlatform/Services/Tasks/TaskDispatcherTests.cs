using Microsoft.AspNetCore.Mvc;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Pipelines;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>
/// TB-05: TaskDispatcher 端到端测试（真实 MessageSystem + 真实 Store）。
/// 覆盖 §7.2：发送→绑定→Task Assigned、幂等（重复扫描不重复发）、发送后崩溃按 idempotency key
/// 找回同一 Delivery（不变量 #8）。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskDispatcherTests
{
    private const string WorkspaceId = "ws-1";
    private const string AgentId = "agent-1";

    private string _testRoot = null!;
    private PlatformDbContextFactory _dbFactory = null!;
    private PlatformDbContext _fabricDb = null!;
    private ServiceProvider _provider = null!;
    private SqliteWorkspaceTaskStore _store = null!;
    private TaskCommandService _commands = null!;
    private TaskDispatchOutboxStore _outbox = null!;
    private ControlledMessageSystem _messages = null!;
    private ControlledWorkAdmissionFence _fence = null!;
    private TaskDispatcher _dispatcher = null!;
    private readonly TaskCostOptions budgets = new();

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            "task-dispatcher-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_testRoot, "platform.db")};Default Timeout=10")
            .Options;
        _dbFactory = new PlatformDbContextFactory(options);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
        }

        _fabricDb = new PlatformDbContext(options);
        var bus = new RecordingInternalEventBus();
        var participants = new WorkspaceRoomParticipantProvider(new RecordingWorkspaceAgentCatalog(Agent(AgentId)));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(PuddingCode.Configuration.PuddingDataPaths.FromRoot(_testRoot));
        services.AddSingleton<IDbContextFactory<PlatformDbContext>>(_dbFactory);
        services.AddSingleton<TaskDispatchOutboxStore>();
        services.AddSingleton<SqliteWorkspaceTaskStore>();
        services.AddSingleton<ITaskStore>(sp => sp.GetRequiredService<SqliteWorkspaceTaskStore>());
        services.AddSingleton<TaskCommandService>();
        _messages = new ControlledMessageSystem(new MessageSystem(
            new MessageRouter(),
            new MessageFabricStore(_fabricDb),
            bus,
            participants));
        _fence = new ControlledWorkAdmissionFence();
        services.AddSingleton<IMessageSystem>(_messages);
        services.AddSingleton<IWorkAdmissionFence>(_fence);
        services.AddSingleton(TimeProvider.System);
        services.Configure<TaskDispatcherOptions>(_ => { });
        services.AddSingleton(Moq.Mock.Of<IOptionsMonitor<TaskCostOptions>>(o => o.CurrentValue == budgets));
        services.AddSingleton<TaskCostGuard>();
        services.AddSingleton<TaskDispatchProcessor>();
        services.AddSingleton<TaskDispatcher>();
        _provider = services.BuildServiceProvider();

        _store = _provider.GetRequiredService<SqliteWorkspaceTaskStore>();
        _commands = _provider.GetRequiredService<TaskCommandService>();
        _outbox = _provider.GetRequiredService<TaskDispatchOutboxStore>();
        _dispatcher = _provider.GetRequiredService<TaskDispatcher>();
    }

    [TestMethod]
    public async Task Dispatch_SnapshotsCurrentDocsAndDeliveryForAuthenticatedRetry()
    {
        var paths = _provider.GetRequiredService<PuddingCode.Configuration.PuddingDataPaths>();
        var project = Directory.CreateDirectory(paths.WorkspaceRoot(WorkspaceId)).FullName;
        _fabricDb.Workspaces.Add(new() { WorkspaceId = WorkspaceId, Slug = WorkspaceId, Name = "项目", Team = new() { TeamId = "t", Name = "团队" } });
        await _fabricDb.SaveChangesAsync();
        var path = Path.Combine(project, "guide.md");
        await File.WriteAllTextAsync(path, "# first");
        await File.WriteAllTextAsync(Path.Combine(project, "old.md"), "# retired");
        var hub = await ProjectContextHub.OpenAsync(_fabricDb, paths, WorkspaceId, default);
        var profile = new ProjectProfile("项目简介", "本期", "C#", "dotnet test", "禁止推送",
            [new("guide.md"), new("old.md", true)]);
        var saved = ProjectProfileStore.Save(paths, WorkspaceId, profile, hub.RootId);
        Assert.IsNotNull(saved);
        Assert.IsNull(ProjectProfileStore.Save(paths, WorkspaceId, profile, hub.RootId));
        Assert.IsNull(ProjectProfileStore.Read(paths, "other").Profile.Introduction);
        var initial = await hub.InspectAsync(profile, hub.RootId, default);
        Assert.AreEqual("active", initial[0].State);
        Assert.AreEqual("archived", initial[1].State);
        var task = await CreateReadyTaskAsync();
        _fabricDb.WorkspaceTasks.Add(new() { TaskId = "before", WorkspaceId = WorkspaceId, Title = "上游卡", Status = WorkspaceTaskStatus.Completed });
        _fabricDb.TaskDependencies.Add(new() { DependencyId = "dep", WorkspaceId = WorkspaceId, PredecessorTaskId = "before", SuccessorTaskId = task.TaskId });
        _fabricDb.TaskComments.Add(new() { CommentId = "evidence", WorkspaceId = WorkspaceId, TaskId = "before", Content = "交付编号-789" });
        _fabricDb.TaskPostDetails.Add(new() { CommentId = "evidence", Deliverable = true });
        await _fabricDb.SaveChangesAsync();
        await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        await File.WriteAllTextAsync(path, "# revised");
        _messages.FailuresRemaining = 1;
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(default));
        var row = await _fabricDb.TaskDispatchOutbox.AsNoTracking().SingleAsync();
        var body = TaskDispatchSerialization.Deserialize(row.EnvelopePayload).ToMessageEnvelope().Content;
        foreach (var expected in new[] { "项目简介", "禁止推送", "guide.md", "revised", "交付编号-789", task.Title })
            StringAssert.Contains(body, expected);
        Assert.IsFalse(body.Contains("retired") || body.Contains("old.md") || body.Contains(initial[0].Revision!));
        await File.WriteAllTextAsync(path, "# next-version");
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(default));
        var sent = await _fabricDb.TaskDispatchOutbox.AsNoTracking().SingleAsync();
        Assert.AreEqual("sent", sent.Status);
        Assert.AreEqual(row.EnvelopePayload, sent.EnvelopePayload);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _provider?.Dispose();
        _fabricDb?.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private TaskController ControllerWithResident() => new(_store, _commands, _dbFactory,
        agents: new RecordingWorkspaceAgentCatalog(Agent(AgentId)));

    private async Task<TaskDto> ReadCardAsync(string id)
    {
        var result = await ControllerWithResident().Get(WorkspaceId, id);
        return (TaskDto)((OkObjectResult)result.Result!).Value!;
    }

    [TestMethod]
    public async Task HardCostLimit_PausesBeforeSendAndClosesPendingReservation()
    {
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        var task = await CreateReadyTaskAsync();
        budgets.Workspaces[WorkspaceId] = new() { Workspace = new() { HardCost = 1.25m } };
        _fabricDb.TokenUsageEvents.Add(new()
        {
            WorkspaceId = WorkspaceId, SourceType = "chat_message", SourceId = "quota",
            TotalTokens = 30, TotalCost = 1.25m, OccurredAtUtc = DateTimeOffset.UtcNow, YearMonth = "2026-12"
        });
        await _fabricDb.SaveChangesAsync();
        await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        Assert.AreEqual(0, await _dispatcher.ProcessOnceAsync(default));
        var card = await _fabricDb.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == task.TaskId);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, card.Status);
        Assert.AreEqual(TaskCostGuard.Blocker, card.BlockerKind);
        Assert.IsNull(card.ActiveAssignmentId);
        Assert.IsFalse(card.AutoDispatchEnabled);
        Assert.IsFalse(await _fabricDb.TaskExecutionBindings.AnyAsync());
        Assert.IsTrue(await _fabricDb.TaskDispatchOutbox.AllAsync(o => o.Status == "dead"));
    }

    [TestMethod]
    public async Task ExecutionView_DispatchClaimAndLeaseLoss()
    {
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        var task = await CreateReadyTaskAsync();
        await _fabricDb.WorkspaceTasks.Where(t => t.TaskId == task.TaskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.PreferredAgentId, "preferred"));
        var idle = (await ReadCardAsync(task.TaskId)).ExecutionView!;
        Assert.AreEqual("Ready", idle.BoardBucket);
        Assert.IsNull(idle.AssignedPendingAgent);

        await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(default));
        var pending = await ReadCardAsync(task.TaskId);
        Assert.AreEqual("Ready", pending.ExecutionView!.BoardBucket);
        Assert.AreEqual(AgentId, pending.ExecutionView.AssignedPendingAgent);
        Assert.AreEqual("Todo", pending.BoardColumn);
        Assert.IsTrue(pending.ExecutionView.IsComplete);
        Assert.IsEmpty(pending.ExecutionView.ActiveExecutions);

        var claims = new TaskAgentCommandService(_dbFactory, _fence);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _fabricDb.ChatExecutionCommands.Add(new() { WorkspaceId = WorkspaceId, CommandId = "cmd", SessionId = "s",
            TurnId = "turn", AgentInstanceId = AgentId, Status = "running", AttemptCount = 1 });
        _fabricDb.ExecutionRuns.Add(new() { CommandId = "cmd", RunId = "run", ConversationId = "s", Attempt = 1,
            Status = "running", StartedAt = now, LeaseUntil = now + 60000 });
        await _fabricDb.SaveChangesAsync();
        Assert.AreEqual("Ready", (await ReadCardAsync(task.TaskId)).ExecutionView!.BoardBucket,
            "An unrelated peer turn must not count as work.");
        Assert.IsNull(await claims.ClaimPeerAsync(WorkspaceId, "other", task.TaskId, 3, "s", "run", null, null, default));
        var claim = await claims.ClaimPeerAsync(WorkspaceId, AgentId, task.TaskId, 3, "s", "run", "wt", "feat/b", default);
        Assert.IsNotNull(claim);
        var card = await ReadCardAsync(task.TaskId);
        Assert.AreEqual("preferred", card.PreferredAgentId);
        Assert.AreEqual("Running", card.ExecutionView!.BoardBucket);
        var live = card.ExecutionView.ActiveExecutions.Single();
        Assert.AreEqual(AgentId, live.AgentId);
        Assert.AreEqual("wt", live.Worktree);
        Assert.AreEqual("feat/b", live.Branch);
        Assert.IsTrue(live.StartedAtUtc >= DateTimeOffset.FromUnixTimeMilliseconds(now));
        Assert.IsNull(card.ExecutionView.AssignedPendingAgent);

        await _fabricDb.ExecutionRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseUntil, now - 1));
        var lost = (await ReadCardAsync(task.TaskId)).ExecutionView!;
        Assert.AreEqual("Attention", lost.BoardBucket);
        Assert.IsEmpty(lost.ActiveExecutions);
        Assert.AreEqual(AgentId, lost.LastExecution!.AgentId);
    }

    [TestMethod]
    public async Task ExecutionView_PipelineWaitAndRunCountOnceAcrossSeventeenCards()
    {
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        var ids = new List<string>();
        for (int i = 0; i < 17; ++i)
            ids.Add((await CreateReadyTaskAsync()).TaskId);
        await SetStatusAsync(ids[0], WorkspaceTaskStatus.NeedsReview);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 1; i <= 2; ++i)
        {
            var id = ids[i];
            await _fabricDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pipeline_runs (run_id,graph_id,revision_id,workspace_id,task_id,root_session_id,
                  title,status,definition_json,created_by,created_at,updated_at)
                VALUES({id},'g','rev',{WorkspaceId},{id},'root','flow',0,'null','test',{now},{now});
                INSERT INTO pipeline_node_runs(run_id,node_id,title,kind,status,approval_gate_mode,sub_session_id,
                  working_directory_path,git_branch_name,updated_at)
                VALUES({id},'work','Verify','subAgent',4,0,{id},'wt','dev',{now}),
                      ({id},'approval','Review','subAgent',2,0,NULL,NULL,NULL,{now});
                INSERT INTO pipeline_node_attempts(run_id,node_id,attempt,started_at) VALUES({id},'work',1,{now});
                """);
            _fabricDb.ChatExecutionCommands.Add(new() { WorkspaceId = WorkspaceId, CommandId = id, SessionId = id,
                TurnId = id, AgentInstanceId = "agent-" + i, Status = "running", AttemptCount = 1,
                WorkflowStartedRunId = id, WorkflowNodeJson = System.Text.Json.JsonSerializer.Serialize(
                    new { Request = new { RunId = id, Node = new { NodeId = "work" }, Attempt = 1 } }) });
            _fabricDb.ExecutionRuns.Add(new() { CommandId = id, RunId = id, ConversationId = id, Attempt = 1,
                Status = "running", StartedAt = now, LeaseUntil = now + 60000 });
        }
        await _fabricDb.SaveChangesAsync();
        var controller = ControllerWithResident();
        var result = await controller.List(WorkspaceId, null, null, null, null);
        var page = (TaskPageDto)((OkObjectResult)result.Result!).Value!;
        var counts = new[] { "Waiting", "Attention", "Running", "Ready" }
            .Select(bucket => page.Items.Count(t => t.ExecutionView!.BoardBucket == bucket)).ToArray();
        CollectionAssert.AreEqual(new[] { 1, 0, 2, 14 }, counts);
        var view = page.Items.Single(t => t.TaskId == ids[1]).ExecutionView!;
        Assert.IsTrue(view.HasWaitingRequest);
        Assert.AreEqual("agent-1", view.ActiveExecutions.Single().AgentId);
        Assert.AreEqual("Verify", view.ActiveExecutions.Single().Step);
        Assert.AreEqual("dev", view.ActiveExecutions.Single().Branch);
        var unavailable = page.Items.Single(t => t.TaskId == ids[2]).ExecutionView!;
        Assert.IsNull(unavailable.ActiveExecutions.Single().Worktree);
        Assert.IsNull(unavailable.LastExecution!.Branch);
        await _fabricDb.ExecutionRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseUntil, now - 1));
        Assert.AreEqual("Waiting", (await ReadCardAsync(ids[1])).ExecutionView!.BoardBucket);
        await SetStatusAsync(ids[1], WorkspaceTaskStatus.Completed);
        Assert.AreEqual("Ended", (await ReadCardAsync(ids[1])).ExecutionView!.BoardBucket);
    }

    [TestMethod]
    public async Task ExecutionView_UpgradeIsIdempotentAndClaimAloneIsNotLive()
    {
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        await _fabricDb.Database.ExecuteSqlRawAsync("""
            ALTER TABLE task_execution_bindings DROP COLUMN started_at_utc;
            ALTER TABLE task_execution_bindings DROP COLUMN worktree;
            ALTER TABLE task_execution_bindings DROP COLUMN branch;
            """);
        await TaskDispatchSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        await TaskDispatchSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        await _dispatcher.ProcessOnceAsync(default);
        var pending = await ReadCardAsync(task.TaskId);
        await new TaskAgentCommandService(_dbFactory, _fence).ClaimAsync(new()
        {
            WorkspaceId = WorkspaceId, AgentId = AgentId, TaskId = task.TaskId,
            AssignmentId = pending.ActiveAssignmentId!, ExpectedVersion = pending.Version
        });
        Assert.AreEqual("Attention", (await ReadCardAsync(task.TaskId)).ExecutionView!.BoardBucket);
        var future = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();
        await _fabricDb.MessageDeliveries.ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Status, "delivering").SetProperty(d => d.LeaseUntil, future)
            .SetProperty(d => d.ClaimedByExecutionId, "direct"));
        Assert.AreEqual("Running", (await ReadCardAsync(task.TaskId)).ExecutionView!.BoardBucket);
        await _fabricDb.MessageDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "delivered"));
        Assert.AreEqual("Attention", (await ReadCardAsync(task.TaskId)).ExecutionView!.BoardBucket);
    }

    [TestMethod]
    public async Task ExecutionView_MissingPipelineFactsAreIncomplete()
    {
        var task = await CreateReadyTaskAsync();
        Assert.IsFalse((await ReadCardAsync(task.TaskId)).ExecutionView!.IsComplete);
    }

    [TestMethod]
    public async Task ExecutionView_DeadLetterAndUnboundProgressNeedAttention()
    {
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        await _dispatcher.ProcessOnceAsync(default);
        await _fabricDb.MessageDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "dead_letter"));
        Assert.AreEqual("Attention", (await ReadCardAsync(task.TaskId)).ExecutionView!.BoardBucket);
        var orphan = await CreateReadyTaskAsync();
        await SetStatusAsync(orphan.TaskId, WorkspaceTaskStatus.InProgress);
        Assert.AreEqual("Attention", (await ReadCardAsync(orphan.TaskId)).ExecutionView!.BoardBucket);
    }

    // ── 1. 完整闭环：发送 → 绑定 → Task Reserved→Assigned ──

    [TestMethod]
    public async Task ProcessOnce_SendsBindsAndAssigns()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);

        var processed = await _dispatcher.ProcessOnceAsync(CancellationToken.None);

        Assert.AreEqual(1, processed);

        // outbox → sent
        var outbox = (await _outbox.PeekPendingOutboxAsync(DateTimeOffset.UtcNow));
        Assert.AreEqual(0, outbox.Count);
        var sent = await _outbox.GetOutboxAsync(outboxId: (await GetSingleOutboxIdAsync()));
        Assert.AreEqual(TaskDispatchOutboxStatuses.Sent, sent!.Status);
        Assert.IsNotNull(sent.SentAtUtc);

        // Task → Assigned（version 2→3）
        var after = await _store.GetTaskAsync(WorkspaceId, task.TaskId);
        Assert.AreEqual(WorkspaceTaskStatus.Assigned, after!.Status);
        Assert.AreEqual(3, after.Version);

        // Delivery + Binding 可查询
        Assert.AreEqual(1, await CountDeliveriesAsync());
        var deliveryId = await GetSingleDeliveryIdAsync();
        var binding = await _outbox.GetBindingByDeliveryIdAsync(deliveryId);
        Assert.IsNotNull(binding);
        Assert.AreEqual(task.TaskId, binding!.TaskId);
        Assert.AreEqual(after.ActiveAssignmentId, binding.AssignmentId);
        Assert.AreEqual(deliveryId, binding.DeliveryId);

        // task.assigned 事件
        Assert.AreEqual(TaskEventType.TaskAssigned, await GetLastEventTypeAsync(task.TaskId));
    }

    // ── 2. 幂等：重复扫描不重复发送 / 不重复绑定 ──

    [TestMethod]
    public async Task ProcessOnce_Rerun_DoesNotDuplicateDeliveryOrBinding()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);

        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
        Assert.AreEqual(0, await _dispatcher.ProcessOnceAsync(CancellationToken.None));

        Assert.AreEqual(1, await CountDeliveriesAsync());
        Assert.AreEqual(1, await CountBindingsAsync());
    }

    // ── 3. 发送后崩溃：按 idempotency key 找回同一 Delivery（不变量 #8）──

    [TestMethod]
    public async Task CrashAfterSend_RecoversSameDeliveryWithoutDuplicating()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);

        // 模拟「发送成功但未绑定」：手动发送（持久 Delivery），Outbox 仍 pending。
        var pending = (await _outbox.PeekPendingOutboxAsync(DateTimeOffset.UtcNow)).Single();
        await _messages.SendAsync(pending.Envelope.ToMessageEnvelope());

        Assert.AreEqual(1, await CountDeliveriesAsync());
        var preExistingDeliveryId = await GetSingleDeliveryIdAsync();

        // Dispatcher 重放：SendAsync 去重（空 DeliveryIds）→ 按 message_id 找回同一 Delivery → 绑定。
        var processed = await _dispatcher.ProcessOnceAsync(CancellationToken.None);
        Assert.AreEqual(1, processed);

        // 不产生第二条 Delivery、绑定指向原有 Delivery。
        Assert.AreEqual(1, await CountDeliveriesAsync());
        var binding = await _outbox.GetBindingByDeliveryIdAsync(preExistingDeliveryId);
        Assert.IsNotNull(binding);
        Assert.AreEqual(preExistingDeliveryId, binding!.DeliveryId);

        var after = await _store.GetTaskAsync(WorkspaceId, task.TaskId);
        Assert.AreEqual(WorkspaceTaskStatus.Assigned, after!.Status);
    }

    [TestMethod]
    public async Task StaleAssignment_IsDeadLetteredBeforeMessageSend()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == task.TaskId);
            entity.Status = WorkspaceTaskStatus.Blocked;
            entity.ActiveAssignmentId = null;
            await db.SaveChangesAsync();
        }

        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));

        var outbox = await _outbox.GetOutboxAsync(await GetSingleOutboxIdAsync());
        Assert.AreEqual(TaskDispatchOutboxStatuses.Dead, outbox!.Status);
        StringAssert.StartsWith(outbox.LastError, "stale_assignment:");
        Assert.AreEqual(0, await CountDeliveriesAsync());
        Assert.AreEqual(0, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task AssignmentBecomesStaleAfterPreflight_IsDeadLetteredAfterSingleSend()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);

        _fence.BeforeDecisionAsync = async (_, ct) =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == task.TaskId, ct);
            entity.Status = WorkspaceTaskStatus.Blocked;
            entity.ActiveAssignmentId = null;
            await db.SaveChangesAsync(ct);
        };

        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));

        var outbox = await _outbox.GetOutboxAsync(await GetSingleOutboxIdAsync());
        Assert.AreEqual(TaskDispatchOutboxStatuses.Dead, outbox!.Status);
        StringAssert.StartsWith(outbox.LastError, "terminal_dispatch_conflict:TaskStateConflict:");
        Assert.AreEqual(1, await CountDeliveriesAsync());
        Assert.AreEqual(0, await CountBindingsAsync());
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, (await _store.GetTaskAsync(WorkspaceId, task.TaskId))!.Status);
        Assert.AreEqual(0, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task SendFailure_ReachesDeadLetterAtConfiguredMaxAttempts()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);
        _messages.FailuresRemaining = 3;

        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
        var outboxId = await GetSingleOutboxIdAsync();
        var first = await _outbox.GetOutboxAsync(outboxId);
        Assert.AreEqual(TaskDispatchOutboxStatuses.Failed, first!.Status);
        Assert.AreEqual(1, first.AttemptCount);

        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
        var second = await _outbox.GetOutboxAsync(outboxId);
        Assert.AreEqual(TaskDispatchOutboxStatuses.Failed, second!.Status);
        Assert.AreEqual(2, second.AttemptCount);

        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
        var dead = await _outbox.GetOutboxAsync(outboxId);
        Assert.AreEqual(TaskDispatchOutboxStatuses.Dead, dead!.Status);
        Assert.AreEqual(3, dead.AttemptCount);
        Assert.AreEqual("synthetic send failure", dead.LastError);
        Assert.AreEqual(0, await CountDeliveriesAsync());
        Assert.AreEqual(0, await CountBindingsAsync());
        Assert.AreEqual(0, await _dispatcher.ProcessOnceAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task ShutdownCancellation_LeavesLeaseForRecoveryWithoutDeadLettering()
    {
        var task = await CreateReadyTaskAsync();
        await _commands.ApplyCommandAsync(
            WorkspaceId, task.TaskId, TaskCommand.Assign, expectedVersion: 1, agentId: AgentId);
        using var cts = new CancellationTokenSource();
        _fence.BeforeDecisionAsync = (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => _dispatcher.ProcessOnceAsync(cts.Token));

        var outboxId = await GetSingleOutboxIdAsync();
        var cancelled = await _outbox.GetOutboxAsync(outboxId);
        Assert.AreEqual(TaskDispatchOutboxStatuses.Pending, cancelled!.Status);
        Assert.AreEqual(1, cancelled.AttemptCount);
        Assert.IsNotNull(cancelled.LeaseUntilUtc);
        Assert.IsNull(cancelled.LastError);
        Assert.AreEqual(0, await CountDeliveriesAsync());

        _fence.BeforeDecisionAsync = null;
        Assert.AreEqual(
            1,
            await _outbox.RecoverPendingOutboxAsync(cancelled.LeaseUntilUtc!.Value.AddTicks(1)));
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(CancellationToken.None));

        var recovered = await _outbox.GetOutboxAsync(outboxId);
        Assert.AreEqual(TaskDispatchOutboxStatuses.Sent, recovered!.Status);
        Assert.AreEqual(2, recovered.AttemptCount);
        Assert.AreEqual(1, await CountDeliveriesAsync());
    }

    // ── helpers ─────────────────────────────────────────────

    [TestMethod]
    public async Task BackpressureCountsDistinctVerifyingAndBlockedAndResumes()
    {
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(_fabricDb);
        var blocked = await CreateReadyTaskAsync();
        await SetStatusAsync(blocked.TaskId, WorkspaceTaskStatus.Blocked);
        var verifying = (await CreateReadyTaskAsync()).TaskId;
        await _fabricDb.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO pipeline_runs (run_id,graph_id,revision_id,workspace_id,task_id,root_session_id,
                title,status,definition_json,created_by,created_at,updated_at)
            VALUES({verifying},'g','rev',{WorkspaceId},{verifying},'root','flow',0,'null','test',1,1);
            INSERT INTO pipeline_node_runs(run_id,node_id,title,kind,status,approval_gate_mode,updated_at)
            VALUES({verifying},'a','A','subAgent',6,0,1),({verifying},'b','B','subAgent',6,0,1);
            """);
        var coding = await CreateReadyTaskAsync();
        var review = await CreateReadyTaskAsync();
        await _fabricDb.WorkspaceTasks.Where(t => t.TaskId == review.TaskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.TaskType, "review"));
        var options = _provider.GetRequiredService<IOptions<TaskDispatcherOptions>>().Value;
        options.MaxPendingVerificationAndBlockedWip = 2;
        await _commands.ApplyCommandAsync(WorkspaceId, coding.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        await _commands.ApplyCommandAsync(WorkspaceId, review.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(default));
        Assert.AreEqual(WorkspaceTaskStatus.Assigned, (await _store.GetTaskAsync(WorkspaceId, review.TaskId))!.Status);
        Assert.AreEqual(0, (await _outbox.PeekPendingOutboxAsync(DateTimeOffset.UtcNow)).Single().AttemptCount);
        await SetStatusAsync(blocked.TaskId, WorkspaceTaskStatus.Completed);
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(default));
    }

    [TestMethod]
    public async Task OverlappingScopesQueueInOutboxOrder()
    {
        var ids = new List<string>();
        foreach (var path in new[] { "src/ui", "src/UI/pages", "src/ui2" })
        {
            var task = await CreateReadyTaskAsync();
            ids.Add(task.TaskId);
            var plan = System.Text.Json.JsonSerializer.Serialize(new TaskWritePlan("repo", [path], null, null));
            await _fabricDb.WorkspaceTasks.Where(t => t.TaskId == task.TaskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.WritePlanJson, plan));
            await _commands.ApplyCommandAsync(WorkspaceId, task.TaskId, TaskCommand.Assign, 1, agentId: AgentId);
        }
        Assert.AreEqual(2, await _dispatcher.ProcessOnceAsync(default));
        Assert.AreEqual(ids[1], (await _outbox.PeekPendingOutboxAsync(DateTimeOffset.UtcNow)).Single().TaskId);
        await SetStatusAsync(ids[0], WorkspaceTaskStatus.Completed);
        Assert.AreEqual(1, await _dispatcher.ProcessOnceAsync(default));
    }

    private async Task<WorkspaceTask> CreateReadyTaskAsync()
    {
        var task = await _store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = WorkspaceId,
            Title = "Task",
        });
        await SetStatusAsync(task.TaskId, WorkspaceTaskStatus.Ready);
        return task;
    }

    private async Task SetStatusAsync(string taskId, WorkspaceTaskStatus status)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var entity = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId);
        entity.Status = status;
        await db.SaveChangesAsync();
    }

    private async Task<long> GetSingleOutboxIdAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.TaskDispatchOutbox.Select(o => o.Id).SingleAsync();
    }

    private async Task<long> CountDeliveriesAsync()
        => await ExecuteScalarInt64Async("SELECT COUNT(*) FROM message_deliveries");

    private async Task<long> CountBindingsAsync()
        => await ExecuteScalarInt64Async("SELECT COUNT(*) FROM task_execution_bindings");

    private async Task<string> GetSingleDeliveryIdAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.MessageDeliveries.Select(d => d.DeliveryId).SingleAsync();
    }

    private async Task<TaskEventType> GetLastEventTypeAsync(string taskId)
        => (TaskEventType)await ExecuteScalarInt64Async(
            "SELECT event_type FROM task_events WHERE task_id = @taskId ORDER BY sequence DESC LIMIT 1",
            ("@taskId", taskId));

    private async Task<long> ExecuteScalarInt64Async(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters)
        {
            cmd.Parameters.AddWithValue(p.Name, p.Value ?? DBNull.Value);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    // ── Message Fabric 测试替身 ─────────────────────────────

    private static WorkspaceAgentDto Agent(string agentId) => new(
        AgentId: agentId,
        Name: agentId,
        Description: null,
        DisplayName: agentId,
        AvatarId: null,
        AvatarUrl: null,
        SourceTemplateId: "global:general-assistant",
        MainSessionId: $"{agentId}-main",
        SystemPromptOverride: null,
        PreferredProviderId: null,
        PreferredModelId: null,
        IsEnabled: true,
        IsFrozen: false,
        CreatedAt: DateTimeOffset.UtcNow,
        UpdatedAt: DateTimeOffset.UtcNow);

    private sealed class RecordingWorkspaceAgentCatalog(params WorkspaceAgentDto[] agents) : IWorkspaceAgentCatalog
    {
        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(
            string workspaceId,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WorkspaceAgentDto>>(agents);
    }

    private sealed class RecordingInternalEventBus : IInternalEventBus
    {
        public Task PublishAsync(InternalEvent evt, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IEventSubscriptionHandle> SubscribeAsync(
            string eventTypePattern,
            Func<InternalEvent, Task> handler,
            CancellationToken ct = default)
            => Task.FromResult<IEventSubscriptionHandle>(new RecordingSubscriptionHandle(eventTypePattern));

        public Task UnsubscribeAsync(IEventSubscriptionHandle handle) => Task.CompletedTask;
    }

    private sealed class RecordingSubscriptionHandle(string eventTypePattern) : IEventSubscriptionHandle
    {
        public string SubscriptionId { get; } = Guid.NewGuid().ToString("N");
        public string EventTypePattern { get; } = eventTypePattern;
        public bool IsActive { get; private set; } = true;

        public void Dispose()
        {
            IsActive = false;
        }
    }

    private sealed class ControlledMessageSystem(IMessageSystem inner) : IMessageSystem
    {
        public int FailuresRemaining { get; set; }

        public Task<MessageSendResult> SendAsync(MessageEnvelope envelope, CancellationToken ct = default)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("synthetic send failure");
            }

            return inner.SendAsync(envelope, ct);
        }
    }

    private sealed class ControlledWorkAdmissionFence : IWorkAdmissionFence
    {
        public Func<WorkAdmissionFenceInput, CancellationToken, Task>? BeforeDecisionAsync { get; set; }

        public async Task<WorkAdmissionDecision> EvaluateAsync(
            WorkAdmissionFenceInput input,
            CancellationToken ct = default)
        {
            if (BeforeDecisionAsync is not null)
            {
                await BeforeDecisionAsync(input, ct);
            }

            return WorkAdmissionDecision.Allow(
                DecisionCode.AllowedUserDirect,
                reason: "Controlled test fence allowed dispatch.");
        }
    }
}
