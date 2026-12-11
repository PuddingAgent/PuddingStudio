using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingHost.Services;

public sealed record StudioCliInstallation(string WorkspaceId, string AgentId, string ActorId, string Driver,
    string? Executable = null, string? Node = null, bool DesktopAccount = false, string[]? Tools = null)
{
    public RuntimeBridgeProviderBinding Binding => new("cli:" + Driver, ExternalToolRuntimeBridge.Key(
        JsonSerializer.Serialize(new { WorkspaceId, AgentId, ActorId, Driver, Executable, Node, DesktopAccount, Tools })));
}

public sealed class StudioCliCatalog(PuddingDataPaths paths) : IRuntimeBridgeBindingResolver
{
    public StudioCliInstallation? Find(string workspace, string agent, string? actor)
    {
        var file = paths.SystemConfigFile("studio-cli.json");
        if (!File.Exists(file)) return null;
        var installs = JsonSerializer.Deserialize<StudioCliInstallation[]>(File.ReadAllBytes(file), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Invalid CLI installation list.");
        var install = installs.SingleOrDefault(i => i.WorkspaceId == workspace && i.AgentId == agent);
        if (install is null) return null;
        if (string.IsNullOrWhiteSpace(actor) || actor != install.ActorId)
            throw new UnauthorizedAccessException("CLI installation is unavailable for this account.");
        if (install.Driver is not ("codex" or "dsh" or "antigravity") || install.Driver == "codex" && install.Executable == null ||
            (install.Tools ?? []).Any(t => install.Driver != "codex" || t is not ("studio_turn_context" or "studio_save_note")) ||
            new[] { install.Node, install.Executable }.Any(p => p != null && !Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("Invalid CLI installation configuration.");
        return install;
    }
    public RuntimeBridgeProviderBinding Resolve(string workspaceId, string agentId, string? actorId) =>
        Find(workspaceId, agentId, actorId)?.Binding ?? RuntimeBridgeProviderBinding.BuiltIn;
}

public sealed class StudioRuntimeBridgeFactory(BuiltInApiRuntimeBridgeFactory builtIn, StudioCliCatalog catalog,
    PuddingDataPaths paths, IWorkspaceIsolationManager isolation, IServiceScopeFactory scopes)
    : IAgentRuntimeBridgeFactory<TurnExecutionContext>
{
    public IAgentRuntimeBridge Bind(TurnExecutionContext context)
    {
        if (context.ExecutionProvider == RuntimeBridgeProviderBinding.BuiltIn) return builtIn.Bind(context);
        var turn = context.ToBridgeTurn();
        var install = catalog.Find(turn.Session.WorkspaceId, turn.Session.AgentId, turn.Session.ActorId);
        if (install == null || install.Binding != context.ExecutionProvider || context.CliLease == null)
            throw new UnauthorizedAccessException("CLI installation or execution lease is no longer valid.");
        var tools = install.Tools ?? [];
        var receiptRoot = Path.Combine(paths.RuntimeRoot, "cli-receipts", install.Binding.Revision);
        Directory.CreateDirectory(receiptRoot);
        var node = install.Node ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        var launch = new CliLaunch(node, Path.Combine(AppContext.BaseDirectory, "Tools",
            "StudioCliAgents", "hosted-turn.mjs"), install.Driver, install.Executable,
            "", Path.Combine(receiptRoot, ExternalToolRuntimeBridge.Key(context.CommandId) + ".sqlite"),
            install.DesktopAccount, TimeSpan.FromSeconds(context.MaxElapsedSeconds is > 0 ? context.MaxElapsedSeconds.Value : 180));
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
        return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, tools, Acquire,
            new StudioCliApprovals(context.CliLease, scopes));
    }
}

internal sealed class StudioCliApprovals(ExecutionLease lease, IServiceScopeFactory scopes) : ICliApprovalGate
{
    public async Task<string> RequestAsync(CliApprovalRequest req, CancellationToken ct)
    {
        var a = req.Approval;
        await using var scope = scopes.CreateAsyncScope();
        var journal = scope.ServiceProvider.GetRequiredService<IExecutionJournal>();
        var ledger = scope.ServiceProvider.GetRequiredService<IConversationEventStore>();
        var payload = JsonSerializer.SerializeToElement(new { approvalId = a.RequestId, toolCallId = a.ToolCallId,
            toolName = req.Tool, actorId = a.Turn.Session.ActorId, source = "studio-cli", description = req.Note ?? req.Tool,
            expiresAt = req.ExpiresAt, allowedDecisions = new[] { "allow_once", "deny" } });
        NewConversationEvent Event(string type, JsonElement body) => new("cli:" + a.RequestId + ":" + type, type, 1, lease.WorkspaceId,
            lease.TurnId, lease.CommandId, lease.RunId, null, a.RequestId, a.ToolCallId, null, body,
            AgentId: a.Turn.Session.AgentId, ProducerComponent: "studio.cli");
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
