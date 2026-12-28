using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingPlatform")]
public sealed class StageCrewReclaimTests
{
    private const string Ws = "default", User = "writer";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("stage-crew-");
    private readonly ServiceProvider services = new ServiceCollection().BuildServiceProvider();
    private AvatarCatalogTestFixture avatar = null!;
    private readonly OutboxCommitSignal commits = new();
    private readonly StageModelFixture model = new();
    private PlatformDbContextFactory factory = null!;
    private TaskCrewAgentService crew = null!;
    private StageAgents agents = null!;
    private TaskStageService stages = null!;
    private StageAutonomousSchedulerWorker scheduler = null!;
    private string task = null!;

    private sealed class StageModelFixture : IStagePool, IStageModelHealth, IModelPoolResolver, IStageExecutor
    {
        internal readonly List<TaskStage> Calls = [];
        internal bool Resident;
        internal Exception? Failure;
        public string SourceKind => "cli";
        private readonly ModelPool pool = new()
        {
            PoolId = "pool_coding", Name = "test", AllowCodeWrite = true,
            Members = [new() { MemberId = "first", SourceKind = "cli", ProviderId = "local", ModelId = "pro" },
                new() { MemberId = "second", SourceKind = "cli", ProviderId = "local", ModelId = "fallback" }]
        };

        public Task<FleetAgentStatus[]> ListAsync(string ws, string id, string user, CancellationToken ct) =>
            Task.FromResult<FleetAgentStatus[]>(Resident ?
                [new("local", "local", "Resident", "idle", null, null, null, null, [], null, "codex", "pro", null, null)
                    { Online = true, ProviderId = "local" }] : []);
        public Task<bool> AvailableAsync(UnifiedModel model, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<ModelPool>> ListAsync(string ws, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ModelPool>>([pool]);
        public Task<ResolvedModelPool?> ResolveAsync(string ws, string id, CancellationToken ct) =>
            Task.FromResult(id == pool.PoolId ? ModelPoolRules.Expand(pool, pool.Members.Select(m =>
                new UnifiedModel("cli", "local", m.ModelId, "", "", true, [], 4, 4, [])).ToArray()) : null);

        public Task<string> RunAsync(StageTurn turn, CancellationToken ct)
        {
            Calls.Add(turn.Stage);
            if (Calls.Count == 1 && Failure != null) throw Failure;
            using var prompt = JsonDocument.Parse(turn.Prompt.Split('\n')[^1]);
            var items = prompt.RootElement.GetProperty("checks").EnumerateArray().Select(c =>
                new StageCheckInput(c.GetProperty("itemId").GetString()!, true, "fixture evidence")).ToArray();
            return Task.FromResult(JsonSerializer.Serialize(new { items }));
        }
    }

    [TestInitialize]
    public async Task Init()
    {
        var paths = PuddingDataPaths.FromRoot(root.FullName);
        factory = new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(root.FullName, "stage.db")};Pooling=False").Options, commits);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        db.WorkspaceMembers.Add(new() { Workspace = await db.Workspaces.SingleAsync(x => x.WorkspaceId == Ws),
            AccessLevel = WorkspaceAccessPolicy.Write, User = new() { UserId = User, Username = User, Email = "writer@example.test" } });
        await db.SaveChangesAsync();
        var card = await new SqliteWorkspaceTaskStore(factory).CreateTaskAsync(new() { WorkspaceId = Ws, Title = "test", CreatedBy = User });
        task = card.TaskId;
        stages = new(factory, model, new(model, model));
        await stages.BindAsync(Ws, task, new(User, true), new() { TemplateId = "docs_lightweight",
            ExpectedTaskVersion = card.Version, AutoStart = true }, true, default);

        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        avatar = new();
        var avatars = avatar.Catalog;
        var files = new WorkspaceAgentFileService(paths, new(paths, avatars, NullLogger<AgentTemplateFileService>.Instance),
            avatars, scopes, NullLogger<WorkspaceAgentFileService>.Instance);
        var trees = new TaskCrewWorktrees(paths, new WorkspaceIsolationManager());
        crew = new(files, scopes, factory, Mock.Of<IExecutionControlService>(), trees, NullLogger<TaskCrewAgentService>.Instance);
        var cli = new Mock<ISystemCliDiscovery>();
        cli.Setup(x => x.Scan()).Returns([new("codex", "Codex", true, "fixture", "node")]);
        var providers = new CliProviderService(paths, cli.Object);
        await providers.SaveAsync(null, new() { ProviderId = "local", Driver = "codex", Name = "Test", IsEnabled = true,
            Models = [new() { ModelId = "pro", Name = "pro" }, new() { ModelId = "fallback", Name = "fallback" }] });
        var repo = root.CreateSubdirectory("repo").FullName;
        await WorkflowMergeQueue.MergeRepository.ReadAsync(repo, default, "init", "-b", "local");
        await WorkflowMergeQueue.MergeRepository.ReadAsync(repo, default, "commit", "--allow-empty", "-m", "initial");
        var roots = new Mock<IWorkspaceProjectRootResolver>();
        roots.Setup(x => x.TryGetConfiguredProjectBasePath(Ws)).Returns(repo);
        agents = new(crew, providers);
        scheduler = new(factory, stages, new StageExecution([model], roots.Object, trees, model, agents),
            NullLogger<StageAutonomousSchedulerWorker>.Instance);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        scheduler?.Dispose();
        avatar?.Dispose();
        await services.DisposeAsync();
        foreach (var file in root.EnumerateFiles("*", new EnumerationOptions
                     { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (file.IsReadOnly) file.IsReadOnly = false;
        root.Delete(true);
    }

    private async Task<StageRoom> RunOnce(int round = 1)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await scheduler.ScanAsync(timeout.Token);
        while (true)
        {
            var room = await stages.RoomAsync(Ws, task, User, timeout.Token);
            if (room.Stages[0].Status != "running" || room.Stages[0].Round != round) return room;
            await Task.Delay(40, timeout.Token);
        }
    }

    private async Task<bool> Reconcile()
    {
        using var worker = new TaskCrewReclaimer(factory, crew, NullLogger<TaskCrewReclaimer>.Instance, commits);
        return await worker.ProcessOnceAsync(default);
    }

    private Task<StageRoom> Room() => stages.RoomAsync(Ws, task, User, default);

    private async Task<StageTurn> Prepare()
    {
        var step = await stages.ActAsync(Ws, task, (await Room()).Stages[0].StageId,
            new(User, true), "stage_dispatch", new(), default);
        var turn = new StageTurn(Ws, User, step, root.FullName, "", [], false);
        await agents.PrepareAsync(turn, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await commits.WaitForCrewAsync(timeout.Token); // consume the spawn hint
        return turn;
    }

    private async Task<int> Pending()
    {
        await using var db = factory.CreateDbContext();
        return await db.Database.SqlQuery<int>($"SELECT count(*) Value FROM task_stage_reclaims").SingleAsync();
    }

    [TestMethod]
    public async Task FiveChecksAdvanceOnceAndReclaimAfterCommit()
    {
        var room = await RunOnce();
        var step = room.Stages[0];
        Assert.AreEqual("passed", step.Status, step.WaitingReason);
        Assert.AreEqual("ready", room.Stages[1].Status);
        Assert.HasCount(5, room.ChecklistsByStageId[step.StageId].Where(x => x.Checked));
        Assert.HasCount(1, model.Calls);
        await using var db = factory.CreateDbContext();
        Assert.AreEqual("released", (await db.AgentExecutionReservations.SingleAsync()).Status);
        Assert.IsNull((await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);
        Assert.IsFalse(await Reconcile());
        Assert.IsNotNull((await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);
        Assert.IsFalse(await Reconcile());
        Assert.AreEqual(1, await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed"));
        Assert.AreEqual(0, await Pending());
    }

    [TestMethod]
    public async Task FailureKeepsOriginalReasonAndRetriesWithoutStoppingAnotherReservation()
    {
        model.Failure = new StageException("stage.worktree_changed");
        var step = (await RunOnce()).Stages[0];
        Assert.AreEqual("blocked", step.Status);
        Assert.AreEqual("stage.worktree_changed", step.WaitingReason);
        Assert.HasCount(1, model.Calls);
        await using var db = factory.CreateDbContext();
        Assert.AreEqual("released", (await db.AgentExecutionReservations.SingleAsync()).Status);
        var other = new AgentExecutionReservationEntity
        {
            WorkspaceId = Ws, AgentId = step.AgentId!, TaskId = "other", OwnerId = "another-owner",
            ReservationId = "another-run", LeaseUntilUtc = DateTimeOffset.UtcNow.AddHours(1)
        };
        db.AgentExecutionReservations.Add(other);
        await db.SaveChangesAsync();
        Assert.IsTrue(await Reconcile());
        Assert.AreEqual("StopUnconfirmed", await db.Database.SqlQuery<string>(
            $"SELECT last_error Value FROM task_stage_reclaims WHERE attempts=1").SingleAsync());
        Assert.AreEqual("stage.worktree_changed", (await Room()).Stages[0].WaitingReason);
        await db.Entry(other).ReloadAsync();
        Assert.AreEqual("active", other.Status);
        Assert.IsTrue(await crew.ReadCallerAsync(Ws, step.AgentId!, default) is { IsFrozen: false, ReclaimedAtUtc: null });

        other.Status = "released";
        other.ReleasedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        Assert.IsFalse(await Reconcile());
        Assert.IsNotNull((await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);
        Assert.AreEqual(0, await Pending());
        Assert.HasCount(1, model.Calls);
    }

    [TestMethod]
    public async Task FailoverReclaimsOldRunWhileNewReservationIsStillActive()
    {
        model.Failure = new StageInfrastructureException("rate_limited");
        var next = (await RunOnce()).Stages[0];
        var old = model.Calls.Single();
        Assert.AreEqual("running", next.Status, next.WaitingReason);
        Assert.AreEqual(2, next.Round);
        Assert.AreNotEqual(old.RunId, next.RunId);
        Assert.AreNotEqual(old.AgentId, next.AgentId);
        await agents.PrepareAsync(new(Ws, User, next, root.FullName, "", [], false), default);
        Assert.IsFalse(await Reconcile());
        Assert.IsNotNull((await crew.ReadCallerAsync(Ws, old.AgentId!, default))!.ReclaimedAtUtc);
        Assert.IsNull((await crew.ReadCallerAsync(Ws, next.AgentId!, default))!.ReclaimedAtUtc);
        await using var db = factory.CreateDbContext();
        Assert.AreEqual("rate_limited", (await db.AgentExecutionReservations.AsNoTracking()
            .SingleAsync(r => r.ReservationId == old.RunId)).ReleaseReason);
        Assert.AreEqual(next.RunId, (await db.AgentExecutionReservations.AsNoTracking().SingleAsync(r => r.Status == "active")).ReservationId);
        var passed = await RunOnce(2);
        Assert.AreEqual("passed", passed.Stages[0].Status, passed.Stages[0].WaitingReason);
        Assert.AreEqual("ready", passed.Stages[1].Status);
        CollectionAssert.AreEqual(new[] { old.RunId, next.RunId }, model.Calls.Select(x => x.RunId).ToArray());
        Assert.IsFalse(await Reconcile());
        Assert.IsEmpty(await crew.ListAsync(Ws, task, false, default));
        Assert.IsFalse(await db.AgentExecutionReservations.AnyAsync(r => r.Status == "active"));
    }

    [TestMethod]
    public async Task RolledBackTransactionCannotReclaimAndCommittedRollbackSurvivesLostAcknowledgement()
    {
        var turn = await Prepare();
        var step = turn.Stage;
        await using var db = factory.CreateDbContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await StageStorage.Save(db, Ws, step with { Status = "blocked" }, User, [], default);
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        Assert.AreEqual(0, await Pending());
        Assert.IsFalse(await Reconcile());
        Assert.AreEqual("active", (await db.AgentExecutionReservations.AsNoTracking().SingleAsync()).Status);
        Assert.IsNull((await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);

        var reset = await stages.ActAsync(Ws, task, step.StageId, new(User, true), "stage_rollback", new()
        {
            ExpectedTaskVersion = (await Room()).Task.Version, TargetStageKey = "research", Reason = "retry"
        }, default);
        Assert.IsNull(reset.RunId);
        Assert.IsNull(reset.AgentId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await commits.WaitForCrewAsync(timeout.Token);
        Assert.AreEqual(1, await Pending());
        // Crash after the manifest/event write but before the queue acknowledgement.
        Assert.IsNull(await agents.ReleaseAsync(turn));
        var at = (await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc;
        Assert.IsNotNull(at);
        Assert.IsFalse(await Reconcile());
        Assert.AreEqual(at, (await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);
        Assert.AreEqual(0, await Pending());
        Assert.AreEqual(1, await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed"));
    }

    [TestMethod]
    public async Task ExpiredLeaseAndWrongStageCannotBypassOwnership()
    {
        var turn = await Prepare();
        await using var db = factory.CreateDbContext();
        var reservation = await db.AgentExecutionReservations.SingleAsync();
        reservation.Status = "expired";
        reservation.ReleasedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        Assert.IsFalse(await Reconcile());
        Assert.IsNull((await crew.ReadCallerAsync(Ws, turn.Stage.AgentId!, default))!.ReclaimedAtUtc);
        Assert.AreEqual("passed", (await RunOnce()).Stages[0].Status);
        await db.Database.ExecuteSqlAsync($"UPDATE task_stage_reclaims SET stage='different'");
        Assert.IsTrue(await Reconcile());
        Assert.IsNull((await crew.ReadCallerAsync(Ws, turn.Stage.AgentId!, default))!.ReclaimedAtUtc);
        await db.Database.ExecuteSqlAsync($"UPDATE task_stage_reclaims SET stage={turn.Stage.StageId}");
        Assert.IsFalse(await Reconcile());
        Assert.IsNotNull((await crew.ReadCallerAsync(Ws, turn.Stage.AgentId!, default))!.ReclaimedAtUtc);
        Assert.HasCount(1, model.Calls);
    }

    [TestMethod]
    public async Task StopBeforePreparationDoesNotPollButLateSpawnStillReclaims()
    {
        var step = await stages.ActAsync(Ws, task, (await Room()).Stages[0].StageId,
            new(User, true), "stage_dispatch", new(), default);
        await stages.ActAsync(Ws, task, step.StageId, new(User, true), "stage_rollback", new()
        {
            ExpectedTaskVersion = (await Room()).Task.Version, TargetStageKey = "research", Reason = "retry"
        }, default);
        Assert.IsFalse(await Reconcile());
        Assert.IsFalse(await Reconcile());
        await using var db = factory.CreateDbContext();
        Assert.AreEqual("AwaitingSpawn", await db.Database.SqlQuery<string>(
            $"SELECT last_error Value FROM task_stage_reclaims WHERE attempts=1").SingleAsync());
        await agents.PrepareAsync(new(Ws, User, step, root.FullName, "", [], false), default);
        Assert.IsFalse(await Reconcile());
        Assert.AreEqual(0, await Pending());
        Assert.IsNotNull((await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);
    }

    [TestMethod]
    public async Task ExplicitStopReleasesOldCrewAndResumeUsesFreshRun()
    {
        await using var db = factory.CreateDbContext();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        var turn = await Prepare();
        var check = (await Room()).ChecklistsByStageId[turn.Stage.StageId][0];
        await stages.ActAsync(Ws, task, turn.Stage.StageId, new(turn.Stage.AgentId!), "stage_update_checklist",
            new() { Items = [new(check.ItemId, true, "old evidence")] }, default);
        var commands = new TaskCommandService(new SqliteWorkspaceTaskStore(factory), factory);
        var stopped = await commands.StopAsync(Ws, task, (await Room()).Task.Version, User, default);
        Assert.AreEqual(WorkspaceTaskStatus.Blocked, stopped.Status);
        Assert.IsFalse((await Room()).ChecklistsByStageId[turn.Stage.StageId].Any(c => c.Checked || c.Evidence != null));
        Assert.IsFalse(await Reconcile());
        Assert.IsNotNull((await crew.ReadCallerAsync(Ws, turn.Stage.AgentId!, default))!.ReclaimedAtUtc);
        var resumed = await commands.ApplyCommandAsync(Ws, task, TaskCommand.Resume, stopped.Version, updatedBy: User);
        Assert.IsFalse(resumed.AutoDispatchEnabled);
        await stages.ActAsync(Ws, task, turn.Stage.StageId, new(User, true), "stage_dispatch", new(), default);
        var step = (await RunOnce()).Stages[0];
        Assert.AreEqual("passed", step.Status, step.WaitingReason);
        Assert.AreNotEqual(turn.Stage.RunId, step.RunId);
        Assert.HasCount(1, model.Calls);
        Assert.IsFalse(await Reconcile());
        Assert.IsEmpty(await crew.ListAsync(Ws, task, false, default));
    }

    [TestMethod]
    public async Task DifferentRunInManifestIsNeverReclaimed()
    {
        var step = (await RunOnce()).Stages[0];
        var saved = (await crew.ReadCallerAsync(Ws, step.AgentId!, default))!;
        var path = Path.Combine(PuddingDataPaths.FromRoot(root.FullName).AgentInstanceRoot(step.AgentId!), "manifest.json");
        await AtomicFileWriter.WriteJsonAsync(path, saved with
            { Crew = saved.Crew! with { StageRunId = "other" } }, JsonSerializerOptions.Web);
        Assert.IsTrue(await Reconcile());
        Assert.IsTrue(await crew.ReadCallerAsync(Ws, step.AgentId!, default) is { IsFrozen: false, ReclaimedAtUtc: null });
        await using var db = factory.CreateDbContext();
        Assert.AreEqual("OwnershipMismatch", await db.Database.SqlQuery<string>(
            $"SELECT last_error Value FROM task_stage_reclaims").SingleAsync());
        await AtomicFileWriter.WriteJsonAsync(path, saved, JsonSerializerOptions.Web);
        Assert.IsFalse(await Reconcile());
        Assert.AreEqual(0, await Pending());
    }

    [TestMethod]
    public async Task InterruptedReclaimRepairsMissingReceiptWithoutRedispatch()
    {
        var step = (await RunOnce()).Stages[0];
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_receipt BEFORE INSERT ON event_outbox WHEN NEW.kind='agent.reclaimed'
            BEGIN SELECT RAISE(ABORT,'interrupted'); END;
            """);
        Assert.IsTrue(await Reconcile());
        Assert.AreEqual(1, await Pending());
        var at = (await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc;
        Assert.IsNotNull(at);
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "agent.reclaimed"));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_receipt");
        Assert.IsFalse(await Reconcile());
        Assert.AreEqual(0, await Pending());
        Assert.AreEqual(at, (await crew.ReadCallerAsync(Ws, step.AgentId!, default))!.ReclaimedAtUtc);
        Assert.AreEqual(1, await db.EventOutbox.CountAsync(e => e.Kind == "agent.reclaimed"));
        Assert.AreEqual("passed", (await Room()).Stages[0].Status);
        Assert.HasCount(1, model.Calls);
    }

    [TestMethod]
    public async Task ResidentIsReleasedWithoutReclaim()
    {
        model.Resident = true;
        var paths = PuddingDataPaths.FromRoot(root.FullName);
        await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile(Ws, "local"),
            new WorkspaceAgentRef { AgentInstanceId = "local", WorkspaceId = Ws, IsEnabled = true }, JsonSerializerOptions.Web);
        await AtomicFileWriter.WriteJsonAsync(Path.Combine(paths.AgentInstanceRoot("local"), "manifest.json"),
            new AgentInstanceManifest { AgentInstanceId = "local", WorkspaceId = Ws, Lifecycle = "Resident",
                TemplateId = "general-assistant", IsEnabled = true, CliModelId = "pro" }, JsonSerializerOptions.Web);
        var step = (await RunOnce()).Stages[0];
        Assert.AreEqual("passed", step.Status, step.WaitingReason);
        Assert.IsFalse(step.TaskBound);
        Assert.AreEqual("local", step.AgentId);
        Assert.HasCount(1, model.Calls);
        Assert.AreEqual(0, await Pending());
        Assert.IsFalse(await Reconcile());
        Assert.IsTrue(await crew.ReadCallerAsync(Ws, "local", default) is { IsEnabled: true, ReclaimedAtUtc: null });
        await using var db = factory.CreateDbContext();
        Assert.AreEqual("released", (await db.AgentExecutionReservations.SingleAsync()).Status);
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "agent.reclaimed" || e.Kind == "agent.spawned"));
    }
}
