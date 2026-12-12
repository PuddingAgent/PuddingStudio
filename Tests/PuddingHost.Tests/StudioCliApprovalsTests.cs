using System.Text.Json;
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
