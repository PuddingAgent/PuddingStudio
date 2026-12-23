using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;
using PuddingAgentRuntimeBridge;
using PuddingCliQuota;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingRuntime.Services;
using PuddingWorkspaceIsolation.Contracts;
using PuddingPlatform.Services.AgentChat;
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

public sealed class StudioRuntimeBridgeFactory(BuiltInApiRuntimeBridgeFactory builtIn, StudioCliCatalog catalog,
    PuddingDataPaths paths, IWorkspaceIsolationManager isolation, IServiceScopeFactory scopes,
    PuddingAgentHub.HubPairRateLimit rate, IWorkspaceProjectRootResolver projectRoots, StudioHubBudgetOptions? hubBudget = null,
    ICliQuotaService? cliQuotas = null)
    : IAgentRuntimeBridgeFactory<TurnExecutionContext>
{
    public IAgentRuntimeBridge Bind(TurnExecutionContext context)
    {
        if (context.ExecutionProvider == RuntimeBridgeProviderBinding.BuiltIn) return builtIn.Bind(context);
        var turn = context.ToBridgeTurn();
        var install = catalog.Find(turn.Session.WorkspaceId, turn.Session.AgentId, turn.Session.ActorId, out var manifest);
        if (install == null || new RuntimeBridgeProviderBinding("cli:" + install.Driver, install.Revision) != context.ExecutionProvider || context.CliLease == null)
            throw new UnauthorizedAccessException("CLI installation or execution lease is no longer valid.");
        // Snapshot once per turn. A path edit must not split the isolation lease and the Hub cwd.
        // Only an explicit project replaces the private main/peer scratch directories.
        var projectDirectory = turn.Origin is BridgeOrigin.TaskDiscussion or BridgeOrigin.TaskAssignment or BridgeOrigin.WorkflowNode ? null :
            projectRoots.TryGetConfiguredProjectBasePath(install.WorkspaceId);
        if (projectDirectory != null && !Directory.Exists(projectDirectory))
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
        var launch = StudioCliCatalog.CreateLaunch(install, Path.Combine(receiptRoot, ExternalToolRuntimeBridge.Key(context.CommandId) + ".sqlite"),
            TimeSpan.FromSeconds(context.MaxElapsedSeconds is > 0 ? context.MaxElapsedSeconds.Value : 180), permissionMode);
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
            using var areaScope = crew ? scopes.CreateScope() : null;
            var lease = crew
                ? await areaScope!.ServiceProvider.GetRequiredService<TaskCrewWorktrees>()
                    .AcquireAsync(install.WorkspaceId, turn.Session.AgentId, request, ct)
                : await isolation.AcquireAsync(request, ct);
            async ValueTask Release()
            {
                if (CliQuotaService.IsAgyTool(install.Driver))
                    cliQuotas?.InvalidateCache(CliQuotaService.AgyTool);
                if (crew) return; // TaskCrewWorktrees retains the branch and checks cleanliness on reclaim.
                // Approved notes remain available in the task's worktree. Empty leases are reclaimed at idle.
                if (write && Directory.EnumerateFiles(lease.WorkingDirectoryPath, "studio-note-*.txt").Any()) return;
                await isolation.ReleaseAsync(lease, removeBranch: true, CancellationToken.None);
            }
            return new(lease.WorkingDirectoryPath, lease.EffectiveMode == WorkspaceIsolationMode.IsolatePerNode, Release);
        }
        var role = manifest?.CliBinding == null ? null : string.Join("\n",
            new[] { manifest.Role, manifest.Description, manifest.SystemPrompt }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var budget = (hubBudget ?? StudioHubBudgetOptions.Default).Normalized();
        var mailbox = new StudioCliPeerMailbox(turn, catalog, scopes, context.CliLease, budget);
        if (turn.Origin is BridgeOrigin.TaskDiscussion or BridgeOrigin.TaskAssignment)
        {
            // Isolated one-card turns never inherit main chat history, native tools or a peer roster.
            if (manifest is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
                turn.Session.ActorId == null || turn.TaskId == null)
                throw new UnauthorizedAccessException("无法核实任务会话。");
            var root = turn.Origin is BridgeOrigin.TaskAssignment ? "cli-assignment-work" : "cli-discussion-work";
            var directory = Path.Combine(paths.RuntimeRoot, root, ExternalToolRuntimeBridge.Key(context.CommandId));
            return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, [],
                _ => Task.FromResult(new CliWorkArea(Directory.CreateDirectory(directory).FullName, false, () => ValueTask.CompletedTask)),
                new StudioCliApprovals(context.CliLease, scopes, context.CapabilityPolicy), role,
                openHub: ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.CliLease, rate, budget).OpenAsync(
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
                new StudioCliApprovals(context.CliLease, scopes, context.CapabilityPolicy), role,
                openHub: ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.CliLease, rate, budget).OpenAsync(
                    manifest.Role ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId, peerDirectory: workingDir),
                allowDelegationReadOnly: allowDelegationReadOnly, allowPeerNativeTools: nativePeer);
        }
        var managed = context.IsCliMainSession && turn.Origin is BridgeOrigin.UserChat &&
            install.Driver is ("dsh" or "codex" or "antigravity") && manifest != null;
        return new ExternalToolRuntimeBridge(turn, context.MessageText, launch, tools, Acquire,
            new StudioCliApprovals(context.CliLease, scopes, context.CapabilityPolicy), role, mailbox, openHub: managed
                ? ct => new StudioChatHubTurn(turn, paths, scopes, mailbox, context.CliLease, rate, budget).OpenAsync(
                    manifest!.Role ?? manifest.DisplayName ?? "助手", context.ExecutionDeadlineUtc ?? DateTimeOffset.UtcNow + launch.Timeout, ct,
                    manifest.CliModelId, mainProjectDirectory: projectDirectory,
                    allowManageTasks: StudioCliCatalog.CanManageTasks(manifest),
                    allowManageAgents: StudioCliCatalog.CanManageAgents(manifest))
                : null);
    }
}

internal sealed class StudioCliApprovals(ExecutionLease lease, IServiceScopeFactory scopes, CapabilityPolicy? policy) : ICliApprovalGate
{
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

    private static bool IsCriticalSystemPath(string normalizedPath)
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
