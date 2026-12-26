using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Execution;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingHost.Services;
using PuddingRuntime.Services;

namespace PuddingHost.Tests;

public sealed class StudioCliApprovalsTests
{
    private static readonly BridgeSession Session = new("ws", "cli-agent", "actor", "session", "cli:antigravity", "rev");
    private static readonly CliDirectoryListing Listing = new(@"D:\Project folder", @"D:\Agent");

    private sealed class Recorder : IAgentFirewall
    {
        public FirewallContext? Last { get; private set; }
        public Task<FirewallDecision> EvaluateAsync(FirewallContext ctx, CancellationToken ct)
        {
            Last = ctx;
            return new AgentFirewall().EvaluateAsync(ctx, ct);
        }
    }

    [Fact]
    public async Task AutoUsesBoundIdentityAndOnlyTheValidatedRead()
    {
        var firewall = new Recorder();
        var result = await StudioCliApprovals.ReviewListingAsync(Session, Listing, null,
            new AgentAccessLevelService(), RuntimeExecutionMode.Normal, firewall, default);
        Assert.Equal(("allow_once", "auto", FirewallGate.None), result);
        var ctx = Assert.IsType<FirewallContext>(firewall.Last);
        Assert.Equal(("ws", "cli-agent", "actor", "session"), (ctx.WorkspaceId, ctx.AgentInstanceId, ctx.UserId, ctx.SessionId));
        Assert.Equal("list_dir", ctx.ToolId);
        Assert.Equal(Listing.WorkingDirectory, ctx.WorkingDirectory);
        using var args = JsonDocument.Parse(ctx.ArgumentsJson!);
        Assert.Equal(Listing.Path, args.RootElement.GetProperty("path").GetString());
        Assert.False(args.RootElement.GetProperty("recursive").GetBoolean());
    }

    [Fact]
    public async Task ProjectFileReadUsesFreshFilePolicyAndNoListingPrivilege()
    {
        var firewall = new Recorder();
        var levels = new AgentAccessLevelService();
        const string file = @"D:\Example\code_map.md";
        Task<(string, string, FirewallGate)> Review(CapabilityPolicy? policy = null, RuntimeExecutionMode mode = RuntimeExecutionMode.Normal)
            => StudioCliApprovals.ReviewReadAsync(Session, "file_read", file, Listing.WorkingDirectory,
                policy, levels, mode, firewall, default);
        Assert.Equal(("allow_once", "auto", FirewallGate.None), await Review());
        Assert.Equal("file_read", firewall.Last!.ToolId);
        Assert.Equal(JsonSerializer.Serialize(new { path = file }), firewall.Last.ArgumentsJson);
        Assert.Equal(("deny", "auto", FirewallGate.Capability), await Review(new CapabilityPolicy { EnforceToolAllowlist = true }));
        Assert.Equal(("deny", "auto", FirewallGate.Mode), await Review(mode: RuntimeExecutionMode.EmergencyStopping));
    }

    [Fact]
    public async Task FollowUpResolvesOnlyTheActorsLastSuccessfulProjectSelection()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var root = Directory.CreateTempSubdirectory("cli-project-");
        try
        {
            var project = root.CreateSubdirectory("project");
            var other = root.CreateSubdirectory("project2");
            var file = Path.Combine(project.FullName, "code_map.md");
            var sibling = Path.Combine(other.FullName, "code_map.md");
            await File.WriteAllTextAsync(file, "map");
            await File.WriteAllTextAsync(sibling, "other");
            Task<bool> Within(BridgeSession actor, string path, bool explicitFile = false)
                => StudioCliApprovals.InProjectAsync(db, actor, new(path, root.FullName, explicitFile), default);
            Assert.False(await Within(Session, file));
            Assert.True(await Within(Session, file, true));
            var input = new ChatMessageEntity { WorkspaceId = "ws", SessionId = "session", AgentInstanceId = "cli-agent",
                UserId = "actor", Role = "user", MessageId = "input", Content = "看一下，" + project.FullName };
            var cmd = new ChatExecutionCommandEntity { WorkspaceId = "ws", SessionId = "session", AgentInstanceId = "cli-agent",
                UserId = "actor", UserMessageId = "input", CommandId = "cmd", TurnId = "turn", Status = "succeeded" };
            var decision = new ConversationEventEntity { WorkspaceId = "ws", ConversationId = "session", AgentId = "cli-agent",
                Sequence = 1, CommandId = "cmd", TurnId = "turn", Type = "cli.tool.decision",
                Payload = """{"toolId":"list_dir","decision":"allow_once"}""" };
            db.AddRange(input, cmd, decision);
            await db.SaveChangesAsync();
            Assert.True(await Within(Session, file));
            Assert.False(await Within(Session, sibling));
            Assert.False(await Within(Session with { ActorId = "other" }, file));
            Assert.False(await Within(Session with { AgentId = "other" }, file));
            Assert.False(await Within(Session with { SessionId = "other" }, file));
            input.Content += " " + other.FullName;
            await db.SaveChangesAsync();
            Assert.False(await Within(Session, file));
            input.Content = "看一下，" + project.FullName;
            cmd.UserMessageId = input.MessageId = "fabric-turn-message:peer";
            await db.SaveChangesAsync();
            Assert.False(await Within(Session, file));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AgentModeIsReadPerRequestAndCannotOverridePolicyOrEmergencyStop()
    {
        var root = Directory.CreateTempSubdirectory("studio-approval-");
        try
        {
            var levels = new AgentAccessLevelService(new PuddingDataPaths { DataRoot = root.FullName });
            var firewall = new AgentFirewall();
            Task<(string, string, FirewallGate)> Check(CapabilityPolicy? policy = null, RuntimeExecutionMode mode = RuntimeExecutionMode.Normal)
                => StudioCliApprovals.ReviewListingAsync(Session, Listing, policy, levels, mode, firewall, default);
            levels.Set("another-agent", AgentAccessLevel.Full);
            Assert.Equal(("allow_once", "auto", FirewallGate.None), await Check());
            levels.Set(Session.AgentId, AgentAccessLevel.Full, TimeSpan.FromMinutes(5));
            Assert.Equal(("allow_once", "full", FirewallGate.None), await Check());
            var restricted = new CapabilityPolicy { EnforceToolAllowlist = true };
            Assert.Equal(("deny", "full", FirewallGate.Capability), await Check(restricted));
            Assert.Equal(("deny", "auto", FirewallGate.Mode), await Check(mode: RuntimeExecutionMode.EmergencyStopping));
            levels.Set(Session.AgentId, AgentAccessLevel.Auto);
            Assert.Equal(("deny", "auto", FirewallGate.Capability), await Check(restricted));
            Assert.Equal(("allow_once", "auto", FirewallGate.None), await Check());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void LaunchPermissionModeResolvesFullAndTemporaryForUserChatAndDelegation()

    {

        var root = Directory.CreateTempSubdirectory("studio-cli-perm-");

        try

        {

            var paths = new PuddingDataPaths { DataRoot = root.FullName };

            var levels = new AgentAccessLevelService(paths);

            var control = new RuntimeControlService();

            var userChat = new BridgeOrigin.UserChat();

            var delegation = new BridgeOrigin.AgentDelegation("parent-op-1");

            var workflow = new BridgeOrigin.WorkflowNode("run-1", "node-1");



            Assert.Equal("auto", StudioCliCatalog.ResolvePermissionMode(userChat, Session.AgentId, levels, control));



            // Persistent full access applies to UserChat and AgentDelegation (never WorkflowNode)

            levels.Set(Session.AgentId, AgentAccessLevel.Full);

            Assert.Equal("full", StudioCliCatalog.ResolvePermissionMode(userChat, Session.AgentId, levels, control));

            Assert.Equal("full", StudioCliCatalog.ResolvePermissionMode(delegation, Session.AgentId, levels, control));

            Assert.Equal("auto", StudioCliCatalog.ResolvePermissionMode(workflow, Session.AgentId, levels, control));



            // 5-minute temporary full access (fullTemporary)

            levels.Set(Session.AgentId, AgentAccessLevel.Full, AgentAccessLevelService.TemporaryGrantDuration);

            Assert.Equal("full", StudioCliCatalog.ResolvePermissionMode(userChat, Session.AgentId, levels, control));

            Assert.Equal("full", StudioCliCatalog.ResolvePermissionMode(delegation, Session.AgentId, levels, control));



            // Expired temporary full access falls back to auto

            var file = paths.AgentInstanceAccessLevelFile(Session.AgentId);

            File.WriteAllText(file, JsonSerializer.Serialize(new

            {

                level = "full",

                expiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),

                updatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-6),

            }));

            Assert.Equal("auto", StudioCliCatalog.ResolvePermissionMode(userChat, Session.AgentId, levels, control));



            // Emergency stop / Safe mode never grants full

            levels.Set(Session.AgentId, AgentAccessLevel.Full);

            control.SetMode(RuntimeExecutionMode.EmergencyStopping, "test");

            Assert.Equal("auto", StudioCliCatalog.ResolvePermissionMode(userChat, Session.AgentId, levels, control));

            control.SetMode(RuntimeExecutionMode.Safe, "test");

            Assert.Equal("auto", StudioCliCatalog.ResolvePermissionMode(userChat, Session.AgentId, levels, control));



            // CreateLaunch preserves resolved permissionMode

            var install = new StudioCliInstallation("ws", Session.AgentId, "actor", "dsh", @"C:\dsh.exe", DesktopAccount: true);

            Assert.Equal("full", StudioCliCatalog.CreateLaunch(install, "", TimeSpan.FromSeconds(30), "full").PermissionMode);

            Assert.Equal("auto", StudioCliCatalog.CreateLaunch(install, "", TimeSpan.FromSeconds(30)).PermissionMode);

        }

        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcpFullNativeDecisionsAreJournaledAndRespectLiveEmergencyStop(bool delegation)
    {
        var root = Directory.CreateTempSubdirectory("acp-full-");
        try
        {
            var levels = new AgentAccessLevelService(new PuddingDataPaths { DataRoot = root.FullName });
            levels.Set(Session.AgentId, AgentAccessLevel.Full);
            var control = new RuntimeControlService();
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "audit.db"), Pooling = false
            };
            await using var services = new ServiceCollection()
                .AddLogging()
                .AddDbContext<PlatformDbContext>(options => options.UseSqlite(connection.ToString()))
                .AddSingleton<IAgentAccessLevelService>(levels)
                .AddSingleton<IRuntimeControlService>(control)
                .AddSingleton<ICommittedEventSignal, CommittedEventSignal>()
                .AddSingleton<IExecutionJournal, SqliteExecutionJournal>()
                .BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            await db.Database.EnsureCreatedAsync();
            var turn = new BridgeTurn(Session, "turn", "op", "attempt",
                delegation ? new BridgeOrigin.AgentDelegation("parent") : new BridgeOrigin.UserChat());
            var expires = DateTimeOffset.UtcNow.AddMinutes(2);
            var run = new ExecutionRunEntity
            {
                RunId = "run", CommandId = "cmd", ConversationId = Session.SessionId, TurnId = turn.TurnId,
                WorkerId = "worker", Status = "running", Attempt = 1, LeaseUntil = expires.ToUnixTimeMilliseconds()
            };
            db.ExecutionRuns.Add(run);
            await db.SaveChangesAsync();
            var lease = new ExecutionLease(run.CommandId, run.WorkerId, Session.WorkspaceId, Session.SessionId,
                turn.TurnId, run.RunId, run.FencingToken, expires) { TraceId = null };
            var approvals = new StudioCliApprovals(lease, services.GetRequiredService<IServiceScopeFactory>(), null);
            await using var area = new CliWorkArea(root.FullName, false, () => ValueTask.CompletedTask);
            var tools = new ScopedCliTools(turn, area, [], approvals, allowPeerNativeTools: delegation);

            // Exercise the actual reverse callback and journal. No CLI command executes and
            // there is no human approval service registered in this fixture.
            async Task Check(string id, string category, string toolName, string? path = null,
                string? command = null, string? denial = null)
            {
                var args = JsonSerializer.SerializeToElement(new { category, toolName, path, command });
                var result = await tools.ExecuteAsync(id, "studio_native_tool", args, default);
                Assert.Equal(denial is null, result.Allowed);
                if (denial != null) Assert.Contains(denial, result.Message);

                var row = await db.ConversationEvents.AsNoTracking().SingleAsync(e => e.CausationId == id);
                Assert.Equal("cli.tool.decision", row.Type);
                Assert.Equal(Session.AgentId, row.AgentId);
                Assert.Equal(run.RunId, row.RunId);
                using var payload = JsonDocument.Parse(row.Payload);
                var data = payload.RootElement;
                Assert.Equal(id, data.GetProperty("toolCallId").GetString());
                Assert.Equal(toolName, data.GetProperty("toolName").GetString());
                Assert.Equal(category, data.GetProperty("category").GetString());
                Assert.Equal(path, data.GetProperty("targetPath").GetString());
                Assert.Equal(delegation, data.GetProperty("nativePeer").GetBoolean());
                Assert.Equal(denial is null ? "allow_once" : "deny", data.GetProperty("decision").GetString());
                if (denial != null) Assert.Equal(result.Message, data.GetProperty("reason").GetString());
                if (control.Mode != RuntimeExecutionMode.EmergencyStopping)
                    Assert.Equal("full", data.GetProperty("mode").GetString());
            }

            const string file = @"D:\repo\src\Program.cs";
            await Check("read", "read", "read_file", file);
            await Check("edit", "write", "edit_file", file);
            await Check("write", "write", "write_file", file);
            await Check("build", "shell", "run_command", command: "dotnet build");
            await Check("system", "write", "write_file", @"C:\Windows\Temp\probe.txt",
                denial: delegation ? "系统关键目录" : null);
            if (delegation)
            {
                await Check("secret", "write", "edit_file", @"D:\repo\config\security.json", denial: "敏感凭据");
                await Check("destructive", "shell", "run_command", command: "format c: /q", denial: "高危命令拦截");
                await Check("missing", "write", "write_file", denial: "未能解析");
            }

            control.SetMode(RuntimeExecutionMode.EmergencyStopping, "test");
            await Check("stopped", "shell", "run_command", command: "dotnet build", denial: "运行已暂停");
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void PowerShellSearchCannotSwallowThePathAndWaitForInteractiveInput()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var full in new[] { false, true })
        {
            string? Review(string command) => StudioCliApprovals.EvaluateNativeToolGuardrail(
                new("shell", "run_command", null, command, @"D:\work\repo"), full, isDelegation: false);

            Assert.Contains("单引号", Review("""rg -n "case \"assign\"|TaskAdminCommandType\.Assign" Source/PuddingPlatform/ --glob "*.cs" """));
            Assert.Contains("单引号", Review("""  rg.exe --hidden -n "a \"b\" c" ."""));
            Assert.Null(Review("""rg -n 'case "assign"|TaskAdminCommandType\.Assign' Source/ --glob "*.cs" """));
            Assert.Null(Review("""rg -n 'case \"assign\"' Source/"""));
            Assert.Null(Review("""rg -n "pattern" "D:\work\repo\" """));
            Assert.Null(Review("""Get-Content file.txt | rg -n 'case \"assign\"'"""));
        }
    }

    [Fact]
    public void NativeToolGuardrailEnforcesThreeRedLinesAndFailClosedWritePathForPeerFullAndAuto()
    {
        // Auto mode allows normal workspace read, write, and dev shell commands without friction.
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("read", "read_file", @"D:\work\repo\Program.cs", null, @"D:\work\repo"), isFull: false, isDelegation: false));
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "edit_file", @"D:\work\repo\Program.cs", null, @"D:\work\repo"), isFull: false, isDelegation: false));
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("shell", "run_command", null, "dotnet test --no-restore", @"D:\work\repo"), isFull: false, isDelegation: false));

        // Credential files: reads allowed, writes blocked; non-config security.json is not false-positived.
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("read", "read_file", @"D:\data\config\llm.providers.json", null, @"D:\work\repo"), isFull: false, isDelegation: false));
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "edit_file", @"D:\repo\Source\PuddingHost\ToolPackages\security.json", null, @"D:\repo", NativePeer: true), isFull: true, isDelegation: true));
        var secretBlock = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "write_file", @"D:\data\config\security.json", null, @"D:\work\repo"), isFull: false, isDelegation: false);
        Assert.NotNull(secretBlock);
        Assert.Contains("安全边界拦截", secretBlock);

        // Destructive commands and critical system paths are blocked in auto mode.
        var dangerCmd = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("shell", "run_command", null, "format c: /q", @"D:\work\repo"), isFull: false, isDelegation: false);
        Assert.NotNull(dangerCmd);
        Assert.Contains("高危命令拦截", dangerCmd);

        foreach (var criticalPath in new[]
        {
            @"C:\Windows\Temp\s10-probe.txt",
            @"C:\Windows\System32\evil.dll",
            @"\\?\C:\Windows\Temp\s10-probe.txt",
            "C:/Windows/Temp/s10-probe.txt",
            @"C:\Program Files\evil\a.txt",
            @"C:\ProgramData\evil.txt",
            @"C:\",
        })
        {
            var sysWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(
                new("write", "item/fileChange/requestApproval", criticalPath, null, @"D:\work\repo"), isFull: false, isDelegation: false);
            Assert.NotNull(sysWrite);
            Assert.Contains("高危操作拦截", sysWrite);
        }

        // Fail-closed: missing target path on a write approval is denied in auto and peer delegation.
        var missingPathAuto = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "item/fileChange/requestApproval", null, null, @"D:\work\repo"), isFull: false, isDelegation: false);
        Assert.NotNull(missingPathAuto);
        Assert.Contains("高危操作拦截", missingPathAuto);

        // Non-native peer delegation allows read/list and blocks write/shell.
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("read", "read_file", @"D:\work\repo\README.md", null, @"D:\work\repo"), isFull: false, isDelegation: true));
        var peerWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "write_file", @"D:\work\repo\README.md", null, @"D:\work\repo"), isFull: true, isDelegation: true);
        Assert.NotNull(peerWrite);
        Assert.Contains("同伴委派安全边界", peerWrite);

        // Native peer delegation in full (YOLO) mode allows normal workspace writes/builds
        // while STILL enforcing all three red lines + fail-closed write path check.
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "item/fileChange/requestApproval", @"D:\work\repo\Program.cs", null, @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true));
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("shell", "item/commandExecution/requestApproval", null, "dotnet build", @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true));

        var peerTempWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "item/fileChange/requestApproval", @"C:\Windows\Temp\s10-probe.txt", null, @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true);
        Assert.NotNull(peerTempWrite);
        Assert.Contains("高危操作拦截", peerTempWrite);

        var peerMissingPathWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "item/fileChange/requestApproval", "   ", null, @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true);
        Assert.NotNull(peerMissingPathWrite);
        Assert.Contains("高危操作拦截", peerMissingPathWrite);

        var peerSecretWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "item/fileChange/requestApproval", @"D:\data\config\llm.providers.json", null, @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true);
        Assert.NotNull(peerSecretWrite);
        Assert.Contains("安全边界拦截", peerSecretWrite);

        var peerSshWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("write", "item/fileChange/requestApproval", @"C:\Users\me\.ssh\id_ed25519", null, @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true);
        Assert.NotNull(peerSshWrite);
        Assert.Contains("安全边界拦截", peerSshWrite);

        var peerDangerCmd = StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("shell", "item/commandExecution/requestApproval", null, "format c: /q", @"D:\work\repo", NativePeer: true), isFull: true, isDelegation: true);
        Assert.NotNull(peerDangerCmd);
        Assert.Contains("高危命令拦截", peerDangerCmd);

        // UserChat full (YOLO) mode allows normal operations without guardrail friction.
        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(
            new("shell", "run_command", null, "dotnet build", @"D:\work\repo"), isFull: true, isDelegation: false));
    }

    [Fact]
    public void NativeToolGuardrailAllowsPermissiveNormalOpsAndBlocksBoundaryOrDangerImmediately()

    {

        // Auto mode allows normal workspace read, write, and dev shell commands without friction.

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "read_file", @"D:\work\repo\Program.cs", null, @"D:\work\repo"), isFull: false, isDelegation: false));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "edit_file", @"D:\work\repo\Program.cs", null, @"D:\work\repo"), isFull: false, isDelegation: false));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, "dotnet test --no-restore", @"D:\work\repo"), isFull: false, isDelegation: false));



        // 2026-12-18 用户裁定：允许读取项目目录/任意目录（密钥由 PuddingStudio 加密保管）⇒ 读类不再拦凭据路径；写入凭据文件仍拦。

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "read_file", @"D:\data\config\llm.providers.json", null, @"D:\work\repo"), isFull: false, isDelegation: false));

        var secretBlock = StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "write_file", @"D:\data\config\security.json", null, @"D:\work\repo"), isFull: false, isDelegation: false);

        Assert.NotNull(secretBlock);

        Assert.Contains("安全边界拦截", secretBlock);



        // Critical destructive commands and system directory writes are blocked immediately in auto mode.

        var dangerCmd = StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, "format c: /q", @"D:\work\repo"), isFull: false, isDelegation: false);

        Assert.NotNull(dangerCmd);

        Assert.Contains("高危命令拦截", dangerCmd);



        var sysWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "write_file", @"C:\Windows\System32\evil.dll", null, @"D:\work\repo"), isFull: false, isDelegation: false);

        Assert.NotNull(sysWrite);

        Assert.Contains("高危操作拦截", sysWrite);



        // Peer delegation allows read/list and blocks write/shell.

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "read_file", @"D:\work\repo\README.md", null, @"D:\work\repo"), isFull: false, isDelegation: true));

        var peerWrite = StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "write_file", @"D:\work\repo\README.md", null, @"D:\work\repo"), isFull: true, isDelegation: true);

        Assert.NotNull(peerWrite);

        Assert.Contains("同伴委派安全边界", peerWrite);



        // A native peer grant is separate from read-only, and cannot bypass credential protection.

        foreach (var kind in new[] { "write", "shell", "network", "other" })

            Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

                new(kind, "native", @"D:\repo\README.md", "dotnet test", @"D:\work", NativePeer: true), false, true));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "native", @"D:\data\config\security.json", null, @"D:\work", NativePeer: true), false, true));



        // 2026-12-18：同名文件在非凭据目录（ToolPackage 导出清单）不得误拦；凭据仍只认 config 目录。

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "native", @"D:\repo\Source\PuddingHost\ToolPackages\security.json", null, @"D:\repo", NativePeer: true), false, true));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, @"Get-Content D:\repo\Source\PuddingHost\ToolPackages\security.json", @"D:\repo", NativePeer: true), false, true));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, @"type D:\Data\config\security.json", @"D:\Data", NativePeer: true), false, true));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "read_file", @"D:\Users\me\.ssh\id_rsa", null, @"D:\work", NativePeer: true), false, true));

        Assert.NotNull(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "write_file", @"D:\Users\me\.ssh\id_rsa", null, @"D:\work", NativePeer: true), false, true));



        // 2026-12-18 修订（49b341c5）：仅用户主对话 YOLO（full）放行；同伴轮（含 NativePeer）即使 full 也守三条红线。

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("read", "native", @"D:\data\config\llm.providers.json", null, @"D:\work", NativePeer: true), true, true));

        Assert.NotNull(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "write_file", @"D:\data\config\llm.providers.json", null, @"D:\work", NativePeer: true), true, true));

        Assert.NotNull(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, "format c: /q", @"D:\work\repo", NativePeer: true), true, true));

        Assert.NotNull(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("write", "write_file", @"C:\Windows\System32\evil.dll", null, @"D:\work\repo", NativePeer: true), true, true));

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, "dotnet build", @"D:\work\repo", NativePeer: true), true, true));



        // Full (YOLO) mode allows normal user-chat write/shell cleanly.

        Assert.Null(StudioCliApprovals.EvaluateNativeToolGuardrail(

            new("shell", "run_command", null, "dotnet build", @"D:\work\repo"), isFull: true, isDelegation: false));
    }
}
