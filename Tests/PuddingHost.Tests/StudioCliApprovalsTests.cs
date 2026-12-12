using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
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
}
