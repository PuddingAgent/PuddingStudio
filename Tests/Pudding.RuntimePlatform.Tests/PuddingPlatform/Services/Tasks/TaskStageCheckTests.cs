using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Tasks;
using PuddingReviews.Contracts;

namespace PuddingPlatformTests.Services.Tasks;

// Reuse the isolated SQLite, Git, assignment and budget fixtures of the real gate.
public sealed partial class TaskGateWorkerTests
{
    private sealed class StageFixture(string taskId = "one") : ITaskStageCheckProcess, IAgentManagementGrantChecker, IReviewExecutor
    {
        internal readonly ConcurrentQueue<string[]> Calls = new();
        internal readonly ConcurrentQueue<ReviewInputSnapshot> Reviews = new();
        internal bool FailBuild, MissingReport, MissingCitation, Reclaimed, BlockBuild;
        internal Func<Task>? DuringBuild;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<StageExit> RunAsync(string worktree, string[] arguments, string log, CancellationToken ct)
        {
            Calls.Enqueue(arguments);
            if (arguments[0] == "build")
            {
                Started.TrySetResult();
                if (DuringBuild != null) await DuringBuild();
                if (BlockBuild) await Task.Delay(Timeout.Infinite, ct);
                return FailBuild ? new(1, "Boundary.cs(7,4): error CS1002") : new(0, "built");
            }
            if (!MissingReport)
            {
                var folder = arguments[Array.IndexOf(arguments, "--results-directory") + 1];
                var name = arguments[Array.IndexOf(arguments, "--logger") + 1].Split('=')[1];
                await File.WriteAllTextAsync(Path.Combine(folder, name), $"""
                    <TestRun><Results><UnitTestResult testName="{TestName}" outcome="Passed"/></Results>
                    <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0"/></ResultSummary></TestRun>
                    """, ct);
            }
            return new(0, "test output");
        }

        public Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct)
            => Task.FromResult<AgentInstanceManifest?>(new()
            {
                AgentInstanceId = id, WorkspaceId = workspace, Lifecycle = "TaskBound", BoundTaskId = taskId,
                Crew = new("verifier", "builtin", [], "digest", "review-owner"),
                ReclaimedAtUtc = Reclaimed ? DateTimeOffset.UtcNow : null
            });

        public async ValueTask<ReviewModelResult> ReviewAsync(ReviewInputSnapshot snapshot, string attemptId,
            CancellationToken ct = default)
        {
            Reviews.Enqueue(snapshot);
            await Started.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
            var rows = snapshot.Criteria.Select(c => new ReviewCriterionOutcome(c.CriterionId,
                CriterionOutcomeValue.Supported, MissingCitation ? ["delivery"] : ["diff", "checks"])).ToImmutableArray();
            return new(ReviewFindingValue.Satisfied, rows, 1, "independent", null, snapshot.Key.ObjectiveVersion,
                snapshot.Key.AcceptanceContractVersion, snapshot.Key.ArtifactSetHash, snapshot.PromptVersion, "test", "1", "fp");
        }
    }

    private async Task<TaskPost> StagePostAsync(string id = "one", string path = "Boundary.cs")
    {
        var card = await CardAsync(id, submit: false);
        card.Image = "";
        card.Checks[0].Mutation = null;
        await using var db = _factory.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == id);
        task.WritePlanJson = TaskWritePlans.Serialize(new(null, [path], card.Worktree, null));
        await db.SaveChangesAsync();
        return await new TaskDiscussionService(_factory).PostAsAgentAsync("ws", id, "writer",
            new("delivery note", Deliverable: true), default);
    }

    private async Task StageEventAsync(TaskPost post, string task = "one", bool flat = false)
    {
        await using var db = _factory.CreateDbContext();
        var version = await db.WorkspaceTasks.Where(t => t.TaskId == task).Select(t => t.Version).SingleAsync();
        var eventId = Guid.NewGuid().ToString("N");
        await using var tx = await db.Database.BeginTransactionAsync();
        await DomainEventOutboxWriter.AppendAsync(db, new(eventId, "ws", "task.deliverable.posted", "delivery",
            "agent", "writer", task, new()
            {
                ["taskVersion"] = version.ToString(), ["deliverableId"] = post.CommentId,
                ["authorId"] = "writer", ["postedAt"] = post.CreatedAtUtc.ToString("O")
            }, post.CreatedAtUtc), default);
        if (flat)
        {
            var json = GateJson.Serialize(new { workspaceId = "ws", taskId = task, taskVersion = version,
                deliverableId = post.CommentId, authorId = "writer", extra = 42 });
            await db.Database.ExecuteSqlAsync($"UPDATE event_outbox SET payload_json={json} WHERE event_id={eventId}");
        }
        await tx.CommitAsync();
    }

    private async Task PollStageAsync(StageFixture fake, bool enabled = true, int timeout = 30,
        Dictionary<string, string[]>? peerWorktrees = null)
    {
        using var services = new ServiceCollection().AddSingleton(new TaskStageCheckRunner(fake, fake, fake))
            .BuildServiceProvider();
        using var consumer = new TaskStageCheckConsumer(_factory, Options.Create(new TaskStageCheckOptions
        {
            Enabled = enabled, Cards = _policies.ToArray(), TimeoutSeconds = timeout, PeerWorktrees = peerWorktrees ?? new()
        }), services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TaskStageCheckConsumer>.Instance);
        await consumer.PollOnceAsync();
    }

    private async Task<TaskPost> SummaryAsync(string id = "one")
    {
        var page = await new TaskDiscussionService(_factory).ReadAsync("ws", id, null, default);
        return page.Items.Single(p => p.AuthorKind == "system");
    }

    [TestMethod]
    public async Task TaskStageCheck_Disabled_NoTablesOrWork()
    {
        var post = await StagePostAsync();
        await StageEventAsync(post);
        var fake = new StageFixture();
        await PollStageAsync(fake, enabled: false);
        await using var db = _factory.CreateDbContext();
        Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*) Value FROM sqlite_master WHERE name='task_stage_checks'").SingleAsync());
        Assert.IsEmpty(fake.Calls);
        Assert.IsEmpty(fake.Reviews);
        var services = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddTaskGateWorker();
        using var provider = services.BuildServiceProvider();
        Assert.IsFalse(provider.GetRequiredService<IOptions<TaskStageCheckOptions>>().Value.Enabled);
        Assert.IsInstanceOfType<TaskGateContainer>(provider.GetRequiredService<ITaskGateTestProcess>());
    }

    [TestMethod]
    public void TaskStageCheck_HostConfiguration_BindsAllowlistAndKeepsDockerIsolated()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskStageChecks:Enabled"] = "true",
            ["TaskStageChecks:Cards:0:TaskId"] = "one",
            ["TaskStageChecks:Cards:0:Checks:0:Tests:0"] = TestName
        }).Build();
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddTaskGateWorker()
            .BuildServiceProvider();
        var options = services.GetRequiredService<IOptions<TaskStageCheckOptions>>().Value;
        Assert.IsTrue(options.Enabled);
        Assert.AreEqual("one", options.Cards.Single().TaskId);
        Assert.AreEqual(TestName, options.Cards.Single().Checks.Single().Tests.Single());
        Assert.IsInstanceOfType<TaskStageCheckProcess>(services.GetRequiredService<ITaskStageCheckProcess>());
        Assert.IsInstanceOfType<TaskGateContainer>(services.GetRequiredService<ITaskGateTestProcess>());
    }

    [TestMethod]
    public async Task TaskStageCheck_Replay_DeduplicatesAcrossRestartsAndReturnsEvidence()
    {
        var post = await StagePostAsync();
        await StageEventAsync(post);
        await StageEventAsync(post, flat: true);
        var fake = new StageFixture();
        await PollStageAsync(fake);
        await StageEventAsync(post);
        await using var db = _factory.CreateDbContext();
        var before = await db.EventOutbox.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        await PollStageAsync(fake);
        Assert.HasCount(2, fake.Calls);
        Assert.HasCount(2, fake.Reviews);
        Assert.AreEqual("build", fake.Calls.First()[0]);
        Assert.Contains("FullyQualifiedName=" + TestName, fake.Calls.Last());
        var first = fake.Reviews.First();
        Assert.AreEqual("review-owner", first.ActorId);
        Assert.AreEqual("budget", first.BudgetAccountId);
        Assert.AreEqual("delivery note", first.FindEvidence("delivery")!.ContentExcerpt);
        Assert.Contains("Boundary.cs", first.FindEvidence("diff")!.ContentExcerpt!);
        Assert.IsTrue(first.Criteria.Any(c => c.Text == "reject overflow"));
        Assert.DoesNotContain("secret-chat", GateJson.Serialize(first));
        Assert.DoesNotContain("self-assessment", GateJson.Serialize(first));
        Assert.Contains("test/bounds passed=True", fake.Reviews.Last().FindEvidence("checks")!.ContentExcerpt!);
        var reply = await SummaryAsync();
        Assert.AreEqual(post.CommentId, reply.ReplyTo);
        Assert.IsNull(reply.Mention);
        Assert.Contains("交付预检通过", reply.Content);
        using var json = JsonDocument.Parse(reply.Content.Split("\n\n").Last());
        Assert.IsTrue(json.RootElement.GetProperty("summary").GetProperty("passed").GetBoolean());
        Assert.IsNull((await db.WorkspaceTasks.SingleAsync()).CurrentGateRunId);
        Assert.AreEqual(WorkspaceTaskStatus.InProgress, (await db.WorkspaceTasks.SingleAsync()).Status);
        var after = await db.EventOutbox.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        Assert.AreEqual(GateJson.Serialize(before), GateJson.Serialize(after));
    }

    [TestMethod]
    public async Task TaskStageCheck_BuildFailure_ReplyMentionsOriginalAuthorWithLog()
    {
        var post = await StagePostAsync();
        await StageEventAsync(post, flat: true);
        var fake = new StageFixture { FailBuild = true };
        await PollStageAsync(fake);
        var reply = await SummaryAsync();
        Assert.AreEqual("writer", reply.Mention);
        Assert.AreEqual(post.CommentId, reply.ReplyTo);
        Assert.Contains("Boundary.cs(7,4): error CS1002", reply.Content);
        Assert.Contains("bounds.build.log", reply.Content);
        Assert.Contains("交付预检未通过", reply.Content);
        Assert.HasCount(1, fake.Calls);
        Assert.HasCount(1, fake.Reviews);
    }

    [TestMethod]
    public async Task TaskStageCheck_ZeroExitWithoutTrx_CannotPass()
    {
        await StageEventAsync(await StagePostAsync());
        await PollStageAsync(new() { MissingReport = true });
        var reply = await SummaryAsync();
        Assert.Contains("missing_trx", reply.Content);
        Assert.Contains("交付预检未通过", reply.Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_ReviewWithoutCitations_FailsDespiteGreenTests()
    {
        await StageEventAsync(await StagePostAsync());
        await PollStageAsync(new() { MissingCitation = true });
        var reply = await SummaryAsync();
        Assert.AreEqual("writer", reply.Mention);
        Assert.Contains("交付预检未通过", reply.Content);
        Assert.Contains("review/diff", reply.Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_ScopeViolation_DoesNotLaunchAndOtherCardPasses()
    {
        await StageEventAsync(await StagePostAsync("two", "Boundary.csx"), "two");
        await StageEventAsync(await StagePostAsync());
        var fake = new StageFixture();
        await PollStageAsync(fake);
        Assert.HasCount(2, fake.Calls);
        Assert.Contains("write_scope", (await SummaryAsync("two")).Content);
        Assert.Contains("交付预检通过", (await SummaryAsync()).Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_ReclaimedVerifierCannotReview()
    {
        await StageEventAsync(await StagePostAsync());
        var fake = new StageFixture { Reclaimed = true };
        await PollStageAsync(fake);
        Assert.IsEmpty(fake.Reviews);
        Assert.Contains("reviewer_unavailable", (await SummaryAsync()).Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_Timeout_IsReportedOnce()
    {
        await StageEventAsync(await StagePostAsync());
        var fake = new StageFixture { BlockBuild = true };
        await PollStageAsync(fake, timeout: 1);
        await PollStageAsync(fake);
        Assert.Contains("check_timeout", (await SummaryAsync()).Content);
        Assert.HasCount(1, fake.Calls);
    }

    [TestMethod]
    public async Task TaskStageCheck_ExpiredClaim_ProducesOneFailureWithoutRelaunch()
    {
        await using var db = _factory.CreateDbContext();
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
        var fake = new StageFixture();
        await PollStageAsync(fake);
        var post = await StagePostAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_stage_checks(workspace_id,task_id,deliverable_id,task_version,author_id,deadline_ms)
            VALUES('ws','one',{post.CommentId},1,'writer',0)
            """);
        await StageEventAsync(post);
        await PollStageAsync(fake);
        await PollStageAsync(fake);
        Assert.IsEmpty(fake.Calls);
        Assert.Contains("check_interrupted", (await SummaryAsync()).Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_NewDeliveryDuringBuild_PreventsStalePass()
    {
        await StageEventAsync(await StagePostAsync());
        var fake = new StageFixture
        {
            DuringBuild = () => new TaskDiscussionService(_factory).PostAsAgentAsync("ws", "one", "writer",
                new("replacement", Deliverable: true), default)
        };
        await PollStageAsync(fake);
        var reply = await SummaryAsync();
        Assert.Contains("delivery_changed", reply.Content);
        Assert.Contains("交付预检未通过", reply.Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_CannotUseAuthorAsVerifier()
    {
        await StageEventAsync(await StagePostAsync());
        _policies.Single().ReviewerAgentId = "writer";
        var fake = new StageFixture();
        await PollStageAsync(fake);
        Assert.IsEmpty(fake.Reviews);
        Assert.Contains("review_identity_mismatch", (await SummaryAsync()).Content);
    }

    [TestMethod]
    public async Task TaskStageCheck_WriterUnlockedAndStaleHeadFails()
    {
        await StageEventAsync(await StagePostAsync());
        var fake = new StageFixture
        {
            DuringBuild = async () =>
            {
                await using var db = _factory.CreateDbContext();
                await using var tx = await db.Database.BeginTransactionAsync();
                await tx.CommitAsync();
                await DeliverAsync(_policies.Single(), true);
            }
        };
        await PollStageAsync(fake);
        Assert.Contains("delivery_changed", (await SummaryAsync()).Content);
    }
}
