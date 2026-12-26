using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingCliQuota;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation;

namespace PuddingPlatformTests.Services;

[TestClass, DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class FleetStatusReaderTests
{
    private readonly PuddingDataPaths paths = PuddingDataPaths.FromRoot(
        Path.Combine(Path.GetTempPath(), "ag2-" + Guid.NewGuid().ToString("N")));
    private readonly ServiceProvider services = new ServiceCollection().BuildServiceProvider();
    private readonly AvatarCatalogTestFixture avatar = new();
    private readonly Mock<ICliQuotaService> quota = new(MockBehavior.Strict);
    private PlatformDbContext db = null!;
    private FleetStatusReader reader = null!;
    private static readonly FleetReadScope Manager = new("ws", "lead", "actor", true);
    private static readonly AgentInstanceManifest Lead = new()
    {
        WorkspaceId = "ws", AgentInstanceId = "lead",
        Capabilities = new() { AllowedToolIds = ["CAP-MANAGE-AGENTS"] }
    };

    private async Task Save(AgentInstanceManifest agent, bool enabled = true)
    {
        await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile(agent.WorkspaceId, agent.AgentInstanceId),
            new WorkspaceAgentRef { WorkspaceId = agent.WorkspaceId, AgentInstanceId = agent.AgentInstanceId, IsEnabled = enabled },
            JsonSerializerOptions.Web);
        await AtomicFileWriter.WriteJsonAsync(Path.Combine(paths.AgentInstanceRoot(agent.AgentInstanceId), "manifest.json"),
            agent, JsonSerializerOptions.Web);
    }

    private Task Worker(string id, string driver = "codex") => Save(Lead with
    {
        AgentInstanceId = id, Lifecycle = "TaskBound", BoundTaskId = "card", CliModelId = "cli-model",
        Crew = new("coder", driver, ["src"], "digest", "actor")
    });

    [TestInitialize]
    public async Task Setup()
    {
        await Save(Lead);
        await Save(Lead with { AgentInstanceId = "peer", Capabilities = new() });
        var factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(paths.RuntimeRoot, "test.db")};Pooling=false").Options);
        Directory.CreateDirectory(paths.RuntimeRoot);
        db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var templates = new AgentTemplateFileService(paths, avatar.Catalog, NullLogger<AgentTemplateFileService>.Instance);
        var files = new WorkspaceAgentFileService(paths, templates, avatar.Catalog,
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceAgentFileService>.Instance);
        reader = new(files, factory, new TaskCrewWorktrees(paths, new WorkspaceIsolationManager()),
            new ChatExecutionOptions(7), Options.Create(new TaskDispatcherOptions { MaxPendingVerificationAndBlockedWip = 1 }),
            quota.Object);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await db.DisposeAsync();
        await services.DisposeAsync();
        avatar.Dispose();
        Directory.Delete(paths.DataRoot, true);
    }

    [TestMethod]
    public async Task OnlyLiveResidentManagersGetFinancialData()
    {
        await Worker("worker", "agy");
        quota.Setup(q => q.TryGetCachedQuota("agy")).Returns((CliQuotaSnapshot?)null);
        foreach (var id in new[] { "peer", "worker", "missing" })
            Redacted(await reader.ReadWorkspaceAsync(Manager with { CallerAgentId = id }));
        Redacted(await reader.ReadWorkspaceAsync(Manager with { IncludeTelemetry = false }));
        await Save(Lead with { Capabilities = new() { AllowedToolIds = ["cap-manage-tasks"] } });
        Redacted(await reader.ReadWorkspaceAsync(Manager));
        await Save(Lead with { IsFrozen = true });
        Redacted(await reader.ReadWorkspaceAsync(Manager));
        await Save(Lead with { Capabilities = Lead.Capabilities with { AllowTools = false } });
        Redacted(await reader.ReadWorkspaceAsync(Manager));
        await Save(Lead, enabled: false);
        Redacted(await reader.ReadWorkspaceAsync(Manager));
        quota.VerifyNoOtherCalls();

        static void Redacted(FleetStatusSnapshot snapshot)
        {
            Assert.IsNull(snapshot.Telemetry);
            Assert.IsTrue(snapshot.Agents.All(a => a.TodaySpend == null && a.QuotaHealth == null));
        }
    }

    [TestMethod]
    public async Task ScopeRestrictsEvenARecognizedCaller()
    {
        await Worker("worker");
        var peer = (await reader.ReadWorkspaceAsync(Manager with
        {
            IncludeTelemetry = false, AllowedAgentIds = new HashSet<string> { "peer" }
        })).Agents.Single();
        Assert.AreEqual("peer", peer.AgentId);
        Assert.AreEqual("Resident", peer.Lifecycle);
        Assert.IsNull(peer.TodaySpend);
    }

    private void Command(string id, string owner, string session, string status = "succeeded", string ws = "ws") =>
        db.ChatExecutionCommands.Add(new() { CommandId = id, BatchId = id, WorkspaceId = ws, AgentInstanceId = owner,
            SessionId = session, Status = status, TurnId = id, AttemptCount = 1 });

    [TestMethod]
    public async Task LiveAssignmentIncludesTaskBoundAndExcludesReclaimed()
    {
        await Worker("worker");
        await Save(Lead with { AgentInstanceId = "old", Lifecycle = "TaskBound", ReclaimedAtUtc = DateTimeOffset.UtcNow });
        var now = DateTimeOffset.UtcNow;
        db.WorkspaceTasks.Add(new() { WorkspaceId = "ws", TaskId = "card", ActiveAssignmentId = "attempt",
            Status = WorkspaceTaskStatus.InProgress, WritePlanJson = """{"writeScopes":["lib","SRC","lib"]}""" });
        db.TaskAssignmentAttempts.Add(new() { AttemptId = "attempt", TaskId = "card", WorkspaceId = "ws",
            AgentId = "worker", Status = AssignmentAttemptStatus.InProgress });
        db.TaskExecutionBindings.Add(new() { TaskId = "card", AssignmentId = "attempt", SessionId = "s",
            ExecutionId = "c", Worktree = "checkout", Branch = "feat", StartedAtUtc = now });
        Command("c", "worker", "s", "running");
        db.ExecutionRuns.Add(new() { RunId = "run", CommandId = "c", Attempt = 1, ConversationId = "s", Status = "running",
            StartedAt = now.ToUnixTimeMilliseconds(), LeaseUntil = now.AddMinutes(2).ToUnixTimeMilliseconds() });
        await db.SaveChangesAsync();
        var result = await reader.ReadWorkspaceAsync(Manager);
        Assert.HasCount(3, result.Agents);
        var worker = result.Agents.Single(a => a.Lifecycle == "TaskBound");
        Assert.AreEqual("worker", worker.AgentId);
        Assert.AreEqual("card", worker.ActiveTaskId);
        Assert.AreEqual("card", worker.BoundTaskId);
        Assert.AreEqual("checkout", worker.Worktree);
        Assert.AreEqual("feat", worker.Branch);
        Assert.AreEqual("coder", worker.RoleTag);
        CollectionAssert.AreEqual(new[] { "lib", "SRC" }, worker.WriteScopes);
        Assert.AreEqual("busy", worker.Status);
        Assert.AreEqual(2, result.Telemetry!.AgentsSummary.Idle);
        Assert.AreEqual(1, result.Telemetry.ActiveConcurrency);
        Assert.AreEqual("idle", result.Agents.Single(a => a.AgentId == "lead").Status);
    }

    [TestMethod]
    public async Task BusyUsesLiveCommandsLeasesAndReservationsAndSharesDispatchThreshold()
    {
        var now = DateTimeOffset.UtcNow;
        await Worker("reserved");
        await Worker("expired");
        Command("a", "lead", "one", "leased");
        Command("b", "lead", "two", "pending");
        Command("c", "peer", "three");
        Command("d", "expired", "four", "running", "other");
        db.ExecutionRuns.Add(new() { RunId = "r", CommandId = "c", ConversationId = "three",
            LeaseUntil = now.AddMinutes(1).ToUnixTimeMilliseconds() });
        foreach (var id in new[] { "expired", "reserved" })
            db.AgentExecutionReservations.Add(new() { AgentId = id, WorkspaceId = "ws", ReservationId = id,
                TaskId = id, LeaseUntilUtc = now.AddMinutes(id == "expired" ? -1 : 1) });
        db.WorkspaceTasks.Add(new() { WorkspaceId = "ws", TaskId = "blocked", Status = WorkspaceTaskStatus.Blocked });
        await db.SaveChangesAsync();
        var result = await reader.ReadWorkspaceAsync(Manager);
        foreach (var agent in result.Agents)
            Assert.AreEqual(agent.AgentId == "expired" ? "idle" : "busy", agent.Status, agent.AgentId);
        var t = result.Telemetry!;
        Assert.AreEqual(0, t.ActiveConcurrency);
        Assert.AreEqual(2, t.QueuedCount);
        Assert.AreEqual(7, t.MaxConcurrency);
        Assert.AreEqual("host_worker", t.MaxConcurrencyScope);
        Assert.AreEqual(1, t.PendingVerificationAndBlockedWip);
        Assert.AreEqual(1, t.WipBackpressureThreshold);
        Assert.IsTrue(t.WipThrottled);
    }

    [TestMethod]
    public async Task UtcSpendCountsEachEventOnceAndReportsUnpricedTokens()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        db.ConversationCatalogs.Add(new() { ConversationId = "catalog", WorkspaceId = "ws", AgentId = "lead" });
        Command("c1", "peer", "catalog");
        Command("c2", "peer", "fallback");
        Command("c3", "peer", "fallback");
        db.WorkspaceTasks.Add(new() { WorkspaceId = "ws", TaskId = "card" });
        foreach (var delivery in new[] { "one", "two" })
            db.TaskExecutionBindings.Add(new() { TaskId = "card", AssignmentId = "a", DeliveryId = delivery, SessionId = "fallback" });
        void Add(string key, string session, DateTimeOffset when, decimal cost, string ws = "ws") =>
            db.TokenUsageEvents.Add(new TokenUsageEventEntity { SourceId = key, WorkspaceId = ws, SessionId = session,
                ProviderId = cost == 0 ? "cli:codex" : "llm", TotalTokens = 11, OccurredAtUtc = when, TotalCost = cost });
        Add("today", "catalog", today, 1.25m);
        Add("cli", "fallback", today.AddDays(1).AddTicks(-1), 0);
        Add("other", "catalog", today, 52, "other");
        Add("before", "fallback", today.AddTicks(-1), 54);
        Add("tomorrow", "catalog", today.AddDays(1), 55);
        Add("unattributed", "unmapped", today, 2);
        await db.SaveChangesAsync();
        var result = await reader.ReadWorkspaceAsync(Manager with { FocusTaskId = "card" });
        var unknown = new FleetSpendSummary(0, "CNY", 11, 1, false, 1);
        Assert.AreEqual(unknown, result.Agents.Single(a => a.AgentId == "peer").TodaySpend);
        Assert.AreEqual(unknown, result.Telemetry!.FocusTaskSpend);
        Assert.AreEqual(new FleetSpendSummary(1.25m, "CNY", 11, 1, true, 0),
            result.Agents.Single(a => a.AgentId == "lead").TodaySpend);
        Assert.AreEqual(new FleetSpendSummary(3.25m, "CNY", 33, 3, false, 1), result.Telemetry.WorkspaceTodaySpend);
    }

    [TestMethod]
    [DataRow(9, false, "exhausted")]
    [DataRow(10, false, "warning")]
    [DataRow(30, false, "healthy")]
    [DataRow(null, true, "disabled")]
    public async Task AgyUsesMinimumCachedWindowOnly(int? percent, bool disabled, string state)
    {
        await Worker("agy", "antigravity");
        quota.Setup(q => q.TryGetCachedQuota("agy")).Returns(new CliQuotaSnapshot("agy", "antigravity", true,
            [new("g", [new("week", "weekly", 70, false, null), new("short", "hours", percent, disabled, null)])],
            DateTimeOffset.UtcNow, null, true, null, null));
        var agent = (await reader.ReadWorkspaceAsync(Manager)).Agents.Single(a => a.AgentId == "agy");
        Assert.AreEqual(state, agent.QuotaHealth!.State);
        if (!disabled) Assert.AreEqual(percent, agent.QuotaHealth.MinRemainingPercent);
        Assert.AreEqual("cli-model", agent.ModelId);
    }

    [TestMethod]
    public async Task UnsupportedDriversAndColdCacheHaveUnknownQuota()
    {
        foreach (var driver in new[] { "codex", "dsh", "agy" }) await Worker(driver, driver);
        quota.Setup(q => q.TryGetCachedQuota("agy")).Returns((CliQuotaSnapshot?)null);
        var result = await reader.ReadWorkspaceAsync(Manager);
        Assert.HasCount(5, result.Agents);
        foreach (var agent in result.Agents)
        {
            Assert.AreEqual("unknown", agent.QuotaHealth!.State, agent.AgentId);
            Assert.IsNull(agent.QuotaHealth.MinRemainingPercent);
        }
    }
}
