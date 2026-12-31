using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;
using PuddingAgentRuntimeBridge;
using PuddingCliQuota;
using PuddingCliRuntime;
using PuddingExecution.Contracts;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingWorkspaceIsolation.Contracts;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Agents;

namespace PuddingHost.Services;

public sealed class StudioCliCatalog(PuddingDataPaths paths, ILogger<StudioCliCatalog>? logger = null) : IRuntimeBridgeBindingResolver, IWorkspaceCliInstallations
{
    private static readonly TimeSpan ModelCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ModelQueryTimeout = TimeSpan.FromSeconds(30);
    private readonly StudioCliRegistry registry = new(paths.SystemConfigFile("studio-cli.json"));
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, IReadOnlyDictionary<string, string> Models)> modelCache = new(StringComparer.Ordinal);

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

    internal static string ResolveNodeExecutable()
    {
        var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        if (File.Exists(defaultPath)) return defaultPath;
        var fileName = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var trimmed = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed)) continue;
            var candidate = Path.Combine(trimmed, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return "node";
    }

    internal static string ResolvePermissionMode(BridgeOrigin origin, string? agentId,
        IAgentAccessLevelService? levels, IRuntimeControlService? control) =>
        origin is BridgeOrigin.UserChat or BridgeOrigin.AgentDelegation && levels != null && control != null &&
        levels.ResolveEffectiveMode(agentId, control.Mode) == RuntimeExecutionMode.Yolo
            ? "full"
            : "auto";

    internal static CliLaunch CreateLaunch(StudioCliInstallation install, string journal, TimeSpan timeout, string permissionMode = "auto")
    {
        var executable = install.Executable;
        if (string.IsNullOrWhiteSpace(executable) && install.Driver == "antigravity")
            executable = LocalCliDiscovery.Scan().FirstOrDefault(t => t.Driver == "antigravity")?.Executable;
        return new(install.Node ?? ResolveNodeExecutable(),
            Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents", "hosted-turn.mjs"),
            install.Driver, executable, AppContext.BaseDirectory, journal, install.DesktopAccount, timeout,
            PermissionMode: permissionMode);
    }

    public Task<IReadOnlyDictionary<string, string>> ListModelsAsync(string workspaceId, string actorId, string agentId, CancellationToken ct, bool refresh = false)
    {
        var install = Find(workspaceId, agentId, actorId, out var manifest);
        if (install == null || manifest?.WorkspaceId != workspaceId || manifest.AgentInstanceId != agentId)
        {
            logger?.LogWarning("[StudioCli] ListModels denied workspace={WorkspaceId} agent={AgentId} actor={ActorId} hasInstall={HasInstall}",
                workspaceId, agentId, actorId, install != null);
            throw new UnauthorizedAccessException("当前账号无权读取此智能体的 CLI 模型列表。");
        }
        return ListModelsForInstallationAsync(install, refresh, ct);
    }

    public Task<IReadOnlyDictionary<string, string>> ListModelsForSourceAsync(string workspaceId, string actorId, bool canEnableLocal,
        string? installationId, string? driver, CancellationToken ct, bool refresh = false)
    {
        if (string.IsNullOrWhiteSpace(actorId))
            throw new UnauthorizedAccessException("当前账号无权读取此 CLI 工具的模型列表。");

        StudioCliInstallation install;
        if (!string.IsNullOrWhiteSpace(installationId))
        {
            install = registry.Require(workspaceId, actorId, installationId.Trim());
            if (!string.IsNullOrWhiteSpace(driver) && !string.Equals(install.Driver, driver.Trim(), StringComparison.Ordinal))
                throw new ArgumentException("所选安装与工具类型不匹配。");
        }
        else if (!string.IsNullOrWhiteSpace(driver))
        {
            var normalizedDriver = driver.Trim();
            var existing = registry.List(workspaceId, actorId).FirstOrDefault(i => i.Driver == normalizedDriver);
            if (existing != null)
            {
                install = existing;
            }
            else
            {
                if (!canEnableLocal)
                    throw new UnauthorizedAccessException("当前账号无权启用此本机 CLI 工具。");
                var tool = LocalCliDiscovery.Scan().FirstOrDefault(t => t.Driver == normalizedDriver && t.Supported && t.Executable != null)
                    ?? throw new ArgumentException("工具当前不可用，请安装后重新扫描。");
                install = new(workspaceId, null, actorId, tool.Driver, tool.Executable,
                    DesktopAccount: tool.Driver == "dsh", InstallationId: "preview-" + tool.Driver, DisplayName: tool.Name);
            }
        }
        else
        {
            throw new ArgumentException("请指定 CLI 安装或工具类型。");
        }

        return ListModelsForInstallationAsync(install, refresh, ct);
    }

    private async Task<IReadOnlyDictionary<string, string>> ListModelsForInstallationAsync(StudioCliInstallation install, bool refresh, CancellationToken ct)
    {
        var launch = CreateLaunch(install, "", ModelQueryTimeout);
        var cacheKey = launch.Driver + "\0" + (launch.Executable ?? "");
        if (!refresh && modelCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Models;

        var models = await new HostedCliProcess(launch).ListModelsAsync(ct);
        if (models.Count > 0)
            modelCache[cacheKey] = (DateTimeOffset.UtcNow + ModelCacheTtl, models);
        else
            logger?.LogWarning("[StudioCli] ListModels returned empty driver={Driver}", launch.Driver);
        return models;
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

    internal static bool CanManageTasks(AgentInstanceManifest? manifest) =>
        IAgentManagementGrantChecker.Allows(manifest, IAgentManagementGrantChecker.Tasks);

    internal static bool CanManageAgents(AgentInstanceManifest? manifest) =>
        IAgentManagementGrantChecker.Allows(manifest, IAgentManagementGrantChecker.Agents);

    public RuntimeBridgeProviderBinding Resolve(string workspaceId, string agentId, string? actorId) =>
        Resolve(workspaceId, agentId, actorId, out _);

    internal RuntimeBridgeProviderBinding Resolve(string workspaceId, string agentId, string? actorId, out AgentInstanceManifest? manifest) =>
        Find(workspaceId, agentId, actorId, out manifest) is { } i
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

public sealed class StudioRuntimeBridgeFactory(
    [FromKeyedServices("built-in")] IAgentRuntimeBridgeFactory<TurnExecutionContext> builtIn, StudioCliCatalog catalog,
    PuddingDataPaths paths, IWorkspaceIsolationManager isolation, IServiceScopeFactory scopes,
    PuddingAgentHub.HubPairRateLimit rate, IWorkspaceProjectRootResolver projectRoots, StudioHubBudgetOptions? hubBudget = null,
    ICliQuotaService? cliQuotas = null,
    PuddingPlatform.Services.IVisualArtifactLocalFileResolver? imageFiles = null, IRemoteCliResolver? nodes = null,
    IHostApplicationLifetime? lifetime = null)
    : IAgentRuntimeBridgeFactory<TurnExecutionContext>
{
    internal static CliLaunch RouteCli(IRemoteCliResolver? control, StudioCliInstallation install, string agent, string? task,
        string journal, TimeSpan timeout, string permissionMode)
    {
        // A bound but unavailable node must never fall back to an execution on this host.
        var remote = control?.ResolveCli(install.WorkspaceId, agent, task);
        return remote == null ? StudioCliCatalog.CreateLaunch(install, journal, timeout, permissionMode) :
            new("", "", install.Driver, null, AppContext.BaseDirectory, journal, false, timeout,
                PermissionMode: permissionMode) { Remote = remote };
    }

    internal static TimeSpan TimeoutFor(BridgeOrigin origin, int? limit) =>
        TimeSpan.FromSeconds(origin is BridgeOrigin.TaskAssignment
            ? Math.Min(600, limit is > 0 ? limit.Value : 600)
            : limit is > 0 ? limit.Value : 180);

    // Release runs after the acquisition scope has ended. Capture only the factory and receipt keys.
    internal static async ValueTask ReleaseCrewAreaAsync(IServiceScopeFactory scopes, string workspace,
        string owner, string leaseId)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TaskCrewWorktrees>()
            .ReleaseIfCleanAndUnchangedAsync(workspace, owner, leaseId, CancellationToken.None);
    }

    public IAgentRuntimeBridge Bind(TurnExecutionContext context)
    {
        if (context.ExecutionProvider == RuntimeBridgeProviderBinding.BuiltIn)
        {
            if (context.AgentInstanceId is { } agent && agent.StartsWith("crew.", StringComparison.Ordinal)
                && context.WorkflowNode == null)
            {
                catalog.Find(context.WorkspaceId, agent, context.UserId, out var worker);
                var policy = BuiltInCrewTools.ForTurn(worker, context.WorkspaceId, agent, context.CapabilityPolicy);
                context = context with { CapabilityPolicy = policy };
            }
            else if (context.WorkflowNode == null)
            {
                context = context with { ToolDefinitions = BuiltInCrewTools.DescribeSpawn(context.ToolDefinitions) };
                if (context is { HubLease: { } lease, ExecutionIdentity: { TaskBoardRestricted: false,
                    TaskBoardUserId: { Length: > 0 } actor } identity, InvocationOrigin: BridgeOrigin.UserChat or BridgeOrigin.AgentDelegation }
                    && actor == context.UserId)
                {
                    var apiTurn = context.ToBridgeTurn();
                    var apiMailbox = new StudioCliPeerMailbox(apiTurn, catalog, scopes, lease, hubBudget);
                    var peers = new StudioChatHubTurn(apiTurn, paths, scopes, apiMailbox, lease, rate, hubBudget);
                    context = context with { ExecutionIdentity = identity with { PeerTurn = peers } };
                }
            }
            return builtIn.Bind(context);
        }
        var turn = context.ToBridgeTurn();
        var install = catalog.Find(turn.Session.WorkspaceId, turn.Session.AgentId, turn.Session.ActorId, out var manifest);
        if (install == null || new RuntimeBridgeProviderBinding("cli:" + install.Driver, install.Revision) != context.ExecutionProvider || context.HubLease == null)
            throw new UnauthorizedAccessException("CLI installation or execution lease is no longer valid.");
        // Snapshot once per turn. A path edit must not split the isolation lease and the Hub cwd.
        // Only an explicit project replaces the private main/peer scratch directories.
        var projectDirectory = turn.Origin is BridgeOrigin.TaskDiscussion or BridgeOrigin.WorkflowNode ? null :
            projectRoots.TryGetConfiguredProjectBasePath(install.WorkspaceId);
        if (turn.Origin is BridgeOrigin.TaskAssignment)
        {
            if (!TaskAssignmentGuardrailContext.ValidProject(projectDirectory, paths)) projectDirectory = null;
        }
        else if (projectDirectory != null && !Directory.Exists(projectDirectory))
            throw new DirectoryNotFoundException("工作区的项目目录不可用，请检查工作区设置中的项目路径。");
        var tools = install.Tools ?? [];
        var receiptRoot = Path.Combine(paths.RuntimeRoot, "cli-receipts", install.Revision);
        Directory.CreateDirectory(receiptRoot);
        var permissionMode = "auto";
        if (turn.Origin is BridgeOrigin.UserChat or BridgeOrigin.AgentDelegation)
        {
            using var modeScope = scopes.CreateScope();
            permissionMode = StudioCliCatalog.ResolvePermissionMode(
                turn.Origin,
                turn.Session.AgentId,
                modeScope.ServiceProvider.GetService<IAgentAccessLevelService>(),
                modeScope.ServiceProvider.GetService<IRuntimeControlService>());
        }
        var launch = RouteCli(nodes, install, turn.Session.AgentId, turn.TaskId,
            Path.Combine(receiptRoot, ExternalToolRuntimeBridge.Key(context.CommandId) + ".sqlite"),
            TimeoutFor(turn.Origin, context.MaxElapsedSeconds), permissionMode);
        if (launch.Remote != null && lifetime != null) launch = launch with { HostStopping = lifetime.ApplicationStopping };
        if (turn.Origin is BridgeOrigin.WorkflowNode)
        {
            if (context.WorkflowNode is not { RouteSource: "workflow.cli" } node ||
                manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
                node.ProviderId != context.ExecutionProvider.ProviderId || node.ModelId != install.Revision)
                throw new UnauthorizedAccessException("Workflow CLI grant unavailable.");
            using var scope = scopes.CreateScope();
            return new StudioWorkflowBridge(turn, node, context.CommandId, context.RunId, launch,
                scope.ServiceProvider.GetRequiredService<PuddingCode.Pipelines.IWorkflowNodeTurnQueue>());
        }
        async Task<CliWorkArea> Acquire(CancellationToken ct)
        {
            var write = tools.Contains("studio_save_note", StringComparer.Ordinal);
            var mode = write ? WorkspaceIsolationMode.IsolatePerNode : WorkspaceIsolationMode.DirectoryWeakIsolation;
            var request = new WorkspaceIsolationAcquireRequest()
            {
                WorkspaceRoot = projectDirectory ?? paths.WorkspaceRoot(install.WorkspaceId),
                PipelineStorageRoot = Path.Combine(paths.RuntimeRoot, "cli-work"),
                RunId = context.RunId, NodeId = ExternalToolRuntimeBridge.Key(context.CommandId)[..16],
                Policy = new() { Mode = mode, FallbackMode = mode, BranchPrefix = "pudding/cli" }
            };
            var crew = write && manifest?.Lifecycle == "TaskBound";
            WorkspaceIsolationLease lease;
            if (crew)
            {
                await using var areaScope = scopes.CreateAsyncScope();
                lease = await areaScope.ServiceProvider.GetRequiredService<TaskCrewWorktrees>()
                    .AcquireAsync(install.WorkspaceId, turn.Session.AgentId, request, ct);
            }
            else
                lease = await isolation.AcquireAsync(request, ct);
            async ValueTask Release()
            {
                if (CliQuotaService.IsAgyTool(install.Driver))
                    cliQuotas?.InvalidateCache(CliQuotaService.AgyTool);
                if (crew)
                {
                    await ReleaseCrewAreaAsync(scopes, install.WorkspaceId, turn.Session.AgentId, lease.LeaseId);
                    return;
                }
                // Approved notes remain available in the task's worktree. Empty leases are reclaimed at idle.
                if (write && Directory.EnumerateFiles(lease.WorkingDirectoryPath, "studio-note-*.txt").Any()) return;
                await isolation.ReleaseAsync(lease, removeBranch: true, CancellationToken.None);
            }
            return new(lease.WorkingDirectoryPath, lease.EffectiveMode == WorkspaceIsolationMode.IsolatePerNode, Release);
        }
        var role = manifest?.CliBinding == null ? null : string.Join("\n",
            new[] { manifest.Role, manifest.Description, manifest.SystemPrompt }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (turn.Origin is not (BridgeOrigin.TaskAssignment or BridgeOrigin.WorkflowNode) &&
            ProjectProfileStore.Resident(paths, install.WorkspaceId) is { Length: > 0 } resident)
            role = resident + "\n" + role;
        var budget = (hubBudget ?? StudioHubBudgetOptions.Default).Normalized();
        var mailbox = new StudioCliPeerMailbox(turn, catalog, scopes, context.HubLease, budget);
        if (turn.Origin is BridgeOrigin.TaskAssignment)
        {
            if (manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
                turn.Session.ActorId == null || turn.TaskId == null)
                throw new UnauthorizedAccessException("无法核实任务会话。");
            var assignment = new TaskAssignmentGuardrailContext(turn, projectDirectory, mailbox, cliQuotas, install.Driver);
            async Task<CliWorkArea> AcquireAssignment(CancellationToken ct)
            {
                await using var scope = scopes.CreateAsyncScope();
                // Revalidate before touching the repository. Hub mount checks again after acquisition.
                await mailbox.ReadAsync(true, ct, includeReplies: false);
                return await assignment.AcquireAsync(scope.ServiceProvider, manifest, paths, context.CommandId, ct);
            }
            var assignedBridge = new ExternalToolRuntimeBridge(turn, context.MessageText, launch, [], AcquireAssignment,
                new StudioCliApprovals(context.HubLease, scopes, context.CapabilityPolicy, assignment), role,
                openHub: ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.HubLease, rate, budget).OpenAsync(
                    manifest.Role ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId, peerDirectory: assignment.Area!.Directory));
            return new StudioCliImageBridge(assignedBridge, context, imageFiles);
        }
        if (turn.Origin is BridgeOrigin.TaskDiscussion)
        {
            // Discussion is always scratch-only, even for an otherwise writable agent.
            if (manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
                turn.Session.ActorId == null || turn.TaskId == null)
                throw new UnauthorizedAccessException("无法核实任务会话。");
            var directory = Path.Combine(paths.RuntimeRoot, "cli-discussion-work", ExternalToolRuntimeBridge.Key(context.CommandId));
            return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, [],
                _ => Task.FromResult(new CliWorkArea(Directory.CreateDirectory(directory).FullName, false, () => ValueTask.CompletedTask)),
                new StudioCliApprovals(context.HubLease, scopes, context.CapabilityPolicy), role,
                openHub: ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.HubLease, rate, budget).OpenAsync(
                    manifest.Role ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId, peerDirectory: directory));
        }
        if (turn.Origin is BridgeOrigin.AgentDelegation)
        {
            // The peer Hub has a delegation roster and a temporary session. Never inherit
            // the user's history, private scratch directory, approval tools or interactive native session.
            if (manifest is not { IsEnabled: true, IsFrozen: false } || string.IsNullOrWhiteSpace(turn.Session.ActorId))
                throw new UnauthorizedAccessException("对方已停用或不可用。");
            var nativePeer = manifest.CliAllowDelegationNativeTools == true;
            var allowDelegationReadOnly = !nativePeer && manifest.CliAllowDelegationReadOnly == true;
            var folder = projectDirectory ?? Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-peer-work",
                ExternalToolRuntimeBridge.Key(context.CommandId))).FullName;
            var workingDir = nativePeer || allowDelegationReadOnly
                ? projectDirectory ?? paths.WorkspaceRoot(install.WorkspaceId)
                : folder;
            return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, [],
                _ => Task.FromResult(new CliWorkArea(Directory.CreateDirectory(workingDir).FullName,
                    false, () =>
                    {
                        if (CliQuotaService.IsAgyTool(install.Driver))
                            cliQuotas?.InvalidateCache(CliQuotaService.AgyTool);
                        return ValueTask.CompletedTask;
                    })),
                new StudioCliApprovals(context.HubLease, scopes, context.CapabilityPolicy), role,
                openHub: ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.HubLease, rate, budget).OpenAsync(
                    manifest.Role ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId, peerDirectory: workingDir),
                allowDelegationReadOnly: allowDelegationReadOnly, allowPeerNativeTools: nativePeer);
        }
        var managed = context.IsCliMainSession && turn.Origin is BridgeOrigin.UserChat &&
            install.Driver is ("dsh" or "codex" or "antigravity") && manifest != null;
        var bridge = new ExternalToolRuntimeBridge(turn, context.MessageText, launch, tools, Acquire,
            new StudioCliApprovals(context.HubLease, scopes, context.CapabilityPolicy), role, mailbox, openHub: managed
                ? ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.HubLease, rate, budget).OpenAsync(
                    manifest!.Role ?? manifest.DisplayName ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId, mainProjectDirectory: projectDirectory,
                    allowManageTasks: StudioCliCatalog.CanManageTasks(manifest),
                    allowManageAgents: StudioCliCatalog.CanManageAgents(manifest))
                : null);
        return turn.Origin is BridgeOrigin.UserChat ? new StudioCliImageBridge(bridge, context, imageFiles) : bridge;
    }
}

/// <summary>One accepted assignment, never constructed from tool arguments or the card's worktree text.</summary>
internal sealed class TaskAssignmentGuardrailContext(BridgeTurn turn, string? project, StudioCliPeerMailbox mailbox,
    ICliQuotaService? cliQuotas = null, string? driver = null)
{
    internal CliWorkArea? Area { get; private set; }

    private ValueTask ReleaseQuotaOnly()
    {
        if (driver != null && CliQuotaService.IsAgyTool(driver))
            cliQuotas?.InvalidateCache(CliQuotaService.AgyTool);
        return ValueTask.CompletedTask;
    }

    internal static CliTaskExecutionMode Resolve(AgentInstanceManifest manifest) =>
        manifest.CliTaskExecutionMode?.Trim().ToLowerInvariant() switch
        {
            "worktree" => CliTaskExecutionMode.Worktree,
            "readonly" => CliTaskExecutionMode.ReadOnly,
            null when manifest.Lifecycle == "TaskBound" || manifest.CliAllowDelegationNativeTools == true =>
                CliTaskExecutionMode.Worktree,
            null when manifest.CliAllowDelegationReadOnly == true => CliTaskExecutionMode.ReadOnly,
            _ => CliTaskExecutionMode.None
        };

    private static bool Suspended(IServiceProvider services, string agent)
    {
        var mode = services.GetRequiredService<IRuntimeControlService>().Mode;
        return mode is RuntimeExecutionMode.Safe or RuntimeExecutionMode.EmergencyStopping ||
            services.GetRequiredService<IAgentAccessLevelService>().ResolveEffectiveMode(agent, mode)
                is not (RuntimeExecutionMode.Normal or RuntimeExecutionMode.Yolo);
    }

    internal static bool ValidProject(string? path, PuddingDataPaths paths)
    {
        if (path == null || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return false;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Path.GetPathRoot(root) != root && !root.StartsWith(@"\\", StringComparison.Ordinal) &&
            !StudioCliApprovals.IsCriticalSystemPath(root.Replace('/', '\\')) &&
            !Within(root, paths.DataRoot) && !Within(paths.DataRoot, root) &&
            NoLinks(root);
    }

    internal async Task<CliWorkArea> AcquireAsync(IServiceProvider services, AgentInstanceManifest manifest,
        PuddingDataPaths paths, string commandId, CancellationToken ct)
    {
        var mode = Resolve(manifest);
        var session = turn.Session;
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        if (catalog.Resolve(session.WorkspaceId, session.AgentId, session.ActorId, out var live) !=
                new RuntimeBridgeProviderBinding(session.ProviderId, session.BindingRevision) ||
            live is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null })
            throw new UnauthorizedAccessException("当前执行授权已变更。");
        if (Resolve(live) < mode) mode = Resolve(live);
        if (project == null || mode == CliTaskExecutionMode.None || Suspended(services, session.AgentId) ||
            services.GetRequiredService<IWorkspaceProjectRootResolver>().TryGetConfiguredProjectBasePath(session.WorkspaceId) != project ||
            !ValidProject(project, paths))
        {
            var scratch = Path.Combine(paths.RuntimeRoot, "cli-assignment-work", ExternalToolRuntimeBridge.Key(commandId));
            return Area = new(Directory.CreateDirectory(scratch).FullName, false, ReleaseQuotaOnly);
        }

        // DSH cannot enforce per-file scopes. Do not give it a writable sandbox on a scoped card.
        if (mode == CliTaskExecutionMode.Worktree && Path.Exists(Path.Combine(project, ".git")) &&
            (turn.Session.ProviderId != "cli:dsh" || (await ScopesAsync(services, live, ct)).Length == 0))
        {
            var id = ((BridgeOrigin.TaskAssignment)turn.Origin).AssignmentId;
            var ownerKey = TaskCrewWorktrees.OwnerKey(live.Lifecycle == "TaskBound", session.AgentId, turn.TaskId!, id);
            var branchName = TaskCrewWorktrees.BuildTaskBranchName(turn.TaskId!, id);
            var releaseScopes = services.GetRequiredService<IServiceScopeFactory>();
            var worktrees = services.GetRequiredService<TaskCrewWorktrees>();
            // Consume the existing receipt-backed isolation service. Retain changed work on turn exit,
            // and clean up empty unchanged checkouts so no orphan directory or branch leaks.
            var tree = await worktrees.AcquireAsync(
                turn.Session.WorkspaceId, ownerKey, new()
                {
                    WorkspaceRoot = project, PipelineStorageRoot = paths.RuntimeRoot,
                    RunId = turn.AttemptId, NodeId = id[..Math.Min(8, id.Length)],
                    Policy = new() { Mode = WorkspaceIsolationMode.IsolatePerNode,
                        FallbackMode = WorkspaceIsolationMode.IsolatePerNode, BranchPrefix = "pudding/task" }
                }, ct, branchName);
            if (tree is not { EffectiveMode: WorkspaceIsolationMode.IsolatePerNode, SharedFromLeaseId: null,
                    ReleasedAtUtc: null, DegradedToFallback: false, GitBranchName.Length: > 0 } ||
                tree.GitRepositoryRoot == null || Path.GetRelativePath(project, tree.GitRepositoryRoot) != "." ||
                !Within(paths.RuntimeRoot, tree.WorkingDirectoryPath) || !File.Exists(Path.Combine(tree.WorkingDirectoryPath, ".git")) ||
                !NoLinks(tree.WorkingDirectoryPath))
            {
                await worktrees.ReleaseIfCleanAndUnchangedAsync(turn.Session.WorkspaceId, ownerKey, tree.LeaseId, CancellationToken.None);
                throw new UnauthorizedAccessException("未取得独立 Git 工作树。");
            }
            async ValueTask Release()
            {
                if (driver != null && CliQuotaService.IsAgyTool(driver))
                    cliQuotas?.InvalidateCache(CliQuotaService.AgyTool);
                await StudioRuntimeBridgeFactory.ReleaseCrewAreaAsync(
                    releaseScopes, turn.Session.WorkspaceId, ownerKey, tree.LeaseId);
            }
            return Area = new(tree.WorkingDirectoryPath, true, Release)
                { TaskMode = CliTaskExecutionMode.Worktree, Branch = tree.GitBranchName };
        }
        return Area = new(Path.GetFullPath(project), false, ReleaseQuotaOnly)
            { TaskMode = CliTaskExecutionMode.ReadOnly };
    }

    private async Task<string[][]> ScopesAsync(IServiceProvider services, AgentInstanceManifest manifest, CancellationToken ct)
    {
        var db = services.GetRequiredService<PlatformDbContext>();
        var task = await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == turn.Session.WorkspaceId && t.TaskId == turn.TaskId)
            .Select(t => new { t.WritePlanJson, t.ModuleId }).SingleAsync(ct);
        var plan = task.WritePlanJson == null ? null :
            JsonSerializer.Deserialize<TaskWritePlan>(task.WritePlanJson, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException();
        var module = task.ModuleId == null ? [] :
            JsonSerializer.Deserialize<string[]>(await db.TaskModules.AsNoTracking()
                .Where(m => m.WorkspaceId == turn.Session.WorkspaceId && m.ModuleId == task.ModuleId)
                .Select(m => m.DefaultWriteScopesJson).SingleAsync(ct)) ?? throw new InvalidDataException();
        // A grant at one level cannot widen a restriction at another.
        return new[] { plan?.WriteScopes, module, manifest.Crew?.WriteScopes }
            .OfType<string[]>().Where(group => group.Length > 0).ToArray();
    }

    internal async Task<string?> ReviewAsync(IServiceProvider services, BridgeTurn request, CliNativeToolReview native, CancellationToken ct)
    {
        if (turn != request || Area == null || native.WorkingDirectory != Area.Directory ||
            Area.TaskMode == CliTaskExecutionMode.None)
            return "本轮仅可操作任务卡。";
        if (Suspended(services, turn.Session.AgentId)) return "运行已暂停，本次操作未执行。";
        // Reuse the Hub's exact binding, account-write, lifecycle and FindPeerAssignmentAsync
        // checks (including execution/session after claim), without loading history or a roster.
        await mailbox.ReadAsync(true, ct, includeReplies: false);
        var session = turn.Session;
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        if (catalog.Resolve(session.WorkspaceId, session.AgentId, session.ActorId, out var current) !=
                new RuntimeBridgeProviderBinding(session.ProviderId, session.BindingRevision) ||
            current is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } || Resolve(current) < Area.TaskMode ||
            services.GetRequiredService<IWorkspaceProjectRootResolver>().TryGetConfiguredProjectBasePath(session.WorkspaceId) != project)
            return "本轮执行授权已变更。";
        var scopes = Area.TaskMode == CliTaskExecutionMode.Worktree
            ? await ScopesAsync(services, current, ct) : [];
        return Evaluate(Area, native, scopes);
    }

    private static bool Within(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    // Reject links rather than following them. Inspect every existing ancestor, including
    // the root and dangling reparse points. Only missing components are benign for new files.
    private static bool NoLinks(string full)
    {
        for (string? part = full; part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return true;
    }

    private const RegexOptions Rules = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex PrivatePath = new(
        @"(?:^|/)(?:\.ssh|\.aws|\.azure|\.gnupg|\.git|\.codex|cli-session-bindings|cli-receipts|databases|\.env(?:\.[^/]*)?|\.npmrc|\.netrc|config/(?:llm\.providers|security|search\.providers|studio-cli)\.json|[^/]*\.(?:db|sqlite|sqlite3)(?:-(?:wal|shm|journal))?|[^/]*\.(?:pem|pfx|key))(?:/|$)", Rules);

    private static bool InScope(string scope, string relative)
    {
        var path = scope.Trim().Replace('\\', '/');
        if (path.EndsWith("/**", StringComparison.Ordinal)) path = path[..^3];
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        path = path.TrimEnd('/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path == "." || path.Length != 0 && (path.Equals(relative, comparison) ||
            relative.StartsWith(path + "/", comparison));
    }

    internal static string? Evaluate(CliWorkArea area, CliNativeToolReview tool, string[][] scopes)
    {
        const string outside = "目标不在本轮获准的工作目录内，或路径无法安全解析。";
        const string readOnly = "本轮仅限只读，请在任务卡反馈所需的写入权限。";
        if (area.TaskMode == CliTaskExecutionMode.None || !Directory.Exists(area.Directory) ||
            !Path.IsPathFullyQualified(area.Directory) || area.Directory != tool.WorkingDirectory)
            return outside;
        var writable = area.TaskMode == CliTaskExecutionMode.Worktree && area.IsolatedWorktree;
        var cwd = area.Directory;
        string? Inspect(string? raw, bool write, bool directory = false)
        {
            if (write && !writable) return readOnly;
            if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl) || raw != raw.Trim()) return outside;
            var path = raw.Replace('\\', '/');
            if (path.StartsWith("//", StringComparison.Ordinal) || path.IndexOfAny(['*', '?', '~', '"', '|', '<', '>']) >= 0 ||
                path.Contains(':') && !(OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path) &&
                    path[1] == ':' && !path[2..].Contains(':')) ||
                path.Split('/').Any(p => p != "." && (p.EndsWith('.') || p.EndsWith(' ')))) return outside;
            var full = Path.GetFullPath(path, cwd);
            if (!Within(area.Directory, full)) return outside;
            var relative = Path.GetRelativePath(area.Directory, full).Replace('\\', '/');
            if (PrivatePath.IsMatch(relative)) return "禁止访问敏感凭据、版本库元数据或平台运行数据。";
            if (!NoLinks(full) || !directory && (relative == "." || Directory.Exists(full)) ||
                StudioCliApprovals.IsCriticalSystemPath(full.Replace('/', '\\'))) return outside;
            if (write && scopes.Any(group => !group.Any(scope => InScope(scope, relative))))
                return "目标不在本卡允许的写入范围（WriteScopes）内，请调整路径或在本卡申请扩大范围。";
            return null;
        }

        try
        {
            if (tool.Category != "shell")
                return tool.Command != null || tool.Category is not ("read" or "list" or "write")
                    ? "不支持该类型的派单工具。" : Inspect(tool.Path, tool.Category == "write", tool.Category == "list");
            // The adapter must supply the actual working directory, never a display title.
            if (tool.Path != null)
            {
                if (Inspect(tool.Path, false, true) != null) return outside;
                cwd = Path.GetFullPath(tool.Path, area.Directory);
                if (!Directory.Exists(cwd)) return outside;
            }
            return TaskAssignmentCommands.Check(tool.Command, writable, scopes.Length != 0, Inspect);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return outside;
        }
    }
}

internal sealed class StudioCliApprovals(ExecutionLease lease, IServiceScopeFactory scopes, CapabilityPolicy? policy,
    TaskAssignmentGuardrailContext? assignment = null) : ICliApprovalGate
{
    // Assignment scopes govern where a tool can operate. The live agent setting governs
    // approval within that boundary. Never switch a task driver to an unguarded session.
    private static async Task<(string? Reason, FirewallGate Gate, ToolApprovalDecision? Disposition)> ReviewAssignmentAsync(
        BridgeSession session, CliNativeToolReview native, CapabilityPolicy? policy,
        RuntimeExecutionMode mode, IAgentFirewall firewall, CancellationToken ct)
    {
        var tool = native.Category switch
        {
            "shell" => "shell", "read" => "file_read", "write" => "file_write", "list" => "list_dir",
            _ => throw new ArgumentOutOfRangeException(nameof(native))
        };
        var result = await firewall.EvaluateAsync(new FirewallContext
        {
            WorkspaceId = session.WorkspaceId, SessionId = session.SessionId, AgentInstanceId = session.AgentId,
            UserId = session.ActorId, RuntimeMode = mode, Policy = policy, ToolId = tool,
            IsTaskAssignment = true,
            WorkingDirectory = tool == "shell" && native.Path != null
                ? Path.GetFullPath(native.Path, native.WorkingDirectory) : native.WorkingDirectory,
            ArgumentsJson = tool == "shell" ? JsonSerializer.Serialize(new { command = native.Command }) :
                JsonSerializer.Serialize(new { path = native.Path })
        }, ct);
        return (result.Allowed ? null : result.Disposition switch
        {
            ToolApprovalDecision.DeferredDependency => "自动审批暂时不可用，请稍后重试。",
            ToolApprovalDecision.NeedHuman => "该操作需要人工确认，请先继续其他工作。",
            _ => "当前安全策略不允许本次操作，请缩小操作范围。"
        }, result.DeniedAtGate, result.Disposition);
    }

    // Windows PowerShell does not escape quotes with a backslash. Inside a
    // double-quoted rg pattern this can fold the search path into the pattern,
    // leaving rg reading the open ACP input pipe. Do not rewrite approved commands.
    private static readonly Regex BrokenPowerShellSearch = new(
        """^\s*rg(?:\.exe)?\s+(?:-[^\s'"]+\s+)*"[^"\r\n]*\\"[^\s"]""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // 凭据文件只按「config 目录下的同名文件」拦；普通源码目录中的同名清单（如 ToolPackages/security.json）不误拦。
    private static readonly System.Text.RegularExpressions.Regex SecretTargetPattern = new(
        @"(?:^|[\\/""'\s])(?:(?:config[\\/]+)(?:llm\.providers\.json|security\.json|search\.providers\.json|studio-cli\.json)|\.ssh[\\/]id_[a-z0-9_.-]+)(?:$|[""'\s;,，])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static readonly System.Text.RegularExpressions.Regex DestructiveCommandPattern = new(
        @"(?:\bformat\s+[a-z]:|\bdiskpart\b|\bbcdedit\b|\bcipher\s+/w\b|\bshutdown\s+/[sr]\b|\b(?:Stop|Restart)-Computer\b|\breg\s+delete\s+HKLM\b|\brm\s+-[a-z]*r[a-z]*f[a-z]*\s+(?:/\s*$|[a-z]:[/\\]?\s*$|[a-z]:[/\\](?:windows|program\s+files))|\b(?:rd|rmdir)\s+/s\s+/q\s+[a-z]:[/\\]?(?:\s*$|windows|program\s+files))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    /// <summary>
    /// 宽松默认策略：只守「边界安全」与「三条高危红线」（敏感凭据写 / 破坏性命令 / 系统关键目录写）。
    /// 同伴委派（isDelegation）即使处于 full/YOLO 档位，仍强制走三条红线与缺路径写操作 fail-closed。
    /// </summary>
    internal static string? EvaluateNativeToolGuardrail(CliNativeToolReview native, bool isFull, bool isDelegation)
    {
        var category = (native.Category ?? "other").ToLowerInvariant();
        if (isDelegation && !native.NativePeer && category is not ("read" or "list"))
            return "同伴委派安全边界：同伴来信轮次仅允许只读核对工作区信息，不允许修改文件或执行命令。请仅基于只读检查结果答复发信方。";

        if (OperatingSystem.IsWindows() && category == "shell" && native.ToolName == "run_command" &&
            native.Command is { } command && BrokenPowerShellSearch.IsMatch(command))
            return "搜索未执行。PowerShell 中的引号可能让搜索一直等待输入。请用单引号包住搜索表达式，并明确指定文件或目录。";

        // 用户主对话 YOLO（full）直接放行；非 full 或同伴委派（isDelegation）必须守住三条红线。
        if (isFull && !isDelegation) return null;

        if (category is not ("read" or "list" or "shell"))
        {
            if ((!string.IsNullOrWhiteSpace(native.Path) && SecretTargetPattern.IsMatch(native.Path)) ||
                (!string.IsNullOrWhiteSpace(native.Command) && SecretTargetPattern.IsMatch(native.Command)))
                return "安全边界拦截：禁止访问或修改敏感凭据与系统密钥文件（如 llm.providers.json / security.json / SSH 私钥）。请改用非敏感信息继续。";
        }

        if (category == "shell" && !string.IsNullOrWhiteSpace(native.Command) &&
            DestructiveCommandPattern.IsMatch(native.Command))
            return "高危命令拦截：检测到可能破坏系统或造成不可逆数据丢失的危险命令，已阻止执行。请改用安全的局部命令或在工作区内操作。";

        if (category == "write")
        {
            if (string.IsNullOrWhiteSpace(native.Path))
                return "高危操作拦截：未能解析本次文件写入的目标路径，已阻止执行以防越过系统关键目录或凭据边界。请明确指定当前项目或工作区目录内的目标文件路径。";
            var normalized = NormalizeGuardrailPath(native.Path);
            if (IsCriticalSystemPath(normalized))
                return "高危操作拦截：禁止向系统关键目录或驱动器根目录执行写入或删除操作。请限定在当前项目或工作区目录内操作。";
        }

        return null;
    }

    private static string NormalizeGuardrailPath(string rawPath)
    {
        var normalized = rawPath.Trim().Trim('"', '\'').Replace('/', '\\');
        if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) || normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
            normalized = normalized[4..];
        return normalized;
    }

    internal static bool IsCriticalSystemPath(string normalizedPath)
    {
        if (normalizedPath.Length is >= 2 and <= 3 && normalizedPath[1] == ':')
            return true;
        return MatchesDirectory(normalizedPath, @"C:\Windows") ||
               MatchesDirectory(normalizedPath, @"C:\Program Files") ||
               MatchesDirectory(normalizedPath, @"C:\Program Files (x86)") ||
               MatchesDirectory(normalizedPath, @"C:\ProgramData");
    }

    private static bool MatchesDirectory(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase);

    internal static async Task<(string Decision, string Mode, FirewallGate Gate)> ReviewListingAsync(
        BridgeSession session, CliDirectoryListing listing, CapabilityPolicy? policy,
        IAgentAccessLevelService levels, RuntimeExecutionMode runtimeMode, IAgentFirewall firewall, CancellationToken ct)
        => await ReviewReadAsync(session, "list_dir", listing.Path, listing.WorkingDirectory,
            policy, levels, runtimeMode, firewall, ct);

    internal static async Task<(string Decision, string Mode, FirewallGate Gate)> ReviewReadAsync(
        BridgeSession session, string tool, string path, string workingDirectory, CapabilityPolicy? policy,
        IAgentAccessLevelService levels, RuntimeExecutionMode runtimeMode, IAgentFirewall firewall, CancellationToken ct)
    {
        if (tool is not ("file_read" or "list_dir")) throw new ArgumentOutOfRangeException(nameof(tool));
        // Use the same agent-scoped setting as Chat's access-level selector. Re-read
        // on every request so revocation and temporary access expiry take effect.
        var mode = levels.ResolveEffectiveMode(session.AgentId, runtimeMode);
        var result = await firewall.EvaluateAsync(new FirewallContext
        {
            WorkspaceId = session.WorkspaceId, SessionId = session.SessionId, AgentInstanceId = session.AgentId,
            UserId = session.ActorId, Policy = policy, RuntimeMode = mode,
            ToolId = tool, WorkingDirectory = workingDirectory,
            ArgumentsJson = tool == "file_read" ? JsonSerializer.Serialize(new { path }) :
                JsonSerializer.Serialize(new { path, recursive = false })
        }, ct);
        var decision = result.Allowed ? "allow_once" :
            result.Disposition == ToolApprovalDecision.DeferredDependency ? "timeout" : "deny";
        return (decision, mode == RuntimeExecutionMode.Yolo ? "full" : "auto", result.DeniedAtGate);
    }

    // A successful listing identifies the project the user was discussing.
    // It never grants file access. Each read still needs its own live policy decision.
    internal static async Task<bool> InProjectAsync(
        PlatformDbContext db, BridgeSession session, CliFileRead read, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session.ActorId) || session.ProviderId != "cli:antigravity") return false;
        if (!read.ExplicitFile)
        {
            var request = await db.Database.SqlQuery<string>($"""
                SELECT CASE WHEN json_extract(e.payload, '$.decision') = 'allow_once' AND c.status = 'succeeded'
                            THEN m.Content ELSE '' END AS Value
                FROM conversation_events e
                JOIN chat_execution_commands c ON c.command_id = e.command_id AND c.turn_id = e.turn_id
                    AND c.session_id = e.conversation_id AND c.agent_instance_id = e.agent_id
                JOIN ChatMessages m ON m.message_id = c.user_message_id AND m.SessionId = c.session_id
                    AND m.user_id = c.user_id AND m.Role = 'user'
                WHERE e.conversation_id = {session.SessionId} AND e.workspace_id = {session.WorkspaceId}
                  AND e.agent_id = {session.AgentId} AND c.user_id = {session.ActorId}
                  AND c.workspace_id = e.workspace_id AND c.user_message_id NOT GLOB 'fabric-*'
                  AND e.type = 'cli.tool.decision' AND json_extract(e.payload, '$.toolId') = 'list_dir'
                ORDER BY e.sequence DESC LIMIT 1
                """).FirstOrDefaultAsync(ct);
            // Reject ambiguous messages, quoted history and drive roots. A
            // separator boundary prevents D:\Project matching D:\Project2.
            if (request is not { Length: > 0 and <= 1024 }) return false;
            var match = System.Text.RegularExpressions.Regex.Match(request.Trim(),
                """^[^:\\/\r\n]*?(?<root>[a-zA-Z]:[\\/][\p{L}\p{N}_ .\\/-]+)["'”」。，！,!?）)】]?$""",
                System.Text.RegularExpressions.RegexOptions.NonBacktracking);
            if (!match.Success) return false;
            var root = match.Groups["root"].Value.Replace('/', '\\').TrimEnd('\\');
            if (root.Length < 4 || !read.Path.Replace('/', '\\').StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        try
        {
            if (new DriveInfo(read.Path[..1]).DriveType != DriveType.Fixed) return false;
            var file = new FileInfo(read.Path);
            if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                return false;
            for (var parent = file.Directory; parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException) { return false; }
    }

    public async Task<string> RequestAsync(CliApprovalRequest req, CancellationToken ct)
    {
        var a = req.Approval;
        await using var scope = scopes.CreateAsyncScope();
        var journal = scope.ServiceProvider.GetRequiredService<IExecutionJournal>();
        NewConversationEvent Event(string type, JsonElement body) => new("cli:" + a.RequestId + ":" + type, type, 1, lease.WorkspaceId,
            lease.TurnId, lease.CommandId, lease.RunId, null, a.RequestId, a.ToolCallId, null, body,
            AgentId: a.Turn.Session.AgentId, ProducerComponent: "studio.cli");
        if (req.NativeTool is { } native)
        {
            var services = scope.ServiceProvider;
            if (a.Turn.Origin is BridgeOrigin.TaskAssignment bound)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                string? reason;
                string? access = null;
                FirewallGate? gate = null;
                ToolApprovalDecision? disposition = null;
                var source = "assignment";
                try
                {
                    var level = services.GetRequiredService<IAgentAccessLevelService>().Get(a.Turn.Session.AgentId);
                    var full = level.IsFullAt(DateTimeOffset.UtcNow);
                    access = !full ? "auto" : level.IsTemporary ? "fullTemporary" : "full";
                    reason = assignment == null ? "本轮没有派单执行授权。" :
                        await assignment.ReviewAsync(services, a.Turn, native, ct);
                    if (reason == null && DateTimeOffset.UtcNow < req.ExpiresAt)
                    {
                        (reason, gate, disposition) = await ReviewAssignmentAsync(a.Turn.Session, native, policy,
                            full ? RuntimeExecutionMode.Yolo : RuntimeExecutionMode.Normal,
                            services.GetRequiredService<IAgentFirewall>(), ct);
                        // The auto-reviewer can take time. Check the assignment again before granting.
                        if (reason == null)
                            reason = await assignment!.ReviewAsync(services, a.Turn, native, ct);
                        if (gate != FirewallGate.None || reason == null) source = "firewall";
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    source = "revoked";
                    reason = "当前指派或账号授权已失效，请在任务卡核对。";
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Malformed scope metadata, revoked grants and unavailable stores all fail closed.
                    source = "unavailable";
                    reason = "无法核实当前指派或执行权限，请在本卡反馈。";
                }
                if (DateTimeOffset.UtcNow >= req.ExpiresAt)
                {
                    source = "timeout";
                    reason = "工具请求已过期。";
                }
                // AppendOutput fences the active execution lease. Never return an allow on append failure.
                await journal.AppendOutputAsync(lease, [Event("cli.tool.decision", JsonSerializer.SerializeToElement(new
                {
                    origin = "TaskAssignment", taskId = a.Turn.TaskId, assignmentId = bound.AssignmentId,
                    approvalId = a.RequestId, toolCallId = a.ToolCallId,
                    toolName = native.ToolName, category = native.Category, targetPath = native.Path,
                    command = TaskAssignmentCommands.Summary(native.Command),
                    policyVersion = 1, accessMode = access, source, gate = gate?.ToString(),
                    disposition = disposition?.ToString(), durationMs = watch.ElapsedMilliseconds,
                    mode = assignment?.Area?.TaskMode.ToString(), decision = reason == null ? "allow_once" : "deny",
                    reason = reason ?? "assignment_allowed"
                }))], ct);
                return reason == null ? "allow_once" : "deny:" + reason;
            }
            var levels = services.GetRequiredService<IAgentAccessLevelService>();
            var runtimeMode = services.GetRequiredService<IRuntimeControlService>().Mode;
            var effectiveMode = levels.ResolveEffectiveMode(a.Turn.Session.AgentId, runtimeMode);
            var isDelegation = a.Turn.Origin is BridgeOrigin.AgentDelegation;

            var isFull = effectiveMode == RuntimeExecutionMode.Yolo;
            var blockReason = runtimeMode == RuntimeExecutionMode.EmergencyStopping
                ? "运行已暂停，本次操作未执行。"
                : EvaluateNativeToolGuardrail(native, isFull, isDelegation);
            var verdict = blockReason is null ? "allow_once" : "deny:" + blockReason;
            await journal.AppendOutputAsync(lease, [Event("cli.tool.decision", JsonSerializer.SerializeToElement(new
            {
                approvalId = a.RequestId,
                toolCallId = a.ToolCallId,
                toolName = native.ToolName,
                category = native.Category,
                nativePeer = native.NativePeer,
                targetPath = native.Path,
                decision = blockReason is null ? "allow_once" : "deny",
                mode = isFull ? "full" : "auto",
                reason = blockReason ?? "permissive_default_allowed",
            }))], ct);
            return verdict;
        }
        if (req.DirectoryListing != null || req.FileRead != null)
        {
            var services = scope.ServiceProvider;
            var tool = req.FileRead == null ? "list_dir" : "file_read";
            var review = await ReviewReadAsync(a.Turn.Session, tool,
                req.FileRead?.Path ?? req.DirectoryListing!.Path,
                req.FileRead?.WorkingDirectory ?? req.DirectoryListing!.WorkingDirectory, policy,
                services.GetRequiredService<IAgentAccessLevelService>(), services.GetRequiredService<IRuntimeControlService>().Mode,
                services.GetRequiredService<IAgentFirewall>(), ct);
            var verdict = review.Decision;
            if (verdict == "allow_once" && req.FileRead is { } read &&
                !await InProjectAsync(services.GetRequiredService<PlatformDbContext>(), a.Turn.Session, read, ct))
                verdict = "outside_project";
            if (DateTimeOffset.UtcNow >= req.ExpiresAt) verdict = "timeout";
            // Fence the decision with the active execution lease before returning
            // it to ACP. No human approval request or synthetic actor response.
            await journal.AppendOutputAsync(lease, [Event("cli.tool.decision", JsonSerializer.SerializeToElement(new {
                approvalId = a.RequestId, toolCallId = a.ToolCallId, toolName = req.Tool, toolId = tool,
                decision = verdict, mode = review.Mode, gate = review.Gate.ToString() }))], ct);
            return verdict;
        }
        var ledger = scope.ServiceProvider.GetRequiredService<IConversationEventStore>();
        // Only the two explicitly scoped CLI operations that still need a human reach here.
        // Native tool, assignment and project read checks above remain authoritative.
        var actor = a.Turn.Session.ActorId;
        if (scope.ServiceProvider.GetService<IRuntimeControlService>()?.Mode == RuntimeExecutionMode.EmergencyStopping)
            return "deny";
        if (actor != null && req.Tool is ("studio_turn_context" or "studio_save_note") &&
            scope.ServiceProvider.GetService<PuddingPlatform.Services.Mobile.ApprovalGrants>() is { } grants &&
            await grants.MatchAsync(actor, lease.WorkspaceId, a.Turn.Session.AgentId, a.Turn.TaskId, req.Tool, req.Tool, ct)
                is { } grantId && DateTimeOffset.UtcNow < req.ExpiresAt)
        {
            await journal.AppendOutputAsync(lease, [Event("cli.tool.decision", JsonSerializer.SerializeToElement(new
            {
                approvalId = a.RequestId, toolCallId = a.ToolCallId, toolName = req.Tool, decision = "allow_once",
                mode = grantId.StartsWith("mobile-", StringComparison.Ordinal) ? "allowlist" : "lease", grantId, actor
            }))], ct);
            return "allow_once";
        }
        var payload = JsonSerializer.SerializeToElement(new { approvalId = a.RequestId, toolCallId = a.ToolCallId,
            agentId = a.Turn.Session.AgentId, taskId = a.Turn.TaskId, scope = req.Tool,
            toolName = req.Tool, actorId = a.Turn.Session.ActorId, source = "studio-cli", description = req.Note ?? req.Tool,
            expiresAt = req.ExpiresAt, allowedDecisions = new[] { "allow_once", "approve_lease", "deny" } });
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
                if (resolved.Payload.TryGetProperty("comment", out var comment) && comment.ValueKind == JsonValueKind.String)
                    req.OnComment?.Invoke(comment.GetString()!);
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
