using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingAgentHub.Contracts;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingWorkspaceIsolation.Contracts;
using PuddingPlatform.Services.AgentChat;

namespace PuddingHost.Services;

public sealed class StudioCliCatalog(PuddingDataPaths paths) : IRuntimeBridgeBindingResolver, IWorkspaceCliInstallations
{
    private readonly StudioCliRegistry registry = new(paths.SystemConfigFile("studio-cli.json"));

    public IReadOnlyList<CliInstallationOption> List(string workspaceId, string actorId) =>
        registry.List(workspaceId, actorId).Select(i => new CliInstallationOption(
            i.Id, i.DisplayName ?? i.Driver, i.Driver, i.Tools ?? [], i.AgentId)).ToArray();

    public async Task<IReadOnlyList<CliToolOption>> DiscoverAsync(string workspaceId, string actorId, bool canEnable, CancellationToken ct)
    {
        var enabled = List(workspaceId, actorId);
        return await Task.WhenAll(LocalCliDiscovery.Scan().Select(async tool => new CliToolOption(tool.Driver, tool.Name,
            tool.Executable != null, await LocalCliDiscovery.VersionAsync(tool, canEnable, ct), tool.Supported, canEnable,
            enabled.Where(i => i.Driver == tool.Driver).ToArray())));
    }

    public (string InstallationId, Action? Undo) EnableLocal(string workspaceId, string actorId, string driver)
    {
        var tool = LocalCliDiscovery.Scan().FirstOrDefault(t => t.Driver == driver && t.Supported && t.Executable != null)
            ?? throw new ArgumentException("工具当前不可用，请安装后重新扫描。");
        var grant = registry.Enable(workspaceId, actorId, tool);
        return (grant.Installation.Id, grant.Undo);
    }

    public void Require(string workspaceId, string actorId, string installationId) =>
        registry.Require(workspaceId, actorId, installationId);

    internal static CliLaunch CreateLaunch(StudioCliInstallation install, string journal, TimeSpan timeout) =>
        new(install.Node ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe"),
            Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents", "hosted-turn.mjs"),
            install.Driver, install.Executable, AppContext.BaseDirectory, journal, install.DesktopAccount, timeout);

    public Task<IReadOnlyDictionary<string, string>> ListModelsAsync(string workspaceId, string actorId, string agentId, CancellationToken ct)
    {
        var install = Find(workspaceId, agentId, actorId, out var manifest);
        if (install == null || manifest?.WorkspaceId != workspaceId || manifest.AgentInstanceId != agentId)
            throw new UnauthorizedAccessException();
        return new HostedCliProcess(CreateLaunch(install, "", TimeSpan.FromSeconds(15))).ListModelsAsync(ct);
    }

    public StudioCliInstallation? Find(string workspace, string agent, string? actor, out AgentInstanceManifest? manifest)
    {
        if (string.IsNullOrWhiteSpace(agent) || agent is "." or ".." || Path.GetFileName(agent) != agent)
            throw new ArgumentException("Invalid agent ID.", nameof(agent));
        manifest = null;
        var file = Path.Combine(paths.AgentInstanceRoot(agent), "manifest.json");
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(stream, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid agent manifest.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        if (manifest?.CliBinding is not { } binding)
            return registry.FindDirect(workspace, actor, agent);
        if (manifest.WorkspaceId != workspace || manifest.AgentInstanceId != agent || binding.ActorId != actor ||
            !File.Exists(paths.WorkspaceAgentRefFile(workspace, agent)))
            throw new UnauthorizedAccessException("当前账号无权使用此智能体绑定的 CLI 安装。");
        return registry.Require(workspace, actor, binding.InstallationId);
    }

    public RuntimeBridgeProviderBinding Resolve(string workspaceId, string agentId, string? actorId) =>
        Find(workspaceId, agentId, actorId, out _) is { } i
            ? new("cli:" + i.Driver, i.Revision)
            : RuntimeBridgeProviderBinding.BuiltIn;

    public async Task<CliPeer?> ContactAsync(string workspace, string actor, string agent, AgentMainSessionResolver sessions, CancellationToken ct)
    {
        try
        {
            var install = Find(workspace, agent, actor, out var manifest);
            if (manifest is not { IsEnabled: true, IsFrozen: false } || manifest.WorkspaceId != workspace ||
                manifest.AgentInstanceId != agent || !File.Exists(paths.WorkspaceAgentRefFile(workspace, agent))) return null;
            if (install != null) return new(agent, manifest.DisplayName ?? agent, install.Driver);
            // A built-in contact is granted by its existing, actor-owned main session.
            // Discovery must never create a main session in order to grant access.
            var main = await sessions.ResolveKnownAsync(workspace, actor, agent, manifest.MainSessionId, ct);
            return main is { SessionRole: SessionRole.Main } && (main.PrincipalId ?? main.AgentInstanceId) == agent
                ? new(agent, manifest.DisplayName ?? agent, "api") : null;
        }
        catch (UnauthorizedAccessException) { return null; }
    }
}

public sealed class StudioRuntimeBridgeFactory(BuiltInApiRuntimeBridgeFactory builtIn, StudioCliCatalog catalog,
    PuddingDataPaths paths, IWorkspaceIsolationManager isolation, IServiceScopeFactory scopes, PuddingAgentHub.HubPairRateLimit rate)
    : IAgentRuntimeBridgeFactory<TurnExecutionContext>
{
    public IAgentRuntimeBridge Bind(TurnExecutionContext context)
    {
        if (context.ExecutionProvider == RuntimeBridgeProviderBinding.BuiltIn) return builtIn.Bind(context);
        var turn = context.ToBridgeTurn();
        var install = catalog.Find(turn.Session.WorkspaceId, turn.Session.AgentId, turn.Session.ActorId, out var manifest);
        if (install == null || new RuntimeBridgeProviderBinding("cli:" + install.Driver, install.Revision) != context.ExecutionProvider || context.CliLease == null)
            throw new UnauthorizedAccessException("CLI installation or execution lease is no longer valid.");
        var tools = install.Tools ?? [];
        var receiptRoot = Path.Combine(paths.RuntimeRoot, "cli-receipts", install.Revision);
        Directory.CreateDirectory(receiptRoot);
        var launch = StudioCliCatalog.CreateLaunch(install, Path.Combine(receiptRoot, ExternalToolRuntimeBridge.Key(context.CommandId) + ".sqlite"),
            TimeSpan.FromSeconds(context.MaxElapsedSeconds is > 0 ? context.MaxElapsedSeconds.Value : 180));
        async Task<CliWorkArea> Acquire(CancellationToken ct)
        {
            var write = tools.Contains("studio_save_note", StringComparer.Ordinal);
            var mode = write ? WorkspaceIsolationMode.IsolatePerNode : WorkspaceIsolationMode.DirectoryWeakIsolation;
            var lease = await isolation.AcquireAsync(new()
            {
                WorkspaceRoot = paths.WorkspaceRoot(install.WorkspaceId), PipelineStorageRoot = Path.Combine(paths.RuntimeRoot, "cli-work"),
                RunId = context.RunId, NodeId = ExternalToolRuntimeBridge.Key(context.CommandId)[..16],
                Policy = new() { Mode = mode, FallbackMode = mode, BranchPrefix = "pudding/cli" }
            }, ct);
            async ValueTask Release()
            {
                // Approved notes remain available in the task's worktree. Empty leases are reclaimed at idle.
                if (write && Directory.EnumerateFiles(lease.WorkingDirectoryPath, "studio-note-*.txt").Any()) return;
                await isolation.ReleaseAsync(lease, removeBranch: true, CancellationToken.None);
            }
            return new(lease.WorkingDirectoryPath, lease.EffectiveMode == WorkspaceIsolationMode.IsolatePerNode, Release);
        }
        var role = manifest?.CliBinding == null ? null : string.Join("\n",
            new[] { manifest.Role, manifest.Description, manifest.SystemPrompt }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (turn.Origin is BridgeOrigin.AgentDelegation)
        {
            // A peer can request a reply, never the user's history, peer directory,
            // approval rights or interactive native session.
            if (manifest is not { IsEnabled: true, IsFrozen: false } || turn.Session.ActorId is not { } actor)
                throw new UnauthorizedAccessException("对方已停用或不可用。");
            var folder = Path.Combine(paths.RuntimeRoot, "cli-peer-work",
                ExternalToolRuntimeBridge.Key(context.CommandId));
            var scope = new HubScope(new(turn.Session.WorkspaceId, actor, turn.Session.AgentId),
                turn.Session.SessionId, turn.TurnId, 1, HubMode.Standalone, manifest.Role ?? "助手",
                folder, HubPermissions.None, [], context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout,
                0, 0, turn.TaskId);
            var session = new CliSessionContext(
                new CliSessionRunner(Path.Combine(paths.RuntimeRoot, "cli-session-bindings")), scope,
                (_, _) => throw new UnauthorizedAccessException(), Model: manifest.CliModelId);
            return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, [],
                _ => Task.FromResult(new CliWorkArea(Directory.CreateDirectory(folder).FullName,
                    false, () => ValueTask.CompletedTask)),
                new StudioCliApprovals(context.CliLease, scopes, context.CapabilityPolicy), role, session: session);
        }
        var mailbox = new StudioCliPeerMailbox(turn, catalog, scopes, context.CliLease);
        var managed = context.IsCliMainSession && turn.Origin is BridgeOrigin.UserChat &&
            install.Driver is ("dsh" or "codex" or "antigravity") && manifest != null;
        return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, tools, Acquire,
            new StudioCliApprovals(context.CliLease, scopes, context.CapabilityPolicy), role, mailbox, openHub: managed
                ? ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.CliLease, rate).OpenAsync(
                    manifest!.Role ?? manifest.DisplayName ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId)
                : null);
    }
}

internal sealed class StudioCliApprovals(ExecutionLease lease, IServiceScopeFactory scopes, CapabilityPolicy? policy) : ICliApprovalGate
{
    internal static async Task<(string Decision, string Mode, FirewallGate Gate)> ReviewListingAsync(
        BridgeSession session, CliDirectoryListing listing, CapabilityPolicy? policy,
        IAgentAccessLevelService levels, RuntimeExecutionMode runtimeMode, IAgentFirewall firewall, CancellationToken ct)
    {
        // Use the same agent-scoped setting as Chat's access-level selector. Re-read
        // on every request so revocation and temporary access expiry take effect.
        var mode = levels.ResolveEffectiveMode(session.AgentId, runtimeMode);
        var result = await firewall.EvaluateAsync(new FirewallContext
        {
            WorkspaceId = session.WorkspaceId, SessionId = session.SessionId, AgentInstanceId = session.AgentId,
            UserId = session.ActorId, Policy = policy, RuntimeMode = mode,
            ToolId = "list_dir", WorkingDirectory = listing.WorkingDirectory,
            ArgumentsJson = JsonSerializer.Serialize(new { path = listing.Path, recursive = false })
        }, ct);
        var decision = result.Allowed ? "allow_once" :
            result.Disposition == ToolApprovalDecision.DeferredDependency ? "timeout" : "deny";
        return (decision, mode == RuntimeExecutionMode.Yolo ? "full" : "auto", result.DeniedAtGate);
    }

    public async Task<string> RequestAsync(CliApprovalRequest req, CancellationToken ct)
    {
        var a = req.Approval;
        await using var scope = scopes.CreateAsyncScope();
        var journal = scope.ServiceProvider.GetRequiredService<IExecutionJournal>();
        NewConversationEvent Event(string type, JsonElement body) => new("cli:" + a.RequestId + ":" + type, type, 1, lease.WorkspaceId,
            lease.TurnId, lease.CommandId, lease.RunId, null, a.RequestId, a.ToolCallId, null, body,
            AgentId: a.Turn.Session.AgentId, ProducerComponent: "studio.cli");
        if (req.DirectoryListing is { } listing)
        {
            var services = scope.ServiceProvider;
            var review = await ReviewListingAsync(a.Turn.Session, listing, policy,
                services.GetRequiredService<IAgentAccessLevelService>(), services.GetRequiredService<IRuntimeControlService>().Mode,
                services.GetRequiredService<IAgentFirewall>(), ct);
            var verdict = DateTimeOffset.UtcNow >= req.ExpiresAt ? "timeout" : review.Decision;
            // Fence the decision with the active execution lease before returning
            // it to ACP. No human approval request or synthetic actor response.
            await journal.AppendOutputAsync(lease, [Event("cli.tool.decision", JsonSerializer.SerializeToElement(new {
                approvalId = a.RequestId, toolCallId = a.ToolCallId, toolName = req.Tool, toolId = "list_dir",
                decision = verdict, mode = review.Mode, gate = review.Gate.ToString() }))], ct);
            return verdict;
        }
        var ledger = scope.ServiceProvider.GetRequiredService<IConversationEventStore>();
        var payload = JsonSerializer.SerializeToElement(new { approvalId = a.RequestId, toolCallId = a.ToolCallId,
            toolName = req.Tool, actorId = a.Turn.Session.ActorId, source = "studio-cli", description = req.Note ?? req.Tool,
            expiresAt = req.ExpiresAt, allowedDecisions = new[] { "allow_once", "deny" } });
        var appended = await journal.AppendOutputAsync(lease, [Event("approval.requested", payload)], ct);
        var cursor = appended.LastSequence;
        string decision = "timeout";
        while (DateTimeOffset.UtcNow < req.ExpiresAt)
        {
            var page = await ledger.ReadForwardAsync(lease.ConversationId, cursor, null, 64, ct);
            var resolved = page.Events.FirstOrDefault(e => e.Type == "approval.resolved" && e.RunId == lease.RunId &&
                e.TurnId == lease.TurnId && e.CommandId == lease.CommandId && e.CorrelationId == a.RequestId &&
                e.Payload.GetProperty("decidedBy").GetString() == a.Turn.Session.ActorId);
            if (resolved != null)
            {
                decision = resolved.Payload.GetProperty("decision").GetString() == "allow_once" ? "allow_once" : "deny";
                break;
            }
            if (page.Events.Count != 0) cursor = page.Events[^1].Sequence;
            if (!page.HasMore) await Task.Delay(150, ct);
        }
        // Fence the effect against lease loss even when the decision came from an authenticated actor.
        await journal.AppendOutputAsync(lease, [Event("cli.tool.decision", JsonSerializer.SerializeToElement(new {
            approvalId = a.RequestId, toolCallId = a.ToolCallId, toolName = req.Tool, decision }))], ct);
        return decision;
    }
}
