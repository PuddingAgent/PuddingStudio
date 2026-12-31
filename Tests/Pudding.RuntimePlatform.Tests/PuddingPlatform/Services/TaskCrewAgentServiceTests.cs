using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingChatScope;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.AgentChat;
using Microsoft.Extensions.Options;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.AgentTools;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatformTests.Services;

[TestClass, DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed partial class TaskCrewAgentServiceTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ag3-" + Guid.NewGuid().ToString("N"));
    private ServiceProvider _provider = null!;
    private readonly Controls _controls = new();
    private AvatarCatalogTestFixture _avatar = null!;
    private PlatformDbContextFactory _factory = null!;
    private readonly OutboxCommitSignal _commits = new();
    private WorkspaceAgentFileService _files = null!;
    private TaskCrewAgentService _service = null!;
    private TaskCrewWorktrees _trees = null!;
    private ManageAgentsActionExecutor _executor = null!;
    private string _task = null!;
    private ManageAgentsArgs Spawn => new()
    {
        Action = "batch_spawn", BoundTaskId = _task, OperationId = "create",
        Workers = [new() { Name = "Dev", Count = 2, RoleTag = "coder", CloneFromAgentId = "lead", WriteScopes = ["src/"] }]
    };

    [TestInitialize]
    public async Task Initialize()
    {
        Directory.CreateDirectory(_root);
        _factory = new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite($"Data Source={Path.Combine(_root, "test.db")};Pooling=false").Options, _commits);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var paths = PuddingDataPaths.FromRoot(_root);
        _provider = new ServiceCollection().AddSingleton<IDbContextFactory<PlatformDbContext>>(_factory)
            .AddSingleton<IExecutionControlService>(_controls).AddScoped<ITaskStore, SqliteWorkspaceTaskStore>()
            .AddScoped<TaskCommandService>().BuildServiceProvider(validateScopes: true);
        _avatar = new();
        var templates = new AgentTemplateFileService(paths, _avatar.Catalog, NullLogger<AgentTemplateFileService>.Instance);
        await templates.CreateTemplateAsync(new("dev", "Developer", null, "Service", "code", null, "provider",
            "default", 8192, null, ["cap-manage-tasks"], [], true, 1));
        _files = new(paths, templates, _avatar.Catalog, _provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorkspaceAgentFileService>.Instance, cliInstallations: new Installations());
        await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile("ws", "lead"),
            new WorkspaceAgentRef { AgentInstanceId = "lead", WorkspaceId = "ws", IsEnabled = true }, JsonSerializerOptions.Web);
        await AtomicFileWriter.WriteJsonAsync(Path.Combine(paths.AgentInstanceRoot("lead"), "manifest.json"),
            new AgentInstanceManifest
            {
                WorkspaceId = "ws", AgentInstanceId = "lead", TemplateId = "dev", PreferredModelId = "model",
                MainSessionId = "private", ChannelIds = ["private"], Capabilities = new()
                {
                    AllowedToolIds = ["cap-manage-agents", "CAP-MANAGE-TASKS", "cap-read-file"],
                    AllowedToolNames = ["manage_agents", "manage_tasks", "read_file"]
                }
            }, JsonSerializerOptions.Web);
        var store = new SqliteWorkspaceTaskStore(_factory);
        _task = (await store.CreateTaskAsync(new() { Title = "task", WorkspaceId = "ws" })).TaskId;
        _trees = new(paths, new WorkspaceIsolationManager());
        _service = new(_files, _provider.GetRequiredService<IServiceScopeFactory>(), _factory, _controls,
            _trees, NullLogger<TaskCrewAgentService>.Instance);
        _executor = new(_service);
    }

    [TestMethod]
    public async Task StageCrewIsIdempotentAndReclaimedWithoutPersonalCliBinding()
    {
        await using var db = _factory.CreateDbContext();
        var ws = await db.Workspaces.SingleAsync(x => x.WorkspaceId == "default");
        db.WorkspaceMembers.Add(new() { Workspace = ws, AccessLevel = WorkspaceAccessPolicy.Write,
            User = new() { UserId = "stage-user", Username = "stage-user", Email = "stage@example.test" } });
        await db.SaveChangesAsync();
        var task = (await new SqliteWorkspaceTaskStore(_factory).CreateTaskAsync(new()
            { Title = "stage", WorkspaceId = "default", CreatedBy = "stage-user" })).TaskId;
        var discovery = new Moq.Mock<ISystemCliDiscovery>();
        discovery.Setup(x => x.Scan()).Returns([new SystemCliTool("codex", "Codex", true, "fixture", "node")]);
        var provider = new CliProviderService(PuddingDataPaths.FromRoot(_root), discovery.Object);
        await provider.SaveAsync(null, new() { ProviderId = "system-cli", Driver = "codex", Name = "Test",
            IsEnabled = true, Models = [new() { ModelId = "selected", Name = "model" }] });
        var agents = new StageAgents(_service, provider);
        var run = Guid.NewGuid().ToString("N");
        var agent = WorkspaceAgentFileService.CrewId(new("default", TaskInstructionEnvelope.FromSystemId, null), task, run, 0);
        var stage = new TaskStage("s", task, "t", StagePolicy.Defaults("default")[0].Steps[2], "running",
            AgentId: agent, RunId: run, ProviderId: "system-cli", SourceKind: "cli", ModelId: "selected",
            TaskBound: true, ModelParameters: new() { ReasoningEffort = "high" });
        var turn = new StageTurn("default", "stage-user", stage, _root, "test", ["src"], true);
        await agents.PrepareAsync(turn, default);
        await agents.PrepareAsync(turn, default);
        var saved = (await _service.ReadCallerAsync("default", agent, default))!;
        Assert.AreEqual("TaskBound", saved.Lifecycle);
        Assert.AreEqual("system-cli", saved.PreferredProviderId);
        Assert.AreEqual("selected", saved.CliModelId);
        Assert.AreEqual("high", saved.Crew!.ModelParameters!.ReasoningEffort);
        Assert.IsNull(saved.CliBinding);
        await agents.ReleaseAsync(turn);
        Assert.IsEmpty(await _service.ListAsync("default", task, false, default));
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _provider.DisposeAsync();
        _avatar.Dispose();
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private Task<JsonElement> Call(ManageAgentsArgs args, string id = "lead") =>
        _executor.ExecuteAsync(args, "ws", id, default, "user");
    private FleetStatusReader Fleet() => new(_files, _factory, _trees, new ChatExecutionOptions(),
        Options.Create(new TaskDispatcherOptions()));

    [TestMethod]
    public async Task FleetTelemetryOnlyOnMutationsAndReflectsPostMutationState()
    {
        _executor = new(_service, Fleet());
        var spawn = await Call(Spawn);
        Assert.AreEqual(2, spawn.GetProperty("telemetry").GetProperty("agents_summary").GetProperty("task_bound").GetInt32());
        Assert.IsFalse((await Call(new() { Action = "list_templates" })).TryGetProperty("telemetry", out _));
        Assert.IsFalse((await Call(new() { Action = "list_agents_in_task", BoundTaskId = _task })).TryGetProperty("telemetry", out _));
        var reclaim = await Call(new() { Action = "batch_reclaim", BoundTaskId = _task, Reason = "done" });
        Assert.AreEqual(0, reclaim.GetProperty("telemetry").GetProperty("agents_summary").GetProperty("task_bound").GetInt32());
    }

    private async Task<string> FirstWorker() =>
        (await Call(Spawn)).GetProperty("spawned")[0].GetProperty("agent_id").GetString()!;
    private async Task Reject(ManageAgentsArgs args, CrewError error, string id = "lead") =>
        Assert.AreEqual(error, (await Assert.ThrowsExactlyAsync<CrewException>(() => Call(args, id))).Code);

    [TestMethod]
    public async Task CrewEvents_ManifestReplayDoesNotDuplicateFacts()
    {
        var id = await FirstWorker();
        Assert.AreEqual(id, await FirstWorker());
        var request = new ManageAgentsArgs { Action = "batch_reclaim", AgentIds = [id], Reason = "done" };
        await Call(request);
        await Call(request);
        await using var db = _factory.CreateDbContext();
        var events = await db.EventOutbox.Where(e => e.Kind.StartsWith("agent.")).ToListAsync();
        Assert.HasCount(3, events);
        Assert.AreEqual(2, events.Count(e => e.Kind == "agent.spawned"));
        Assert.IsTrue(events.All(e => e.Producer == "lead"));
        StringAssert.StartsWith(events.Single(e => e.Kind == "agent.reclaimed").EventId, $"agent:reclaim:ws:{id}:");
    }

    [TestMethod]
    public async Task CloneStripsManagementAndPrivateState()
    {
        var id = await FirstWorker();
        var agent = (await _service.ReadCallerAsync("ws", id, default))!;
        Assert.AreEqual("TaskBound", agent.Lifecycle);
        Assert.AreEqual(_task, agent.BoundTaskId);
        Assert.AreEqual("Dev#1", agent.DisplayName);
        Assert.AreEqual("model", agent.PreferredModelId);
        Assert.IsNull(agent.MainSessionId);
        Assert.IsEmpty(agent.ChannelIds);
        CollectionAssert.AreEqual(new[] { "src" }, agent.Crew!.WriteScopes);
        CollectionAssert.AreEqual(new[] { "cap-read-file" }, agent.Capabilities.AllowedToolIds);
        CollectionAssert.AreEqual(new[] { "read_file" }, agent.Capabilities.AllowedToolNames);
        await Reject(Spawn, CrewError.Forbidden, id);
    }

    [TestMethod]
    public async Task SidebarDoesNotGainCrew()
    {
        var before = await _files.ListAgentsAsync("ws");
        Assert.HasCount(1, before);
        await FirstWorker();
        CollectionAssert.AreEquivalent(before.Select(x => x.AgentId).ToArray(),
            (await _files.ListAgentsAsync("ws")).Select(x => x.AgentId).ToArray());
        var list = await Call(new() { Action = "list_agents_in_task", BoundTaskId = _task });
        Assert.AreEqual(2, list.GetProperty("agents").GetArrayLength());
    }

    [TestMethod]
    public async Task ConcurrentReplayAndConflict()
    {
        var results = await Task.WhenAll(Call(Spawn), Call(Spawn));
        Assert.AreEqual(1, results.Count(r => r.GetProperty("idempotent_replay").GetBoolean()));
        Assert.AreEqual(results[0].GetProperty("spawned").GetRawText(), results[1].GetProperty("spawned").GetRawText());
        await Reject(Spawn with { Workers = [Spawn.Workers![0] with { Count = 1 }] }, CrewError.OperationConflict);
        Assert.HasCount(2, await _service.ListAsync("ws", _task, true, default));
    }

    [TestMethod]
    public async Task BatchValidationIsAtomicAndWorkspaceScoped()
    {
        var worker = Spawn.Workers![0];
        await Reject(Spawn with { Workers = [worker, worker with { CloneFromAgentId = "../lead" }] }, CrewError.Forbidden);
        await Reject(Spawn with { Workers = [worker, worker with { WriteScopes = ["../escape"] }] }, CrewError.InvalidRequest);
        var other = await new SqliteWorkspaceTaskStore(_factory).CreateTaskAsync(new() { WorkspaceId = "other", Title = "other" });
        await Reject(Spawn with { BoundTaskId = other.TaskId }, CrewError.TaskNotFound);
        Assert.IsEmpty(await _service.ListAsync("ws", _task, true, default));
        var first = await FirstWorker();
        await Reject(new() { Action = "batch_reclaim", AgentIds = [first, "lead"], Reason = "test" }, CrewError.Forbidden);
        Assert.HasCount(2, await _service.ListAsync("ws", _task, false, default));
        await using var db = await _factory.CreateDbContextAsync();
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Closed));
        await Reject(Spawn with { OperationId = "late" }, CrewError.TaskEnded);
    }

    [TestMethod]
    public async Task TemplateAndCliSourcesRespectAccount()
    {
        var list = await Call(new() { Action = "list_templates" });
        Assert.AreEqual(3, list.GetProperty("templates").GetArrayLength());
        var result = await Call(Spawn with
        {
            Workers = [new() { Name = "Check", RoleTag = "verifier", TemplateId = "dev" },
                new() { Name = "Plan", RoleTag = "planner", CliDriver = "codex", ModelId = "x" }]
        });
        var agents = result.GetProperty("spawned");
        Assert.AreEqual("default", agents[0].GetProperty("model_id").GetString());
        var cli = await _service.ReadCallerAsync("ws", agents[1].GetProperty("agent_id").GetString()!, default);
        Assert.AreEqual(new AgentCliBinding("local", "user"), cli!.CliBinding);
        Assert.AreEqual("x", cli.CliModelId);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.AreEqual(0, await db.ChatExecutionCommands.CountAsync());
    }

    [TestMethod]
    public async Task OnlyBoundAssignmentCanRouteToCrewAndUseItsWriteScopes()
    {
        var id = await FirstWorker();
        var store = new SqliteWorkspaceTaskStore(_factory);
        var commands = new TaskCommandService(store, _factory, agents: _files);
        await using var db = await _factory.CreateDbContextAsync();
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Ready));
        await commands.ApplyCommandAsync("ws", _task, TaskCommand.Assign, 1, id);
        StringAssert.Contains((await db.WorkspaceTasks.SingleAsync()).WritePlanJson!, "src");
        var provider = new WorkspaceRoomParticipantProvider(_files, factory: _factory);
        Assert.IsFalse((await provider.GetParticipantsAsync("ws", "default")).Any(x => x.EndpointId == id));
        var envelope = (await new TaskDispatchOutboxStore(_factory).PeekPendingOutboxAsync(DateTimeOffset.UtcNow)).Single()
            .Envelope.ToMessageEnvelope();
        var messages = new MessageSystem(new MessageRouter(), new MessageFabricStore(db),
            Moq.Mock.Of<PuddingCode.Abstractions.IInternalEventBus>(), provider);
        await Assert.ThrowsExactlyAsync<PuddingCode.Models.MessageTargetUnavailableException>(() =>
            messages.SendAsync(envelope with { MessageId = "forged" }));
        Assert.HasCount(1, (await messages.SendAsync(envelope)).DeliveryIds);
        var result = await Call(new() { Action = "batch_reclaim", BoundTaskId = _task, Reason = "end" });
        Assert.AreEqual(2, result.GetProperty("reclaimed").GetArrayLength(), result.ToString());
        await Assert.ThrowsExactlyAsync<PuddingCode.Models.MessageTargetUnavailableException>(() => messages.SendAsync(envelope));
    }

    [TestMethod]
    public async Task TimeoutCannotPretendAnActiveTurnExited()
    {
        var id = await FirstWorker();
        await using var db = await _factory.CreateDbContextAsync();
        db.ChatExecutionCommands.Add(new() { WorkspaceId = "ws", AgentInstanceId = id, CommandId = "command",
            TurnId = "turn", SessionId = "session", Status = "cancel_requested" });
        await db.SaveChangesAsync();
        var result = await Call(new() { Action = "batch_reclaim", AgentIds = [id], Reason = "timeout" });
        Assert.AreEqual("StopTimeout", result.GetProperty("skipped")[0].GetProperty("reason").GetString());
        Assert.IsTrue((await _files.FindChatAgentAsync("ws", id, default))!.Identity.Visible(_task));
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _root, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
        return output.Trim();
    }

    [TestMethod]
    public async Task DirtyWorktreeSurvivesForceAndCanBeReclaimedAfterCommit()
    {
        var id = await FirstWorker();
        Git("init", "-q");
        Git("-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "base");
        var lease = await _trees.AcquireAsync("ws", id, new()
        {
            WorkspaceRoot = _root, PipelineStorageRoot = _root, RunId = "run", NodeId = "worker"
        }, default);
        var worker = (await Fleet().ReadWorkspaceAsync(new("ws", "lead", "user", true))).Agents.Single(a => a.AgentId == id);
        Assert.AreEqual(lease.WorkingDirectoryPath, worker.Worktree);
        Assert.AreEqual(lease.GitBranchName, worker.Branch);
        CollectionAssert.AreEqual(new[] { "src" }, worker.WriteScopes);
        var file = Path.Combine(lease.WorkingDirectoryPath, "draft");
        File.WriteAllText(file, "work in progress");
        var reclaim = new ManageAgentsArgs { Action = "batch_reclaim", AgentIds = [id], Reason = "done", Force = true };
        var result = await Call(reclaim);
        Assert.AreEqual("WorktreeBusy", result.GetProperty("skipped")[0].GetProperty("reason").GetString());
        Assert.AreEqual("work in progress", File.ReadAllText(file));
        Assert.IsTrue(await _service.ReadCallerAsync("ws", id, default) is
            { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null });
        await new WorkspaceIsolationManager().CaptureSnapshotAsync(lease);
        Assert.AreEqual(1, (await Call(reclaim)).GetProperty("reclaimed")[0].GetProperty("released_worktrees").GetInt32());
        Assert.AreEqual("work in progress", Git("show", lease.GitBranchName + ":draft"));
    }

    [TestMethod]
    public async Task ReclaimDrainsReleasesWorktreeAndKeepsReadOnlyHistory()
    {
        var id = await FirstWorker();
        Git("init", "-q");
        Git("-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "base");
        var lease = await _trees.AcquireAsync("ws", id, new()
        {
            WorkspaceRoot = _root, PipelineStorageRoot = _root, RunId = "run", NodeId = "worker"
        }, default);
        File.WriteAllText(Path.Combine(lease.WorkingDirectoryPath, "result"), "delivered");
        await new WorkspaceIsolationManager().CaptureSnapshotAsync(lease);
        var key = new ScopedSessionKey("ws", "user", SessionScope.TaskBound, id, _task);
        await using var db = await _factory.CreateDbContextAsync();
        var task = await db.WorkspaceTasks.SingleAsync();
        task.Status = WorkspaceTaskStatus.InProgress;
        task.ActiveAssignmentId = "assignment";
        db.TaskAssignmentAttempts.Add(new() { AgentId = id, WorkspaceId = "ws", TaskId = _task, AttemptId = "assignment" });
        db.ChatMessages.Add(new() { WorkspaceId = "ws", AgentInstanceId = id, SessionId = key.TaskSessionId(),
            MessageId = "msg", Content = "history" });
        db.TaskComments.Add(new() { WorkspaceId = "ws", AuthorId = id, TaskId = _task, CommentId = "comment", Content = "delivery" });
        db.ChatExecutionCommands.Add(new() { WorkspaceId = "ws", AgentInstanceId = id, CommandId = "command",
            TurnId = "turn", RunId = "run", SessionId = key.TaskSessionId(), Status = "running" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _controls.Cancel = async command =>
        {
            Assert.AreEqual(ControlMessageKind.CancelRequested, command.Kind);
            Assert.IsTrue(Directory.Exists(lease.WorkingDirectoryPath));
            Assert.IsNull((await db.TaskAssignmentAttempts.SingleAsync()).ReleasedAtUtc);
            Assert.IsNull((await _service.ReadCallerAsync("ws", id, default))!.ReclaimedAtUtc);
            await db.ChatExecutionCommands.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "cancelled"));
        };
        var reclaim = new ManageAgentsArgs { Action = "batch_reclaim", AgentIds = [id], Reason = "done" };
        var result = await Call(reclaim);
        Assert.AreEqual(0, result.GetProperty("skipped").GetArrayLength(), result.ToString());
        Assert.AreEqual(1, result.GetProperty("reclaimed")[0].GetProperty("released_worktrees").GetInt32());
        Assert.IsFalse(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.AreEqual("delivered", Git("show", lease.GitBranchName + ":result"));
        Assert.IsNotNull((await db.TaskAssignmentAttempts.AsNoTracking().SingleAsync()).ReleasedAtUtc);
        var agent = (await _files.FindChatAgentAsync("ws", id, default))!.Identity;
        Assert.IsFalse(agent.Enabled);
        Assert.IsNotNull(agent.ReclaimedAtUtc);
        Assert.IsTrue(agent.Allows(key, ChatGrant.Read, ChatOperation.History));
        Assert.IsFalse(agent.Allows(key, ChatGrant.Write, ChatOperation.Submit));
        Assert.AreEqual("history", (await db.ChatMessages.SingleAsync()).Content);
        Assert.AreEqual("delivery", (await db.TaskComments.SingleAsync()).Content);
        Assert.AreEqual(agent.ReclaimedAtUtc, (await Call(reclaim)).GetProperty("skipped")[0].GetProperty("reclaimed_at_utc").GetDateTimeOffset());
        Assert.HasCount(1, await _service.ListAsync("ws", _task, false, default));
        Assert.HasCount(2, await _service.ListAsync("ws", _task, true, default));
    }

    private static string GitIn(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
        return output.Trim();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Worktree_MaintenanceRequiresTerminalIdleReceiptAndCleanMergedCheckout(bool stage)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo-gc")).FullName;
        GitIn(repo, "init", "-q", "-b", "main");
        GitIn(repo, "-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "base");
        const string assignment = "abc123";
        var owner = stage ? "stage:" + _task : TaskCrewWorktrees.OwnerKey(false, "resident", _task, assignment);
        var branch = TaskCrewWorktrees.BuildTaskBranchName(_task, assignment);
        var trees = new TaskCrewWorktrees(PuddingDataPaths.FromRoot(_root), new WorkspaceIsolationManager(), _factory);
        var lease = await trees.AcquireAsync("ws", owner, new()
        {
            WorkspaceRoot = repo, PipelineStorageRoot = _root, RunId = "run", NodeId = "node",
            Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode, FallbackMode = WorkspaceIsolationMode.IsolatePerNode }
        }, default, branch);
        var path = lease.WorkingDirectoryPath;
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        await using var db = _factory.CreateDbContext();
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == _task);
        if (stage)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO task_stages(ws,task,ordinal,id,kind,state,body)
                VALUES('ws',{_task},0,{assignment},'implement','completed','test')
                """);
        else
        {
            db.TaskAssignmentAttempts.Add(new() { WorkspaceId = "ws", AgentId = "resident", TaskId = _task,
                AttemptId = assignment, ReleasedAtUtc = old, CreatedAtUtc = old, UpdatedAtUtc = old });
            db.TaskExecutionBindings.Add(new() { AssignmentId = assignment, DeliveryId = "d", TaskId = _task,
                Branch = branch, Worktree = path, BoundAtUtc = old });
        }
        task.UpdatedAtUtc = old;
        await db.SaveChangesAsync();
        async Task Retained()
        {
            await trees.ReclaimClosedAsync(default);
            Assert.IsTrue(Directory.Exists(path));
            Assert.HasCount(1, await trees.ReadLeasesAsync("ws", owner, default));
        }
        await Retained();
        task.Status = WorkspaceTaskStatus.Closed;
        task.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await Retained();
        task.UpdatedAtUtc = old;
        task.ActiveAssignmentId = assignment;
        await db.SaveChangesAsync();
        await Retained();
        task.ActiveAssignmentId = null;
        await db.SaveChangesAsync();
        GitIn(repo, "worktree", "lock", path);
        await Retained();
        GitIn(repo, "worktree", "unlock", path);
        var material = Path.Combine(path, "material.txt");
        File.WriteAllText(material, "keep");
        await Retained();
        Assert.AreEqual("keep", File.ReadAllText(material));
        GitIn(path, "add", "material.txt");
        GitIn(path, "-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "-m", "work");
        await Retained();
        GitIn(repo, "merge", "--ff-only", branch);
        if (OperatingSystem.IsWindows())
        {
            using (File.OpenRead(material)) await Retained();
        }
        using (WorkspaceGitWorktreeService.RegisterProtectedHostDirectory(path)) await Retained();
        File.AppendAllText(Path.Combine(repo, ".git", "info", "exclude"), "\nprivate.txt\n");
        var ignored = Path.Combine(path, "private.txt");
        File.WriteAllText(ignored, "private");
        await Retained();
        File.Delete(ignored);
        await trees.ReclaimClosedAsync(default);
        Assert.IsFalse(Directory.Exists(path));
        Assert.IsEmpty(await trees.ReadLeasesAsync("ws", owner, default));
        Assert.AreEqual("keep", GitIn(repo, "show", branch + ":material.txt"));
    }

    [TestMethod]
    public async Task Worktree_TaskBranchFormat_EmptyCleanReleasedWithZeroLeaks()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo-empty")).FullName;
        GitIn(repo, "init", "-q");
        GitIn(repo, "-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "base");
        var taskId = "1be39a3fd3894afd9aa5e2bf9db41ae8";
        var assignId = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var expectedBranch = TaskCrewWorktrees.BuildTaskBranchName(taskId, assignId);
        Assert.AreEqual("pudding/task/1be39a3f-a1b2c3", expectedBranch);

        var ownerKey = TaskCrewWorktrees.OwnerKey(isTaskBoundCrew: false, "resident", taskId, assignId);
        var lease = await _trees.AcquireAsync("ws", ownerKey, new()
        {
            WorkspaceRoot = repo, PipelineStorageRoot = _root, RunId = "run1", NodeId = "a1b2c3d4",
            Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode, FallbackMode = WorkspaceIsolationMode.IsolatePerNode, BranchPrefix = "pudding/task" }
        }, default, expectedBranch);
        Assert.AreEqual(expectedBranch, lease.GitBranchName);
        Assert.IsTrue(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.AreEqual(expectedBranch, GitIn(repo, "branch", "--list", expectedBranch, "--format=%(refname:short)"));

        // Empty clean worktree: turn-exit release cleans directory, receipt AND branch with zero leaks.
        Assert.IsTrue(await _trees.ReleaseIfCleanAndUnchangedAsync("ws", ownerKey, lease.LeaseId, default));
        Assert.IsFalse(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.IsEmpty(await _trees.ReadLeasesAsync("ws", ownerKey, default));
        Assert.AreEqual("", GitIn(repo, "branch", "--list", expectedBranch));
        Assert.DoesNotContain(lease.WorkingDirectoryPath.Replace('\\', '/'),
            GitIn(repo, "worktree", "list", "--porcelain").Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
        Assert.AreEqual("", GitIn(repo, "status", "--porcelain"));
    }

    [TestMethod]
    public async Task Worktree_DirtyOrCommittedRetainedOnTurnExit_AndReclaimDeletesEmptyBranchOnly()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo-dirty")).FullName;
        GitIn(repo, "init", "-q");
        GitIn(repo, "-c", "user.name=test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "base");

        // 1) Dirty worktree is retained on turn exit and reused on same assignment re-acquire.
        var taskId = "1be39a3fd3894afd9aa5e2bf9db41ae8";
        var assignId = "d4e5f6a7b8c90123456789abcdef0123";
        var branch = TaskCrewWorktrees.BuildTaskBranchName(taskId, assignId);
        var ownerKey = TaskCrewWorktrees.OwnerKey(isTaskBoundCrew: false, "resident", taskId, assignId);
        var lease = await _trees.AcquireAsync("ws", ownerKey, new()
        {
            WorkspaceRoot = repo, PipelineStorageRoot = _root, RunId = "run2", NodeId = "d4e5f6a7",
            Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode, FallbackMode = WorkspaceIsolationMode.IsolatePerNode, BranchPrefix = "pudding/task" }
        }, default, branch);
        var edited = Path.Combine(lease.WorkingDirectoryPath, "change.txt");
        File.WriteAllText(edited, "v1");
        Assert.IsFalse(await _trees.ReleaseIfCleanAndUnchangedAsync("ws", ownerKey, lease.LeaseId, default));
        Assert.IsTrue(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.AreEqual(branch, GitIn(repo, "branch", "--list", branch, "--format=%(refname:short)"));
        Assert.AreEqual("", GitIn(repo, "status", "--porcelain"));

        // Re-acquiring same (ws, ownerKey, branch) reuses the live worktree instead of duplicating.
        var reused = await _trees.AcquireAsync("ws", ownerKey, new()
        {
            WorkspaceRoot = repo, PipelineStorageRoot = _root, RunId = "run3", NodeId = "d4e5f6a7",
            Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode, FallbackMode = WorkspaceIsolationMode.IsolatePerNode, BranchPrefix = "pudding/task" }
        }, default, branch);
        Assert.AreEqual(lease.LeaseId, reused.LeaseId);
        Assert.AreEqual(lease.WorkingDirectoryPath, reused.WorkingDirectoryPath);

        // 2) Committed worktree (clean working tree, HEAD != BaseCommitSha) is ALSO retained on turn exit.
        await new WorkspaceIsolationManager().CaptureSnapshotAsync(lease);
        Assert.IsFalse(await _trees.ReleaseIfCleanAndUnchangedAsync("ws", ownerKey, lease.LeaseId, default));
        Assert.IsTrue(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.AreEqual("v1", GitIn(repo, "show", branch + ":change.txt"));

        // 3) Explicit ReleaseAsync removes the committed worktree checkout but RETAINS the committed branch.
        Assert.AreEqual(1, await _trees.ReleaseAsync("ws", ownerKey, default));
        Assert.IsFalse(Directory.Exists(lease.WorkingDirectoryPath));
        Assert.AreEqual("v1", GitIn(repo, "show", branch + ":change.txt"));

        // 4) Explicit ReleaseAsync on an empty clean worktree removes BOTH worktree AND empty branch.
        var emptyBranch = TaskCrewWorktrees.BuildTaskBranchName(taskId, "00112233445566778899aabbccddeeff");
        var crewId = await FirstWorker();
        var emptyLease = await _trees.AcquireAsync("ws", crewId, new()
        {
            WorkspaceRoot = repo, PipelineStorageRoot = _root, RunId = "run4", NodeId = "00112233",
            Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode, FallbackMode = WorkspaceIsolationMode.IsolatePerNode, BranchPrefix = "pudding/task" }
        }, default, emptyBranch);
        Assert.AreEqual(emptyBranch, GitIn(repo, "branch", "--list", emptyBranch, "--format=%(refname:short)"));
        var reclaim = await Call(new ManageAgentsArgs { Action = "batch_reclaim", AgentIds = [crewId], Reason = "idle" });
        Assert.AreEqual(1, reclaim.GetProperty("reclaimed")[0].GetProperty("released_worktrees").GetInt32());
        Assert.IsFalse(Directory.Exists(emptyLease.WorkingDirectoryPath));
        Assert.AreEqual("", GitIn(repo, "branch", "--list", emptyBranch));
    }

    private sealed class Controls : IExecutionControlService
    {
        public Func<ExecutionControlCommand, Task>? Cancel;
        public async Task<ControlReceipt> SubmitAsync(ExecutionControlCommand command, CancellationToken ct)
        {
            await Cancel!(command);
            return new("cancel", 1, 1);
        }
    }

    private sealed class Installations : IWorkspaceCliInstallations
    {
        public IReadOnlyList<CliInstallationOption> List(string ws, string actor) =>
            actor == "user" ? [new("local", "Local", "codex", [])] : [];
        public Task<IReadOnlyDictionary<string, string>> ListModelsAsync(string w, string a, string id, CancellationToken ct, bool refresh = false) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> ListModelsForSourceAsync(string w, string a, bool e, string? id, string? driver, CancellationToken ct, bool refresh = false) => throw new NotSupportedException();
        public Task<IReadOnlyList<CliToolOption>> DiscoverAsync(string w, string a, bool e, CancellationToken ct) => throw new NotSupportedException();
        public (string, Action?) EnableLocal(string w, string a, string driver) => throw new NotSupportedException();
        public void Require(string w, string a, string id) => throw new NotSupportedException();
    }
}
