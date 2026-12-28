using System.Collections.Immutable;
using System.Diagnostics;
using PuddingPlatform.Services.Eventing;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Tasks;
using PuddingReviews;
using PuddingReviews.Contracts;

namespace PuddingPlatformTests.Services.Tasks;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingPlatform")]
public sealed partial class TaskGateWorkerTests : IReviewExecutor, ITaskGateTestProcess, IOptionsMonitor<TaskGateOptions>
{
    private DirectoryInfo _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private readonly List<ReviewInputSnapshot> _inputs = [];
    private readonly List<TaskGatePolicy> _policies = [];
    private bool _real;
    private int _faults;
    private int _calls;
    private bool _missingCitation;
    private const string TestName = "Sample.Boundary.Rejects";
    public TaskGateOptions CurrentValue => new()
    {
        Cards = _policies.ToArray(), PipelineWorkers = _parallelCrew ? 4 : 1,
        WorkflowCapabilities = ["plan", "file_read", "list_dir", "file_patch", "file_write", "review"],
        ParallelismPerWorkspace = !_parallelCrew && _policies.Any(p => p.Workflow != null) ? 1 : 2
    };
    public TaskGateOptions Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<TaskGateOptions, string?> listener) => null;

    [TestInitialize]
    public async Task Initialize()
    {
        _root = Directory.CreateTempSubdirectory("task-gate-tests-");
        _factory = new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={_root.FullName}/gates.db;Pooling=False;Default Timeout=15").Options);
        await using var db = _factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        db.Workspaces.Add(new() { WorkspaceId = "ws", Team = new TeamEntity { TeamId = "team" } });
        db.AppUsers.Add(new() { UserId = "approver", Username = "approver", Email = "a", UserType = UserType.Admin });
        db.ExecutionBudgetAccounts.Add(new() { AccountId = "budget", WorkspaceId = "ws", AgentId = "reviewer",
            SessionId = "blank", RootId = "test" });
        await db.SaveChangesAsync();
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var file in _root.EnumerateFiles("*", SearchOption.AllDirectories))
            if (file.IsReadOnly) file.IsReadOnly = false;
        _root.Delete(true);
    }

    private async Task<string> GitAsync(string path, params string[] args)
    {
        using var stream = new MemoryStream();
        var code = await GateProcess.ExecuteAsync("git", path, stream, default,
            ["-c", "user.name=Fixture", "-c", "user.email=fixture@invalid", "-c", "commit.gpgsign=false",
             "-c", "core.hooksPath=/dev/null", .. args]);
        Assert.AreEqual(0, code);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray()).Trim();
    }

    private async Task DeliverAsync(TaskGatePolicy policy, bool weak)
    {
        var path = policy.Worktree;
        File.WriteAllText(Path.Combine(path, "Boundary.cs"), $$"""
            using Microsoft.VisualStudio.TestTools.UnitTesting;
            namespace Sample;
            [TestClass] public class Boundary {
              static bool OK(int x) => x < 10;
              [TestMethod] public void Rejects() => Assert.IsFalse(OK({{(weak ? 11 : 10)}}), "boundary violation");
            }
            """);
        await GitAsync(path, "add", "Boundary.cs");
        await GitAsync(path, "commit", "-m", "delivery");
    }

    private async Task<TaskGatePolicy> CardAsync(string id = "one", bool weak = false, bool submit = true, bool reserve = false, bool workflow = false)
    {
        var path = _root.CreateSubdirectory(id).FullName;
        await GitAsync(path, "init");
        // Keep fixture bytes identical to the controlled reader on Windows and Linux.
        await GitAsync(path, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(path, "Sample.csproj"), """
            <Project Sdk="MSTest.Sdk/4.0.1"><PropertyGroup>
            <TargetFramework>net10.0</TargetFramework><UseVSTest>true</UseVSTest>
            </PropertyGroup></Project>
            """);
        await GitAsync(path, "add", "Sample.csproj");
        await GitAsync(path, "commit", "-m", "base");
        var policy = new TaskGatePolicy
        {
            WorkspaceId = "ws", TaskId = id, AuthorId = "writer", Worktree = path,
            BaseCommit = await GitAsync(path, "rev-parse", "HEAD"), Image = "sdk@sha256:" + new string('a', 64),
            ReviewerAgentId = "reviewer", ReviewActorId = "review-owner", BudgetAccountId = "budget",
            Checks = [new() { Id = "bounds", Project = "Sample.csproj", Tests = [TestName], Paths = ["Boundary.cs"],
                Mutation = new() { File = "Boundary.cs", Before = "x < 10", After = "x <= 10",
                    Test = TestName, Assertion = "boundary violation" } },
                new() { Id = "other", Project = "Other.csproj", Tests = ["Other.Name"], Paths = ["Other/"] }]
        };
        _policies.Add(policy);
        if (workflow)
        {
            policy.Workflow = new() { Deadline = DateTimeOffset.UtcNow.AddHours(1) };
            if (_parentCardId != null)
            {
                policy.TaskId = await SplitChildAsync(id, _parentCardId);
                return policy;
            }
            await using var setup = _factory.CreateDbContext();
            setup.WorkspaceTasks.Add(new() { TaskId = id, WorkspaceId = "ws", Title = id,
                AcceptanceCriteria = "reject overflow\ninclude boundary test", Status = WorkspaceTaskStatus.Ready, Version = 1 });
            await setup.SaveChangesAsync();
            return policy;
        }
        await DeliverAsync(policy, weak);
        await using var db = _factory.CreateDbContext();
        var task = new WorkspaceTaskEntity { TaskId = id, WorkspaceId = "ws", Title = id,
            Description = "self-assessment must not be disclosed", AcceptanceCriteria = "reject overflow\ninclude boundary test",
            Status = WorkspaceTaskStatus.InProgress, ActiveAssignmentId = "a-" + id, Version = 1 };
        db.WorkspaceTasks.Add(task);
        db.TaskAssignmentAttempts.Add(new() { AttemptId = task.ActiveAssignmentId, TaskId = id, WorkspaceId = "ws",
            AgentId = "writer", Status = AssignmentAttemptStatus.InProgress, ActiveAtUtc = DateTimeOffset.UtcNow });
        if (reserve) db.AgentExecutionReservations.Add(new() { ReservationId = "res-" + id, WorkspaceId = "ws", TaskId = id,
            AgentId = "writer", Status = "active", LeaseUntilUtc = DateTimeOffset.UtcNow.AddHours(1) });
        await db.SaveChangesAsync();
        await BindAsync(policy);
        if (submit) await SubmitAsync(id);
        return policy;
    }

    private async Task BindAsync(TaskGatePolicy policy)
    {
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == policy.TaskId);
        var id = task.ActiveAssignmentId!;
        task.Status = WorkspaceTaskStatus.InProgress;
        (await db.TaskAssignmentAttempts.SingleAsync(a => a.AttemptId == id)).Status = AssignmentAttemptStatus.InProgress;
        var end = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
        db.TaskExecutionBindings.Add(new() { TaskId = policy.TaskId, AssignmentId = id, DeliveryId = "d-" + id,
            Worktree = policy.Worktree, ExecutionId = "r-" + id, StartedAtUtc = DateTimeOffset.UtcNow.AddHours(-2) });
        db.ChatExecutionCommands.Add(new() { CommandId = "c-" + id, WorkspaceId = "ws", BatchId = "b-" + id,
            SessionId = "secret-chat-" + id, AgentInstanceId = "writer", Status = "succeeded", CompletedAt = end });
        db.ExecutionRuns.Add(new() { RunId = "r-" + id, CommandId = "c-" + id, ConversationId = "secret-chat-" + id,
            Attempt = 1, Status = "succeeded", CompletedAt = end });
        await db.SaveChangesAsync();
    }

    private async Task<string> SubmitAsync(string id, string summary = "private-author-claim")
    {
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == id);
        var agent = new TaskAgentCommandService(_factory, new ManualAlwaysAllowFence());
        var result = await agent.ApplyDispositionAsync(new()
        {
            TaskId = id, WorkspaceId = "ws", AgentId = "writer", ExpectedVersion = task.Version,
            AssignmentId = task.ActiveAssignmentId!, ExecutionId = "r-" + task.ActiveAssignmentId,
            Disposition = "completed", ResultSummary = summary
        });
        return result.GateRunId!;
    }

    private TaskCompletionSettlementService Compensation() => new(_factory, null!,
        Options.Create(new CompletionSettlementOptions()), TimeProvider.System, NullLogger<TaskCompletionSettlementService>.Instance);

    private async Task TickAsync(TaskGatePolicy policy, PuddingPlatform.Services.Pipelines.SqliteTaskPipelineService? pipeline = null)
    {
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlAsync($"UPDATE gate_runs SET next_attempt_utc=datetime('now','-1 second') WHERE target_id={policy.TaskId}");
        using var worker = new TaskGateWorker(_factory, this, Compensation(), new(this),
            new ReviewJobStore(_factory), NullLogger<TaskGateWorker>.Instance, pipeline);
        await worker.ProcessAsync(policy, default);
    }

    private async Task ReviewAsync()
    {
        var store = new ReviewJobStore(_factory);
        var coordinator = new ReviewJobCoordinator(store, new ReviewEvidenceReader(new(_factory), null!, _factory), this);
        var result = await new ReviewJobWorker(store, coordinator).RunBatchAsync(10, TimeSpan.FromMinutes(2));
        Assert.IsGreaterThan(0, result.Executed, await StatesAsync());
    }

    private async Task<string> StatesAsync()
    {
        await using var db = _factory.CreateDbContext();
        return string.Join(",", await db.Database.SqlQueryRaw<string>(
            "SELECT status||':'||coalesce(failure_code,'') AS Value FROM gate_runs ORDER BY delivery_revision").ToListAsync());
    }

    public ValueTask<ReviewModelResult> ReviewAsync(ReviewInputSnapshot snapshot, string attemptId, CancellationToken ct = default)
    {
        _inputs.Add(snapshot);
        var rows = snapshot.Criteria.Select(c => new ReviewCriterionOutcome(c.CriterionId,
            CriterionOutcomeValue.Supported, _missingCitation ? ["checks"] : ["checks", "diff-1"])).ToImmutableArray();
        return ValueTask.FromResult(new ReviewModelResult(ReviewFindingValue.Satisfied, rows, 1, "ok", null,
            snapshot.Key.ObjectiveVersion, snapshot.Key.AcceptanceContractVersion, snapshot.Key.ArtifactSetHash,
            snapshot.PromptVersion, "model", "v1", "response"));
    }

    public async Task<int> ExecuteAsync(string name, string image, string source, string results, string project,
        string filter, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        if (Interlocked.Decrement(ref _faults) >= 0) throw new TimeoutException();
        if (_real)
        {
            // Only this test's generated fixture. Production never invokes a host SDK on the delivery.
            return await GateProcess.ExecuteAsync("dotnet", source, Stream.Null, ct, "test", project,
                "-p:NuGetAudit=false", "--filter", filter, "--logger", "trx;LogFileName=gate.trx", "--results-directory", results);
        }
        if (_missingTest != null)
        {
            if (_missingTest != "missing_trx")
                File.WriteAllText(Path.Combine(results, "gate.trx"), """
                    <TestRun><Results><UnitTestResult testName="Other.Test" outcome="Passed"/></Results>
                    <ResultSummary outcome="Completed"><Counters executed="1" total="1" passed="1" failed="0"/></ResultSummary></TestRun>
                    """);
            return 0;
        }
        var text = await File.ReadAllTextAsync(Path.Combine(source, "Boundary.cs"), ct);
        var fail = text.Contains("x <= 10") && text.Contains("OK(10)");
        File.WriteAllText(Path.Combine(results, "gate.trx"), $$"""
            <TestRun><Results><UnitTestResult testName="{{TestName}}" outcome="{{(fail ? "Failed" : "Passed")}}">
            <Output><ErrorInfo><Message>boundary violation</Message></ErrorInfo></Output></UnitTestResult></Results>
            <ResultSummary outcome="{{(fail ? "Failed" : "Completed")}}"><Counters executed="1" total="1"
            passed="{{(fail ? 0 : 1)}}" failed="{{(fail ? 1 : 0)}}"/></ResultSummary></TestRun>
            """);
        return fail ? 1 : 0;
    }

    [TestMethod]
    [DataRow("实测边界值并记录结果", "review:")]
    [DataRow("真机实测边界值", "returned:device_evidence_missing")]
    public async Task OnlyExplicitDeviceRequirementsBlockAutomatedChecks(string criteria, string expected)
    {
        var card = await CardAsync(submit: false);
        await using var db = _factory.CreateDbContext();
        (await db.WorkspaceTasks.SingleAsync()).AcceptanceCriteria = criteria;
        await db.SaveChangesAsync();
        await SubmitAsync(card.TaskId);
        await TickAsync(card);
        Assert.AreEqual(expected, await StatesAsync());
    }

    [TestMethod]
    public async Task GatePassed_OutboxFailureRollsBackVerifiedTaskAndReceipt()
    {
        var policy = await CardAsync();
        await TickAsync(policy);
        await ReviewAsync();
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_passed BEFORE INSERT ON event_outbox WHEN NEW.kind='gate.passed'
            BEGIN SELECT RAISE(ABORT,'outbox unavailable'); END;
            """);
        await TickAsync(policy);
        var row = await db.WorkspaceTasks.AsNoTracking().SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.InProgress, row.Status);
        Assert.IsNull(row.CompletionReceiptId);
        Assert.IsFalse(await db.TaskEvents.AnyAsync(e => e.EventType == TaskEventType.TaskCompleted));
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "gate.passed" || e.Kind == "task.completed"));
        Assert.AreEqual("queued:tool_fault", await StatesAsync());
    }

    private sealed class CommitProbe : IOutboxCommitSignal
    {
        private readonly OutboxCommitSignal _signal = new();
        public long Timestamp;
        public void Notify()
        {
            Interlocked.Exchange(ref Timestamp, Stopwatch.GetTimestamp());
            _signal.Notify();
        }
        public ValueTask WaitAsync(CancellationToken ct, bool plugin = false) => _signal.WaitAsync(ct, plugin);
    }

    [TestMethod]
    public async Task GatePassed_CommitWakesMatchingRuleWithoutReopeningCompletedCard()
    {
        var policy = await CardAsync();
        await TickAsync(policy);
        await ReviewAsync();
        await using var db = _factory.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var signal = new CommitProbe();
        _factory = new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(db.Database.GetConnectionString()).Options, signal);
        var service = Pipeline(false);
        await service.UpsertTriggerAsync(new()
        {
            WorkspaceId = "ws", GraphId = "gate-check", TriggerId = "on-pass", SourceAdapter = "task_gate",
            EventType = "gate.passed", SourceKind = PuddingPipelineDsl.PipelineTriggerSourceKind.InternalDomain
        });
        var consumer = new PipelineTriggerOutboxConsumer(_factory, service, new());
        await consumer.PollOnceAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        long matchedAt = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "PuddingPlatform.PipelineTriggers",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => Interlocked.Exchange(ref matchedAt, Stopwatch.GetTimestamp())
        };
        ActivitySource.AddActivityListener(listener);
        async Task PumpAsync()
        {
            // A completed review can wake the consumer before the separate settlement commit.
            while (Interlocked.Read(ref matchedAt) == 0)
            {
                await signal.WaitAsync(timeout.Token);
                await consumer.PollOnceAsync(timeout.Token);
            }
        }
        await Task.WhenAll(PumpAsync(), TickAsync(policy));
        var elapsed = Stopwatch.GetElapsedTime(signal.Timestamp, matchedAt);
        Console.WriteLine($"gate.passed commit to match {elapsed.TotalMilliseconds:F2} ms");
        Assert.IsTrue(elapsed.TotalMilliseconds is >= 0 and < 100);
        Assert.AreEqual("[]", await db.Database.SqlQueryRaw<string>(
            "SELECT triggered_runs_json AS Value FROM pipeline_trigger_deliveries WHERE event_type='gate.passed'").SingleAsync());
        Assert.IsEmpty(await service.ListRunsAsync("ws"));
    }

    [TestMethod]
    public async Task RestartAfterQueueDuringChecksAndAfterCommit_OneReceiptAndRelease()
    {
        var card = await CardAsync(reserve: true);
        await using var db = _factory.CreateDbContext();
        var first = await TaskGateQueue.ClaimAsync(db, card, 1, default);
        Assert.IsNotNull(first);
        Assert.IsNull(await TaskGateQueue.ClaimAsync(db, card, 1, default));
        await db.Database.ExecuteSqlRawAsync("UPDATE gate_runs SET lease_until_utc=datetime('now','-1 minute')");
        await TickAsync(card);
        Assert.AreEqual("review:", await StatesAsync());
        Assert.IsFalse(await TaskGateQueue.WriteAsync(_factory, first, _ => throw new Exception("stale"), default));
        // Lose the worker after the A checkpoint and idempotent B enqueue, before releasing its claim.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE gate_runs SET status='running',lease_owner='lost',lease_until_utc=datetime('now','-1 minute')
            """);
        await TickAsync(card);
        Assert.AreEqual(2, _calls);
        Assert.AreEqual(1, await db.ReviewJobs.CountAsync());
        var store = new ReviewJobStore(_factory);
        await store.ClaimAsync(first.JobId, 1, DateTimeOffset.UtcNow.AddMinutes(2), 0);
        await db.Database.ExecuteSqlRawAsync("UPDATE review_jobs SET lease_until=0");
        Assert.AreEqual("verification_queued", (await Compensation().SettleAsync("ws", "one")).Code);
        await ReviewAsync();
        await TickAsync(card);
        Assert.AreEqual("settled:", await StatesAsync());
        await TickAsync(card);
        var task = await db.WorkspaceTasks.SingleAsync();
        Assert.AreEqual(WorkspaceTaskStatus.Completed, task.Status);
        CollectionAssert.AreEqual(new[] { "gate.queued", "gate.check.completed", "gate.review.completed",
            "gate.passed", "task.completed" },
            await db.EventOutbox.Where(e => e.Kind.StartsWith("gate.") || e.Kind == "task.completed")
                .OrderBy(e => e.Sequence).Select(e => e.Kind).ToArrayAsync());
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("""
            SELECT 1 AS Value FROM workspace_tasks t
            WHERE completed_at_utc IS NOT NULL AND NOT EXISTS (
              SELECT 1 FROM task_verified_gates g WHERE g.gate_run_id=t.current_gate_run_id
                AND g.receipt_id=t.completion_receipt_id AND g.status='settled'
                AND g.workspace_id=t.workspace_id AND g.target_id=t.task_id AND g.delivery_revision=t.delivery_revision)
            """).CountAsync());
        Assert.IsNull(task.ActiveAssignmentId);
        Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted &&
            e.CorrelationId == task.CompletionReceiptId));
        Assert.AreEqual(1, await db.TaskAssignmentAttempts.CountAsync(a => a.ReleasedAtUtc != null));
        Assert.AreEqual(1, await db.AgentExecutionReservations.CountAsync(a => a.ReleaseReason == "gate_verified"));
        Assert.Contains("one", await TaskGateStore.VerifiedDeliveriesAsync(db, "ws", ["one"], default));
        Assert.AreEqual(2, _calls);
        Assert.IsNull(_inputs.Single().Key.GoalRunId);
        var input = JsonSerializer.Serialize(_inputs.Single());
        Assert.DoesNotContain("private-author-claim", input);
        Assert.DoesNotContain("secret-chat", input);
        Assert.DoesNotContain("self-assessment", input);
        Assert.Contains("x < 10", _inputs.Single().Evidence.Last().ContentExcerpt!);
    }

    [TestMethod]
    public async Task RealBoundaryMutationSurvives_ReturnsToOriginalAuthor_ThenNewTestKillsIt()
    {
        _real = true;
        var card = await CardAsync(weak: true);
        await TickAsync(card);
        Assert.AreEqual("returned:mutation_survived", await StatesAsync());
        await using var db = _factory.CreateDbContext();
        var outbox = await db.TaskDispatchOutbox.SingleAsync();
        Assert.AreEqual("writer", outbox.AgentId);
        var ticket = TaskDispatchSerialization.Deserialize(outbox.EnvelopePayload).Description!;
        Assert.Contains("mutation_survived", ticket);
        Assert.Contains("trxHash", ticket);
        Assert.AreEqual(0, await db.TaskEvents.CountAsync(e => e.EventType == TaskEventType.TaskCompleted));
        await DeliverAsync(card, false);
        await BindAsync(card);
        await SubmitAsync("one");
        await TickAsync(card);
        await ReviewAsync();
        await TickAsync(card);
        Assert.AreEqual(WorkspaceTaskStatus.Completed, (await db.WorkspaceTasks.SingleAsync()).Status, await StatesAsync());
        Assert.AreEqual(4, _calls);
    }
}
