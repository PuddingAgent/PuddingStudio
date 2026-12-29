using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgent.Services;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingRuntime.Services.Messaging;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;
using PuddingRuntime;
using PuddingRuntime.Services;

namespace PuddingHost.Tests.Hosting;

public sealed class HeartbeatOrchestratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "heartbeat-host-" + Guid.NewGuid().ToString("N"));
    private readonly Catalog _catalog = new();
    private readonly Idle _idle = new();
    private readonly AgentWakeQueue _queue = new(NullLogger<AgentWakeQueue>.Instance);
    private readonly Clock _clock = new();

    private (HeartbeatOrchestrator Service, ServiceProvider Provider) Create()
    {
        var provider = new ServiceCollection().AddSingleton<IWorkspaceAgentCatalog>(_catalog).BuildServiceProvider();
        return (new HeartbeatOrchestrator(_idle, _queue, provider.GetRequiredService<IServiceScopeFactory>(),
            PuddingDataPaths.FromRoot(_root), NullLogger<HeartbeatOrchestrator>.Instance, new ConfigurationBuilder().Build(), _clock), provider);
    }

    [Fact]
    public async Task IdleTicks_DoNotRescanCatalogEveryFiveSeconds()
    {
        _catalog.Agents.Add(Agent("a"));
        var (service, provider) = Create();
        using (provider)
        {
            await service.StartAsync(default);
            _catalog.Reads = 0;
            for (var i = 0; i < 11; i++)
            {
                _clock.Now = _clock.Now.AddSeconds(5);
                await _idle.Tick();
            }
            Assert.Equal(0, _catalog.Reads);
            Assert.Equal(1, await _queue.CountAsync());
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task Start_RegistersAllEligibleAgents_AndHonorsHeartbeatOptOut()
    {
        _catalog.Agents.AddRange([Agent("a"), Agent("b"), Agent("off"),
            Agent("disabled") with { IsEnabled = false }, Agent("frozen") with { IsFrozen = true },
            Agent("unbound") with { MainSessionId = null }]);
        var root = PuddingDataPaths.FromRoot(_root).AgentInstanceRoot("off");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "heartbeat.json"),
            "{\"enabled\":false,\"min_idle_seconds\":3600,\"max_idle_seconds\":7200}");
        var (service, provider) = Create();
        using (provider)
        {
            await service.StartAsync(default);
            Assert.Equal(2, await _queue.CountAsync());
            Assert.True(await _queue.IsInQueueAsync("a"));
            Assert.True(await _queue.IsInQueueAsync("b"));
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task EmptyCatalog_KeepsIdleDetectorArmedForAgentsCreatedLater()
    {
        var (service, provider) = Create();
        using (provider)
        {
            await service.StartAsync(default);
            await _idle.Tick();
            Assert.True(_idle.RearmCount > 0);
            _catalog.Agents.Add(Agent("new"));
            _clock.Now = _clock.Now.AddMinutes(1);
            await _idle.Tick();
            Assert.True(await _queue.IsInQueueAsync("new"));
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task Reconciliation_RemovesDisabledAndDeletedAgentsWithoutResettingOtherDeadlines()
    {
        _catalog.Agents.AddRange([Agent("a"), Agent("b"), Agent("c")]);
        var (service, provider) = Create();
        using (provider)
        {
            await service.StartAsync(default);
            var original = await _queue.GetWakeRequestAsync("a");
            _catalog.Agents[1] = Agent("b") with { IsEnabled = false };
            _catalog.Agents.RemoveAt(2);
            _clock.Now = _clock.Now.AddMinutes(1);
            await _idle.Tick();
            Assert.Equal(1, await _queue.CountAsync());
            Assert.Equal(original!.EarliestWakeAt, (await _queue.GetWakeRequestAsync("a"))!.EarliestWakeAt);
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task InvalidPreference_DoesNotEnableAgentOrPreventOthersFromRegistering()
    {
        _catalog.Agents.AddRange([Agent("broken"), Agent("healthy")]);
        var root = PuddingDataPaths.FromRoot(_root).AgentInstanceRoot("broken");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "heartbeat.json"), "{broken");
        var (service, provider) = Create();
        using (provider)
        {
            await service.StartAsync(default);
            Assert.False(await _queue.IsInQueueAsync("broken"));
            Assert.True(await _queue.IsInQueueAsync("healthy"));
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task HeartbeatOptOut_RemovesExistingRegistrationOnReconciliation()
    {
        _catalog.Agents.Add(Agent("a"));
        var (service, provider) = Create();
        using (provider)
        {
            await service.StartAsync(default);
            var root = PuddingDataPaths.FromRoot(_root).AgentInstanceRoot("a");
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "heartbeat.json"), "{\"enabled\":false}");
            _clock.Now = _clock.Now.AddMinutes(1);
            await _idle.Tick();
            Assert.Equal(0, await _queue.CountAsync());
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task Heartbeat_SendsThreeReadOnlyFacts_AndKeepsSleepWindow()
    {
        var paths = PuddingDataPaths.FromRoot(_root);
        var root = Directory.CreateDirectory(paths.AgentInstanceRoot("a")).FullName;
        var reference = paths.WorkspaceAgentRefFile("default", "a");
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(reference)!).FullName;
        var manifest = new AgentInstanceManifest
        {
            AgentInstanceId = "a", WorkspaceId = "default", TemplateId = "test",
            MainSessionId = "session-a", AvatarUrl = "/avatar.png", HeartbeatMdFile = "heartbeatPrompt.md",
            Capabilities = new() { AllowedToolIds = [IAgentManagementGrantChecker.Tasks] }
        };
        await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web));
        await File.WriteAllTextAsync(reference, JsonSerializer.Serialize(new WorkspaceAgentRef
        {
            WorkspaceId = "default", AgentInstanceId = "a", IsEnabled = true, AgentPath = Path.GetRelativePath(folder, root)
        }, JsonSerializerOptions.Web));
        await File.WriteAllTextAsync(Path.Combine(root, "heartbeatPrompt.md"), "check {0}");
        await File.WriteAllTextAsync(Path.Combine(root, "heartbeat.json"),
            """{"enabled":true,"min_idle_seconds":73,"max_idle_seconds":86399}""");
        _catalog.Agents.AddRange([Agent("a"), Agent("cli") with { CliInstallationId = "bound" }]);
        var queue = new AgentWakeQueue(NullLogger<AgentWakeQueue>.Instance, clock: _clock);
        var sent = new Capture();
        var control = new RuntimeControlService(maxErrorsInWindow: 1);
        control.SetMode(RuntimeExecutionMode.Yolo, "test");
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var provider = new ServiceCollection()
            .AddSingleton<IWorkspaceAgentCatalog>(_catalog)
            .AddSingleton<IAgentManagementGrantChecker>(new Grants(manifest))
            .AddSingleton<IMessageSystem>(sent)
            .AddSingleton<IRuntimeControlService>(control)
            .AddSingleton<IAgentExecutionStateRegistry, AgentExecutionStateRegistry>()
            .AddSingleton(sp => new WorkspaceAgentFileService(paths, null!, null!,
                sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceAgentFileService>.Instance))
            .AddDbContext<PlatformDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        var service = new HeartbeatOrchestrator(_idle, queue, provider.GetRequiredService<IServiceScopeFactory>(),
            paths, NullLogger<HeartbeatOrchestrator>.Instance, new ConfigurationBuilder().Build(), _clock);
        await service.StartAsync(default);
        var scheduled = await queue.GetWakeRequestAsync("a");
        Assert.Equal(TimeSpan.FromSeconds(73), scheduled!.MinIdle);
        Assert.Equal(TimeSpan.FromSeconds(86399), scheduled.MaxIdle);
        Assert.Equal(TimeSpan.FromHours(1), (await queue.GetWakeRequestAsync("cli"))!.MinIdle);
        _clock.Now = _clock.Now.AddSeconds(72);
        await _idle.Tick();
        Assert.Empty(sent.Messages);
        _clock.Now = _clock.Now.AddSeconds(1);

        var db = provider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync();
        await SeedBriefAsync(db, _clock.Now);
        // Warm up the provider before measuring the heartbeat's bounded read.
        var brief = await HeartbeatBrief.ReadAsync(db, "default", "a", "session-a", ["cli"], true, null, _clock.Now, default);
        Assert.Equal(3, brief.Split('\n').Length);
        Assert.Contains("子代理 运行 1、排队 1（最长 90 秒）", brief);
        Assert.Contains("CLI 委派 运行 1、排队 2（最长 45 秒）", brief);
        Assert.Contains("卡片 刚交付 posted、待验收 card0、阻塞 card1、待验收 card2、阻塞 card3 +2", brief);
        Assert.EndsWith("未读同伴回信 2", brief);
        await _idle.Tick();
        var envelope = Assert.Single(sent.Messages);
        Assert.Equal(brief, envelope.Metadata!["activity_brief"]);
        Assert.EndsWith("check a\n\n" + brief, envelope.Content);
        Assert.Equal("73", envelope.Metadata["min_idle_seconds"]);
        Assert.Equal("86399", envelope.Metadata["max_idle_seconds"]);
        var next = await queue.GetWakeRequestAsync("a");
        Assert.Equal(_clock.Now.UtcDateTime.AddSeconds(73), next!.EarliestWakeAt);
        Assert.Equal(_clock.Now.UtcDateTime.AddSeconds(86399), next.LatestWakeAt);
        Assert.All(await db.MessageDeliveries.AsNoTracking().ToListAsync(), d => Assert.Null(d.AckAt));
        var restricted = await HeartbeatBrief.ReadAsync(db, "default", "a", "session-a", [], false, 0, _clock.Now, default);
        Assert.DoesNotContain("card0", restricted);
        var empty = await HeartbeatBrief.ReadAsync(db, "empty", "b", "session-b", [], true, 0, _clock.Now, default);
        Assert.Equal("子代理 运行 0、排队 0（最长 0 秒）；CLI 委派 运行 0、排队 0（最长 0 秒）\n卡片 0\n未读同伴回信 0", empty);

        await db.Database.ExecuteSqlRawAsync("DROP TABLE session_sub_agents");
        _clock.Now = _clock.Now.AddSeconds(73);
        await _idle.Tick();
        Assert.Equal(2, sent.Messages.Count);
        Assert.False(sent.Messages[1].Metadata!.ContainsKey("activity_brief"));
        Assert.EndsWith("check a", sent.Messages[1].Content);
        control.RecordError("session-a", RuntimeErrorKind.Tool, "shell", "failed");
        _clock.Now = _clock.Now.AddSeconds(73);
        await _idle.Tick();
        Assert.Equal(2, sent.Messages.Count);
        var deferred = await queue.GetWakeRequestAsync("a");
        Assert.Equal(_clock.Now.UtcDateTime.AddSeconds(73), deferred!.EarliestWakeAt);
        Assert.Equal(_clock.Now.UtcDateTime.AddSeconds(86399), deferred.LatestWakeAt);
        Assert.True(control.ResetSessionFault("session-a").Success);
        _clock.Now = _clock.Now.AddSeconds(73);
        await _idle.Tick();
        Assert.Equal(3, sent.Messages.Count);
        await service.StopAsync(default);
    }

    private static async Task SeedBriefAsync(PlatformDbContext db, DateTimeOffset now)
    {
        foreach (var status in new[] { "running", "queued", "completed" })
            db.SessionSubAgents.Add(new SessionSubAgentEntity
            {
                ParentSessionId = "session-a", ParentAgentId = "a", SubSessionId = status,
                Status = status, SpawnedAt = now.AddSeconds(-90).ToString("O")
            });
        void Message(string id, string from, string to, string status, string intent, long? read = null)
        {
            db.RoomMessages.Add(new RoomMessageEntity
            {
                MessageId = id, WorkspaceId = "default", FromKind = "agent", FromId = from,
                ConversationId = "session-a", MetadataJson = JsonSerializer.Serialize(new { intent })
            });
            db.MessageDeliveries.Add(new MessageDeliveryEntity
            {
                DeliveryId = id, MessageId = id, WorkspaceId = "default", TargetKind = "agent", TargetId = to,
                Status = status, CreatedAt = now.AddSeconds(-45).ToUnixTimeMilliseconds(), ReadAt = read
            });
        }
        Message("1", "a", "cli", "delivering", "delegate");
        Message("2", "a", "cli", "queued", "delegate");
        Message("3", "a", "cli", "retrying", "delegate");
        Message("4", "a", "api", "queued", "delegate");
        Message("5", "other", "cli", "queued", "delegate");
        Message("6", "a", "cli", "queued", "ask");
        Message("7", "cli", "a", "queued", "agent_reply");
        Message("8", "api", "a", "retrying", "report_result");
        Message("9", "api", "a", "queued", "agent_reply", 1);
        Message("10", "api", "a", "dead_letter", "agent_reply");
        Message("11", "api", "a", "queued", "ask");
        for (var i = 0; i < 7; i++)
            db.WorkspaceTasks.Add(new WorkspaceTaskEntity
            {
                TaskId = "card" + i, WorkspaceId = i == 6 ? "other" : "default",
                Status = i % 2 == 0 ? WorkspaceTaskStatus.NeedsReview : WorkspaceTaskStatus.Blocked,
                UpdatedAtUtc = now.AddMinutes(-i - 1)
            });
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity { TaskId = "posted", WorkspaceId = "default" });
        db.TaskComments.Add(new TaskCommentEntity { WorkspaceId = "default", CommentId = "post", TaskId = "posted", CreatedAtUtc = now });
        db.TaskPostDetails.Add(new TaskPostDetailEntity { CommentId = "post", Deliverable = true });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Heartbeat_ReaderDeadline_IsIndependentOfBlockingStore()
    {
        using var release = new ManualResetEventSlim();
        using var provider = new ServiceCollection().AddScoped<PlatformDbContext>(_ =>
        {
            release.Wait(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("blocked");
        }).BuildServiceProvider();
        var service = new HeartbeatOrchestrator(_idle, _queue, provider.GetRequiredService<IServiceScopeFactory>(),
            PuddingDataPaths.FromRoot(_root), NullLogger<HeartbeatOrchestrator>.Instance, new ConfigurationBuilder().Build(), _clock);
        var sw = Stopwatch.StartNew();
        try
        {
            Assert.Null(await service.TryReadBriefAsync("a", "session-a", 0, default));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), sw.Elapsed.ToString());
        }
        finally { release.Set(); }
    }

    private sealed class Grants(AgentInstanceManifest manifest) : IAgentManagementGrantChecker
    {
        public Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct)
            => Task.FromResult<AgentInstanceManifest?>(manifest);
    }

    private sealed class Capture : IMessageSystem
    {
        public List<MessageEnvelope> Messages { get; } = [];
        public Task<MessageSendResult> SendAsync(MessageEnvelope envelope, CancellationToken ct = default)
        {
            Messages.Add(envelope);
            return Task.FromResult(new MessageSendResult { MessageId = "heartbeat", RoomId = "default", DeliveryIds = [] });
        }
    }

    private static WorkspaceAgentDto Agent(string id) => new(id, id, null, null, null, null, null,
        "session-" + id, null, null, null, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private sealed class Catalog : IWorkspaceAgentCatalog
    {
        public List<WorkspaceAgentDto> Agents { get; } = [];
        public int Reads;
        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<WorkspaceAgentDto>>(Agents.ToArray());
        }
    }

    private sealed class Idle : IIdleDetector
    {
        public DateTimeOffset LastActiveAt => DateTimeOffset.UtcNow.AddHours(-2);
        public TimeSpan IdleDuration => TimeSpan.FromHours(2);
        public int RearmCount;
        public event Func<TimeSpan, CancellationToken, Task>? OnIdleThresholdReached;
        public Task Tick() => OnIdleThresholdReached?.Invoke(IdleDuration, default) ?? Task.CompletedTask;
        public void ReArm() => RearmCount++;
        public void RecordActivity() { }
        public void RecordUserMessage() { }
        public void RecordToolCompleted() { }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
