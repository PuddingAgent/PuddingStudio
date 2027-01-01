using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services;
using PuddingWorkspaceIsolation;

namespace PuddingHost.Tests;

public sealed class CrewTaskToolTests : IDisposable, IAgentManagementGrantChecker
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("crew-tools-");
    private const string Worker = "crew.dev.0";
    private const string Workspace = "ws";
    private AgentInstanceManifest _caller = new()
    {
        AgentInstanceId = Worker, WorkspaceId = Workspace, Lifecycle = "TaskBound",
        Crew = new("coder", "builtin", ["src"], "digest", "user")
    };

    public Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct) =>
        Task.FromResult<AgentInstanceManifest?>(_caller);

    public void Dispose() => _root.Delete(true);

    private static Task<ToolExecutionResult> Call(IPuddingTool tool, ToolExecutionContext context, object args) =>
        tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = context.ToolCallId!, Context = context, ArgumentsJson = JsonSerializer.Serialize(args)
        });

    private static JsonElement Output(ToolExecutionResult result)
    {
        Assert.True(result.Success, result.Error);
        return JsonSerializer.Deserialize<JsonElement>(result.Output!);
    }

    private static void Denied(ToolExecutionResult result)
    {
        Assert.False(result.Success);
        Assert.Equal("task.not_found", JsonSerializer.Deserialize<JsonElement>(result.Error!)
            .GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AssignedCrewCanClaimCommentOnceAndReportProgressOnlyOnItsCard()
    {
        var factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root.FullName, "crew.db")};Pooling=false").Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var store = new SqliteWorkspaceTaskStore(factory);
        var card = await store.CreateTaskAsync(new() { WorkspaceId = Workspace, Title = "assigned" });
        var id = card.TaskId;
        _caller = _caller with { BoundTaskId = id };
        var row = await db.WorkspaceTasks.SingleAsync();
        row.Status = WorkspaceTaskStatus.Assigned;
        row.ActiveAssignmentId = "assigned";
        db.TaskAssignmentAttempts.Add(new()
        {
            TaskId = id, WorkspaceId = Workspace, AgentId = Worker, AttemptId = "assigned",
            Status = AssignmentAttemptStatus.Assigned, AttemptNumber = 1
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new TaskAgentCommandService(factory, new ManualAlwaysAllowFence(), this);
        var options = Options.Create(new WorkspaceTaskFeatureOptions());
        var get = new TaskGetTool(service, options, NullLogger<TaskGetTool>.Instance);
        var claim = new TaskClaimTool(service, options, NullLogger<TaskClaimTool>.Instance);
        var comment = new TaskCommentTool(service, factory, options);
        var update = new TaskUpdateTool(service, options, NullLogger<TaskUpdateTool>.Instance);
        var context = new ToolExecutionContext
        {
            WorkspaceId = Workspace, SessionId = "session", AgentInstanceId = Worker, ToolCallId = "call-1",
            CapabilityPolicy = BuiltInCrewTools.ForTurn(_caller, Workspace, Worker, null)
        };
        var view = Output(await Call(get, context, new { task_id = id }));
        var version = view.GetProperty("task").GetProperty("version").GetInt32();
        var assignment = view.GetProperty("active_assignment").GetProperty("assignment_id").GetString()!;
        var accept = new { task_id = id, assignment_id = assignment, expected_version = version };
        var claimed = Output(await Call(claim, context, accept));
        Assert.Equal("InProgress", claimed.GetProperty("status").GetString());
        var active = context with
        {
            ActiveTask = new() { TaskId = id, WorkspaceId = Workspace, AgentId = Worker, AssignmentId = assignment,
                Origin = "task.manual", Priority = "p2", ExecutionWindow = "anytime" }
        };
        var draft = new { task_id = id, content = "已开工", agent_id = "forged", deliverable = true };
        var post = Output(await Call(comment, active, draft));
        Assert.Equal(post.GetRawText(), Output(await Call(comment, active, draft)).GetRawText());
        var progress = new { task_id = id, assignment_id = assignment, expected_version = version + 1,
            disposition = "progress", progress_summary = "done" };
        Assert.Equal(version + 2, Output(await Call(update, active, progress)).GetProperty("version").GetInt32());

        // Even a valid assignment cannot override a different live manifest or the accepted turn.
        _caller = _caller with { BoundTaskId = "another" };
        Denied(await Call(get, context, new { task_id = id }));
        Denied(await Call(comment, active, draft));
        Denied(await Call(claim, active, accept));
        Denied(await Call(update, active, progress));
        _caller = _caller with { BoundTaskId = id };
        Denied(await Call(comment, active with { ActiveTask = active.ActiveTask! with { TaskId = "other" } }, draft));
        Denied(await Call(comment, active with { ActiveTask = active.ActiveTask! with { AssignmentId = "old" } }, draft));
        _caller = _caller with { IsFrozen = true };
        Denied(await Call(get, context, new { task_id = id }));
        _caller = _caller with { IsFrozen = false, Crew = _caller.Crew! with { RoleTag = "verifier" } };
        Denied(await Call(comment, active, draft));
        Denied(await Call(claim, active, accept));
        Denied(await Call(update, active, progress));

        _caller = _caller with { Crew = _caller.Crew! with { RoleTag = "coder" } };
        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleasedAtUtc, DateTimeOffset.UtcNow));
        Denied(await Call(get, active, new { task_id = id }));
        Denied(await Call(comment, active, draft));
        var error = await Assert.ThrowsAsync<TaskStoreException>(() => service.ClaimAsync(new()
        {
            WorkspaceId = Workspace, AgentId = Worker, TaskId = id, AssignmentId = assignment, ExpectedVersion = version + 2
        }));
        Assert.Equal(TaskErrorCode.TaskNotFound, error.ErrorCode);
        var saved = await db.TaskComments.SingleAsync();
        Assert.Equal((Worker, id, "已开工"), (saved.AuthorId, saved.TaskId, saved.Content));
        Assert.False(await db.TaskPostDetails.AnyAsync());
    }

    [Fact]
    public async Task ImageCommentFlowsThroughCardPageAndMcpWithLiveAssignment()
    {
        var factory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root.FullName, "images.db")};Pooling=false").Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var store = new SqliteWorkspaceTaskStore(factory);
        var storage = new VisionArtifactStorageService(PuddingDataPaths.FromRoot(_root.FullName),
            NullLogger<VisionArtifactStorageService>.Instance);
        var images = new TaskImages(storage, factory);
        using var bitmap = new SkiaSharp.SKBitmap(24, 12);
        bitmap.Erase(SkiaSharp.SKColors.Teal);
        using var picture = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var png = picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(_root.FullName, "screen.png"), png.ToArray());
        var description = await images.EmbedAsync(Workspace, _root.FullName, "正文", ["screen.png"], default);
        var card = await store.CreateTaskAsync(new() { WorkspaceId = Workspace, Title = "images", Description = description });
        var id = card.TaskId;
        _caller = _caller with { BoundTaskId = id };
        var row = await db.WorkspaceTasks.SingleAsync();
        row.Status = WorkspaceTaskStatus.Assigned;
        row.ActiveAssignmentId = "assigned";
        db.TaskAssignmentAttempts.Add(new()
        {
            TaskId = id, WorkspaceId = Workspace, AgentId = Worker, AttemptId = "assigned",
            Status = AssignmentAttemptStatus.Assigned, AttemptNumber = 1
        });
        await db.SaveChangesAsync();
        var commands = new TaskAgentCommandService(factory, new ManualAlwaysAllowFence(), this);
        var options = Options.Create(new WorkspaceTaskFeatureOptions());
        var get = new TaskGetTool(commands, options, NullLogger<TaskGetTool>.Instance, images);
        var comment = new TaskCommentTool(commands, factory, options, images);
        var read = new TaskCommentsTool(commands, options, new TaskDiscussionService(factory), images);
        var context = new ToolExecutionContext
        {
            WorkspaceId = Workspace, SessionId = "session", AgentInstanceId = Worker, ToolCallId = "shot",
            WorkingDirectory = _root.FullName, CallerLlmSnapshot = new("test", "vision", "responses", ["vision"]),
            CapabilityPolicy = BuiltInCrewTools.ForTurn(_caller, Workspace, Worker, null)
        };
        var args = new { task_id = id };
        var before = await Call(get, context, args);
        Output(before);
        Assert.Single(before.ToolContentParts!);
        bitmap.Erase(SkiaSharp.SKColors.Red);
        using var other = SkiaSharp.SKImage.FromBitmap(bitmap);
        using var red = other.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(_root.FullName, "after.png"), red.ToArray());
        Output(await Call(comment, context, new { task_id = id, content = "结果 {{image:1}} 完成", images = new[] { "after.png" } }));
        Assert.Equal(2, (await Call(get, context, args)).ToolContentParts!.Count);
        Assert.Single((await images.ReadAsync(Workspace, id, null, default, includeRecent: false)).Attached);
        var page = await Call(read, context, args);
        Assert.Contains("/vision-artifacts/", Output(page).GetProperty("items")[0].GetProperty("content").GetString());
        Assert.Single(page.ToolContentParts!);
        var text = await Call(get, context with { CallerLlmSnapshot = null }, args);
        Assert.Null(text.ToolContentParts);
        Assert.Contains("含 2 张图", Output(text).GetProperty("imageNotice").GetString());
        using var services = new ServiceCollection().AddSingleton<ITaskImages>(images)
            .AddSingleton<IVisualArtifactLocalFileResolver>(storage).BuildServiceProvider();
        var wire = await StudioTaskImages.AttachAsync(services, Workspace, Output(before), id, null, default, supportsVision: true);
        var blocks = wire.GetProperty("taskImageContent");
        Assert.Equal(png.ToArray(), blocks[0].GetProperty("data").GetBytesFromBase64());
        Assert.Equal(red.ToArray(), blocks[1].GetProperty("data").GetBytesFromBase64());
        var recent = wire.GetProperty("attachedImages")[1].GetProperty("artifactId").GetString()!;
        var metadata = await StudioTaskImages.AttachAsync(services, Workspace, JsonSerializer.SerializeToElement(args),
            id, null, default, supportsVision: false);
        Assert.False(metadata.TryGetProperty("taskImageContent", out _));
        Assert.Contains(recent, metadata.GetProperty("imageNotice").GetString());
        Assert.Equal(2, metadata.GetProperty("omittedImages").GetArrayLength());
        await Assert.ThrowsAsync<TaskStoreException>(() => images.ReadAsync(Workspace, id, null, default,
            includeRecent: false, artifactId: recent));
        await Assert.ThrowsAsync<TaskStoreException>(() => images.ReadAsync("other", id, null, default, artifactId: recent));
        var local = await storage.ResolveLocalFileAsync(Workspace, recent);
        File.Delete(local!.Path);
        var partial = await StudioTaskImages.AttachAsync(services, Workspace, JsonSerializer.SerializeToElement(args),
            id, null, default, supportsVision: true);
        Assert.Equal(1, partial.GetProperty("taskImageContent").GetArrayLength());
        Assert.Contains(recent, partial.GetProperty("imageNotice").GetString());
        _caller = _caller with { BoundTaskId = "other" };
        Denied(await Call(read, context, args));
    }

    [Theory]
    [InlineData("coder")]
    [InlineData("owner")]
    [InlineData("planner")]
    [InlineData("researcher")]
    public async Task CrewOnlyGetsSingleCardToolsAndNoShellEvenWithFullAccess(string role)
    {
        var inherited = new CapabilityPolicy
        {
            AllowShellExecution = true, DefaultToolNames = ["file_read", "manage_agents", "manage_tasks", "task_list"],
            RequiresGrantToolNames = ["shell", "terminal_start", "terminal_input"]
        };
        var worker = _caller with { BoundTaskId = "card", Crew = _caller.Crew! with { RoleTag = role } };
        var policy = BuiltInCrewTools.ForTurn(worker, Workspace, Worker, inherited);
        Assert.True(policy.EnforceToolAllowlist);
        Assert.False(policy.AllowShellExecution);
        Assert.Equal(new[] { "file_read", "publish_artifact", "search_tools", "task_claim", "task_comment", "task_comments", "task_get", "task_update" },
            policy.AllowedToolNames.Order(StringComparer.Ordinal));
        Assert.Empty(policy.RequiresGrantToolNames);
        foreach (var tool in new[] { "shell", "terminal_start", "terminal_input" })
        {
            var decision = await new AgentFirewall().EvaluateAsync(new FirewallContext
            {
                WorkspaceId = Workspace, AgentInstanceId = Worker, SessionId = "session",
                RuntimeMode = RuntimeExecutionMode.Yolo, Policy = policy, ToolId = tool,
                ArgumentsJson = """{"command":"echo changed > outside.txt"}"""
            }, default);
            Assert.False(decision.Allowed);
            Assert.Equal(FirewallGate.Capability, decision.DeniedAtGate);
        }
    }

    [Fact]
    public void VerifierAndRestrictedChannelsDoNotGainWorkerTools()
    {
        var worker = _caller with { BoundTaskId = "card" };
        var verifier = worker with { Crew = worker.Crew! with { RoleTag = "verifier" } };
        var restricted = new CapabilityPolicy { EnforceToolAllowlist = true, AllowedToolNames = ["file_read"] };
        Assert.Equal(new[] { "file_read" }, BuiltInCrewTools.ForTurn(worker, Workspace, Worker, restricted).AllowedToolNames);
        var policy = BuiltInCrewTools.ForTurn(verifier, Workspace, Worker,
            new() { AllowShellExecution = true, AllowFileWrite = true, DefaultToolNames = ["task_update"] });
        Assert.True(policy.EnforceToolAllowlist);
        Assert.Empty(policy.AllowedToolNames);
        Assert.False(policy.AllowShellExecution);
        Assert.False(policy.AllowFileWrite);
    }

    [Fact]
    public void OnlyBuiltinCoderSpawnReportsShellRestriction()
    {
        static JsonElement Receipt(string driver, string role) => BuiltInCrewTools.SpawnNotice(
            JsonSerializer.SerializeToElement(new { spawned = new[] { new { driver, role_tag = role } }, telemetry = 1 }));
        var receipt = Receipt("builtin", "coder");
        Assert.Contains("已关闭 Shell", receipt.GetProperty("shell_notice").GetString());
        Assert.Equal(1, receipt.GetProperty("telemetry").GetInt32());
        var original = new LlmToolDefinition { Name = "manage_agents", Description = "batch_spawn", Parameters = new([], []) };
        var described = Assert.Single(BuiltInCrewTools.DescribeSpawn([original])!);
        Assert.Contains(receipt.GetProperty("shell_notice").GetString(), described.Description);
        Assert.Equal("batch_spawn", original.Description);
        Assert.False(Receipt("builtin", "verifier").TryGetProperty("shell_notice", out _));
        Assert.False(Receipt("codex", "coder").TryGetProperty("shell_notice", out _));
    }

    [Fact]
    public void ScopedShellRejectsOutOfScopeWritesAndChainedCommands()
    {
        var path = _root.FullName;
        var area = new CliWorkArea(path, true, () => ValueTask.CompletedTask) { TaskMode = CliTaskExecutionMode.Worktree };
        string? Review(string command) => TaskAssignmentGuardrailContext.Evaluate(area,
            new("shell", "shell", null, command, path), [["src"], ["src/crew"]]);
        Assert.Null(Review("git add -- src/crew/code.cs"));
        Assert.Contains("WriteScopes", Review("git add -- src/other/code.cs"));
        Assert.NotNull(Review("git add -- src/crew/../../outside.cs"));
        Assert.NotNull(Review("git status && echo x > outside.cs"));
    }

    [Fact]
    public void AssignmentChecksEveryStageAndUsesTheActualCommandDirectory()
    {
        var root = _root.FullName;
        var cwd = _root.CreateSubdirectory("src").FullName;
        string? Review(string command, bool write = true, string? directory = null) =>
            TaskAssignmentGuardrailContext.Evaluate(
                new(root, write, () => ValueTask.CompletedTask) { TaskMode = write ? CliTaskExecutionMode.Worktree : CliTaskExecutionMode.ReadOnly },
                new("shell", "test", directory ?? root, command, root), [["src", ".work"]]);
        foreach (var cmd in new[]
        {
            "Get-Location | Select-Object -ExpandProperty Path; git branch --show-current; git status --short --branch",
            "(Get-Location).Path; git rev-parse --show-toplevel; git log -1 --oneline",
            "Get-Content -LiteralPath code_map.md, Docs/README.md -Encoding UTF8 | Select-Object -Skip 2 -First 8",
            "rg --files -g code_map.md -g '!external/**'", "rg -n 'delete|git push' -g '*.cs' src",
            "git show HEAD:code_map.md", "git ls-files -- code_map.md src/code.cs", "git diff --cached --stat"
        }) Assert.Null(Review(cmd, false));
        Assert.Null(Review("dotnet test --filter FullyQualifiedName~Tests --no-build > .work/logs/test.log 2>&1"));
        Assert.Null(Review("python Tools/Docs/front_matter.py --check"));
        Assert.Null(Review("py -3 Tools/Docs/front_matter.py --check"));
        Assert.Null(Review("dotnet test Tests/PuddingHost.Tests --filter FullyQualifiedName~CrewTaskToolTests"));
        Assert.Null(Review("git add -- one.cs two.cs && git commit -m 'fix: 调整测试 (#452)'", directory: cwd));
        Assert.NotNull(Review("git add -- one.cs", directory: root));
        Assert.NotNull(Review("git status", directory: Path.GetDirectoryName(root)));
        foreach (var cmd in new[]
        {
            "git status; git push origin main", "git diff | Remove-Item -Force x", "git --no-pager reset --hard",
            "git add src/ok.cs other.cs", "git commit -am 'all'", "git diff --output=other.cs",
            "dotnet test > ../test.log", "dotnet test --results-directory other", "dotnet test > .work/../other.txt",
            "rg -n 'pattern' config/security.json", "rg --pre helper.exe x src", "rg -L foo src",
            "Get-Content -LiteralPath code_map.md, .env", "Get-Content \"$(git push)\"", "Get-Content 'file'; shutdown /r",
            "Select-String -Path ../secret -Pattern abc", "Test-Path \"$(Remove-Item a)\"",
            "python -c 'print(1)'", "node --eval 'process.exit()'", "git show HEAD:.git/config"
        }) Assert.NotNull(Review(cmd));
        Assert.Equal("git commit", TaskAssignmentCommands.Summary("git commit -m 'sensitive value'"));
        Assert.Equal("other", TaskAssignmentCommands.Summary("private-command --token something"));
    }

    [Fact]
    public void ScopedShellAllowsRoutineDevelopmentCommandsWithoutWideningBoundaries()
    {
        var path = _root.FullName;
        string? Review(string command) => TaskAssignmentGuardrailContext.Evaluate(
            new(path, true, () => ValueTask.CompletedTask) { TaskMode = CliTaskExecutionMode.Worktree },
            new("shell", "shell", null, command, path), [["src"]]);
        // #452：派单回合需要但曾被白名单拒掉的常规命令。
        Assert.Null(Review("Get-Location"));
        Assert.Null(Review("git branch --show-current"));
        Assert.Null(Review("git rev-parse --short HEAD"));
        Assert.Null(Review("Test-Path src"));
        Assert.Null(Review("node --test TestScripts/test-x.mjs"));
        Assert.Null(Review("pnpm run build"));
        Assert.Null(Review("npm run test"));
        Assert.Null(Review("dotnet build -c Debug"));
        Assert.Null(Review("dotnet test Tests/PuddingHost.Tests/PuddingHost.Tests.csproj --filter \"FullyQualifiedName~CrewTaskToolTests\""));
        Assert.Null(Review("dotnet test Tests/a.csproj --no-restore --filter 'FullyQualifiedName~A|FullyQualifiedName~B'"));
        // 边界不变：推送 / 任意输出路径 / build 带 --filter / 越界路径 / 任意脚本名 / 组合命令仍拒绝。
        Assert.NotNull(Review("git push"));
        Assert.NotNull(Review("dotnet build -o D:/other"));
        Assert.NotNull(Review("dotnet build --filter x"));
        Assert.NotNull(Review("node --test ../outside.mjs"));
        Assert.NotNull(Review("pnpm run deploy"));
        Assert.NotNull(Review("Get-Location && git push"));
        Assert.NotNull(Review("dotnet test --logger trx"));
    }

    private sealed class ReleaseProbe : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task CrewCleanupResolvesAndDisposesAnIndependentScopePerRelease()
    {
        List<ReleaseProbe> probes = [];
        await using var provider = new ServiceCollection().AddScoped<ReleaseProbe>().AddScoped(sp =>
        {
            probes.Add(sp.GetRequiredService<ReleaseProbe>());
            return new TaskCrewWorktrees(PuddingDataPaths.FromRoot(_root.FullName), new WorkspaceIsolationManager());
        }).BuildServiceProvider(validateScopes: true);
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        await using (var acquisition = scopes.CreateAsyncScope())
            acquisition.ServiceProvider.GetRequiredService<TaskCrewWorktrees>();
        await StudioRuntimeBridgeFactory.ReleaseCrewAreaAsync(scopes, Workspace, Worker, "iso_one");
        await StudioRuntimeBridgeFactory.ReleaseCrewAreaAsync(scopes, Workspace, Worker, "iso_two");
        Assert.Equal(3, probes.Distinct().Count());
        Assert.All(probes, probe => Assert.True(probe.Disposed));
    }
}
