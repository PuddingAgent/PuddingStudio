using System.Text.Json;
using PuddingChatScope;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using PuddingCode.Runtime;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Services.AgentChat;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data.Dtos;

namespace PuddingPlatform.Services;

/// <summary>
/// Read-only catalog for workspace agent instances.
/// </summary>
public interface IWorkspaceAgentCatalog
{
    Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default);
}

public interface IChatAgentLookup
{
    Task<ChatAgentEntry?> FindChatAgentAsync(string workspaceId, string agentId, CancellationToken ct);
}

internal static class ChatAgentLookup
{
    // List-only catalogs retain their original contract. The file catalog also knows
    // task-only identities, which must never appear in the general listing.
    public static async Task<ChatAgentEntry?> FindChatAgentAsync(
        this IWorkspaceAgentCatalog catalog, string workspaceId, string agentId, CancellationToken ct)
    {
        if (catalog is IChatAgentLookup lookup) return await lookup.FindChatAgentAsync(workspaceId, agentId, ct);
        var agent = (await catalog.ListAgentsAsync(workspaceId, ct)).SingleOrDefault(a => a.AgentId == agentId);
        return agent is null ? null : new(agent.ChatIdentity(), agent.SourceTemplateId, agent.MainSessionId);
    }
}

public sealed record ChatAgentEntry(ChatAgent Identity, string? TemplateId, string? MainSessionId)
{
    public bool IsResident => Identity.IsResident;
}

/// <summary>
/// Narrow write boundary used by message ingress when it creates or recovers an
/// Agent main Conversation. The file service remains the only manifest writer.
/// </summary>
public interface IAgentMainSessionBinder
{
    Task<WorkspaceAgentDto> SetAgentMainSessionAsync(
        string workspaceId,
        string agentId,
        string mainSessionId,
        CancellationToken ct = default);
}

/// <summary>
/// Single writer for Agent to channel references. Channel credentials remain
/// outside the Agent manifest; only stable channel IDs are persisted here.
/// </summary>
public interface IAgentChannelBinder
{
    Task SetChannelBindingAsync(
        string workspaceId,
        string channelId,
        string? agentId,
        CancellationToken ct = default);
}

/// <summary>Workspace-scoped Audit agent candidate used by automatic approval routing.</summary>
public sealed record WorkspaceAgentAuditProfile
{
    public required string WorkspaceId { get; init; }
    public required string AgentInstanceId { get; init; }
    public required string AgentTemplateId { get; init; }
    public string? ProviderId { get; init; }
    public string? ProfileId { get; init; }
    public string? ModelId { get; init; }
}

/// <summary>Raised when a workspace operation would create more than one Audit agent.</summary>
public sealed class WorkspaceAuditAgentConflictException : Exception
{
    public WorkspaceAuditAgentConflictException(string workspaceId, string existingAgentId)
        : base($"当前工作空间已存在审计类型的agent：{existingAgentId}")
    {
        WorkspaceId = workspaceId;
        ExistingAgentId = existingAgentId;
    }

    public string WorkspaceId { get; }

    public string ExistingAgentId { get; }
}

/// <summary>
/// 文件式工作区 Agent 实例管理服务 — 读写 data/agents/{agentInstanceId}/ 和 data/workspaces/{workspaceId}/agents/。
/// 唯一事实来源：agents 目录下的 manifest.json + workspace ref.json 文件。
/// </summary>
/// <remarks>
/// Workspace Agent 是“实例层”配置：名称、头像、启用状态、模板绑定和主会话绑定。
/// 模板在创建时种子化实例；模型路由由实例 manifest 拥有，并通过
/// <see cref="IAgentRuntimeProfileResolver"/> 在运行入口统一解析。
/// 列表/详情 DTO 是投影，不能代替 manifest 成为第二个配置来源。
/// </remarks>
public sealed partial class WorkspaceAgentFileService :
    IWorkspaceAgentCatalog,
    IChatAgentLookup,
    IAgentMainSessionBinder,
    IAgentChannelBinder,
    IAgentSelfMaintenanceService
{
    private const int MaxSelfMaintainedDocumentChars = 200_000;

    private static readonly IReadOnlyList<SelfDocumentDefinition> SelfDocumentDefinitions =
    [
        new(AgentSelfStateDocuments.Soul, "SOUL.md", manifest => manifest.SoulMdFile,
            manifest => manifest with { SoulMdFile = "SOUL.md" }),
        new(AgentSelfStateDocuments.Agents, "AGENTS.md", manifest => manifest.AgentsMdFile,
            manifest => manifest with { AgentsMdFile = "AGENTS.md" }),
        new(AgentSelfStateDocuments.Tools, "TOOLS.md", manifest => manifest.ToolsMdFile,
            manifest => manifest with { ToolsMdFile = "TOOLS.md" }),
        new(AgentSelfStateDocuments.Bootstrap, "BOOTSTRAP.md", manifest => manifest.BootstrapMdFile,
            manifest => manifest with { BootstrapMdFile = "BOOTSTRAP.md" }),
        new(AgentSelfStateDocuments.Memory, "MEMORY.md", manifest => manifest.MemoryMdFile,
            manifest => manifest with { MemoryMdFile = "MEMORY.md" }),
        new(AgentSelfStateDocuments.Heartbeat, "heartbeatPrompt.md", manifest => manifest.HeartbeatMdFile,
            manifest => manifest with { HeartbeatMdFile = "heartbeatPrompt.md" }),
    ];

    /// <summary>
    /// Agent 实例级心跳提示词的种子默认值。
    ///
    /// 这个默认值只用于创建或迁移单个 Agent 实例；运行时心跳不能直接引用它，
    /// 必须通过 manifest 中的实例字段读取，避免所有 Agent 共享同一份可变提示词。
    /// </summary>
    public const string DefaultHeartbeatPrompt = """
[系统心跳]

你被系统唤醒以自主推进工作。先读取 goal.md，并检索最近的非心跳会话，恢复用户已经授权但尚未完成的任务。

如果存在未完成工作，本轮立即完成一个具体、安全、可回滚的步骤；需要编码、测试或并行处理时使用子代理或 Smart 工作流。不要询问用户“要做什么”“是否继续”，也不要把选择下一步交还用户。

如果没有明确目标，检查是否有未完成的子代理、失败测试、构建错误或遗漏文档，并完成其中一个安全步骤。不要自行扩大任务范围，也不要执行需要新授权的破坏性或外部操作。

完成一个推进步骤，或确认确实没有可推进事项后，调用 sleep(min_idle_seconds=120, max_idle_seconds=600)。回复必须是已完成的行动或有证据的无待办结论，不能以问题结束。
""";

    /// <summary>embedded resource 中全局默认心跳提示词的资源名（唯一权威默认来源）。</summary>
    internal const string DefaultHeartbeatPromptResourceName =
        "PuddingPlatform.Prompts.HeartbeatPrompt.md";

    /// <summary>
    /// 从 embedded resource 读取全局默认心跳提示词（heartbeatPrompt.md 唯一权威默认来源）。
    /// 资源缺失时返回 null，由调用方回退到 <see cref="DefaultHeartbeatPrompt"/> 并记录警告。
    /// </summary>
    public static string? TryReadDefaultHeartbeatPrompt()
    {
        var assembly = typeof(WorkspaceAgentFileService).Assembly;
        using var stream = assembly.GetManifestResourceStream(DefaultHeartbeatPromptResourceName);
        if (stream is null)
            return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }

    /// <summary>
    /// 解析默认心跳提示词：优先 embedded heartbeatPrompt.md 资源；
    /// 资源缺失时回退编译期常量 <see cref="DefaultHeartbeatPrompt"/> 并 LogWarning。
    /// </summary>
    private string ResolveDefaultHeartbeatPrompt(string context)
    {
        var resource = TryReadDefaultHeartbeatPrompt();
        if (!string.IsNullOrWhiteSpace(resource))
            return resource;

        _logger.LogWarning(
            "[Heartbeat] Embedded default heartbeat prompt unavailable (context={Context}); falling back to compiled default",
            context);
        return DefaultHeartbeatPrompt;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly PuddingDataPaths _paths;
    private readonly IWorkspaceProjectRootResolver? _projectRoots;
    private readonly AgentTemplateFileService _templateFileService;
    private readonly AgentAvatarCatalog _avatarCatalog;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<WorkspaceAgentFileService> _logger;
    private readonly IWorkspaceCliInstallations? _cliInstallations;
    private readonly IRuntimeExecutionConfigService? _executionConfig;
    private readonly ChannelDevelopmentTrust? _channelTrust;
    private readonly ConcurrentDictionary<string, byte> _creating = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly PuddingCode.Runtime.INodeBindings? _nodes;

    public WorkspaceAgentFileService(
        PuddingDataPaths paths,
        AgentTemplateFileService templateFileService,
        AgentAvatarCatalog avatarCatalog,
        IServiceScopeFactory serviceScopeFactory,
        ILogger<WorkspaceAgentFileService> logger,
        IWorkspaceCliInstallations? cliInstallations = null,
        IRuntimeExecutionConfigService? executionConfig = null,
        ChannelDevelopmentTrust? channelTrust = null,
        IWorkspaceProjectRootResolver? projectRoots = null,
        IDbContextFactory<PlatformDbContext>? folderDatabase = null,
        PuddingCode.Runtime.INodeBindings? nodes = null)
    {
        _nodes = nodes;
        _folderDatabase = folderDatabase;
        _paths = paths;
        _templateFileService = templateFileService;
        _avatarCatalog = avatarCatalog;
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _cliInstallations = cliInstallations;
        _executionConfig = executionConfig;
        _channelTrust = channelTrust;
        _projectRoots = projectRoots;
    }

    public async Task<AgentSelfStateSnapshot> InspectAsync(
        string agentInstanceId,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var instanceRoot = ResolveAgentInstanceRoot(agentInstanceId);
            var manifest = await LoadRequiredInstanceManifestAsync(agentInstanceId, ct);
            var issues = new List<string>();
            if (!string.Equals(
                    manifest.AgentInstanceId,
                    agentInstanceId,
                    StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(
                    $"manifest_agent_id_mismatch: expected '{agentInstanceId}', actual '{manifest.AgentInstanceId}'");
            }

            var documents = new List<AgentSelfStateDocumentInfo>(SelfDocumentDefinitions.Count);
            foreach (var definition in SelfDocumentDefinitions)
            {
                var reference = definition.GetReference(manifest);
                var referenced = string.Equals(
                    reference,
                    definition.FileName,
                    StringComparison.OrdinalIgnoreCase);
                if (!referenced)
                {
                    issues.Add(
                        string.IsNullOrWhiteSpace(reference)
                            ? $"manifest_reference_missing:{definition.Document}"
                            : $"manifest_reference_invalid:{definition.Document}:{reference}");
                }

                var path = Path.Combine(instanceRoot, definition.FileName);
                var exists = File.Exists(path);
                string? content = null;
                if (exists)
                {
                    content = await File.ReadAllTextAsync(path, ct);
                    if (string.IsNullOrWhiteSpace(content))
                        issues.Add($"document_empty:{definition.Document}");
                }
                else
                {
                    issues.Add($"document_missing:{definition.Document}");
                }

                documents.Add(new AgentSelfStateDocumentInfo
                {
                    Document = definition.Document,
                    FileName = definition.FileName,
                    ReferencedByManifest = referenced,
                    Exists = exists,
                    Length = content?.Length ?? 0,
                    Sha256 = content is null ? null : ComputeSha256(content),
                    LastModifiedAt = exists
                        ? new DateTimeOffset(File.GetLastWriteTimeUtc(path))
                        : null,
                });
            }

            return new AgentSelfStateSnapshot
            {
                AgentInstanceId = agentInstanceId,
                TemplateId = manifest.TemplateId,
                DisplayName = manifest.DisplayName,
                IsEnabled = manifest.IsEnabled,
                Documents = documents,
                Issues = issues,
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<AgentSelfStateDocument> ReadDocumentAsync(
        string agentInstanceId,
        string document,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var definition = ResolveSelfDocument(document);
            var instanceRoot = ResolveAgentInstanceRoot(agentInstanceId);
            var manifest = await LoadRequiredInstanceManifestAsync(agentInstanceId, ct);
            EnsureCanonicalManifestReference(manifest, definition);

            var path = Path.Combine(instanceRoot, definition.FileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    $"Agent state document '{definition.Document}' is missing. Run agent_state action=inspect for diagnostics.",
                    definition.FileName);
            }

            var content = await File.ReadAllTextAsync(path, ct);
            return new AgentSelfStateDocument
            {
                AgentInstanceId = agentInstanceId,
                Document = definition.Document,
                FileName = definition.FileName,
                Content = content,
                Sha256 = ComputeSha256(content),
                LastModifiedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path)),
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<AgentSelfStateUpdateResult> UpdateDocumentAsync(
        string agentInstanceId,
        string document,
        string content,
        string? expectedSha256 = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Agent state document content cannot be empty.", nameof(content));
        if (content.Length > MaxSelfMaintainedDocumentChars)
        {
            throw new ArgumentException(
                $"Agent state document exceeds the {MaxSelfMaintainedDocumentChars} character limit.",
                nameof(content));
        }

        await _writeLock.WaitAsync(ct);
        try
        {
            var definition = ResolveSelfDocument(document);
            var instanceRoot = ResolveAgentInstanceRoot(agentInstanceId);
            var manifest = await LoadRequiredInstanceManifestAsync(agentInstanceId, ct);
            var path = Path.Combine(instanceRoot, definition.FileName);
            var previousContent = File.Exists(path)
                ? await File.ReadAllTextAsync(path, ct)
                : null;
            var previousSha256 = previousContent is null
                ? string.Empty
                : ComputeSha256(previousContent);

            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(
                    expectedSha256.Trim(),
                    previousSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new AgentSelfStateConflictException(
                    definition.Document,
                    expectedSha256.Trim(),
                    previousSha256);
            }

            await AtomicFileWriter.WriteAsync(path, content, ct);

            var manifestReferenceRepaired = !string.Equals(
                definition.GetReference(manifest),
                definition.FileName,
                StringComparison.OrdinalIgnoreCase);
            if (manifestReferenceRepaired)
            {
                manifest = definition.SetReference(manifest);
                await AtomicFileWriter.WriteJsonAsync(
                    Path.Combine(instanceRoot, "manifest.json"),
                    manifest,
                    JsonOptions,
                    ct);
            }

            var sha256 = ComputeSha256(content);
            _logger.LogInformation(
                "Agent self-maintained document updated: agent={AgentId} document={Document} previousSha={PreviousSha} sha={Sha}",
                agentInstanceId,
                definition.Document,
                previousSha256,
                sha256);

            return new AgentSelfStateUpdateResult
            {
                AgentInstanceId = agentInstanceId,
                Document = definition.Document,
                FileName = definition.FileName,
                PreviousSha256 = previousSha256,
                Sha256 = sha256,
                Length = content.Length,
                ManifestReferenceRepaired = manifestReferenceRepaired,
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>返回工作区内第一个启用的 Audit Agent；未找到时返回 null。</summary>
    public async Task<WorkspaceAgentAuditProfile?> FindFirstEnabledAuditAgentAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        return await FindAuditAgentAsync(workspaceId, excludingAgentId: null, enabledOnly: true, ct);
    }

    /// <summary>获取工作区下所有 Agent 实例。</summary>
    public Task<List<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default)
        => ListVisibleAgentsAsync(workspaceId, null, ct);

    private static ChatAgent Identity(AgentInstanceManifest manifest, string id) =>
        new(id, manifest.Lifecycle ?? "Resident", manifest.BoundTaskId, manifest.ReclaimedAtUtc,
            manifest.IsEnabled, manifest.IsFrozen);

    private static bool MatchesWorkspace(AgentInstanceManifest manifest, string workspaceId, string agentId)
        => (manifest.WorkspaceId == workspaceId && manifest.AgentInstanceId == agentId)
            || (Identity(manifest, agentId).IsResident &&
                (manifest.WorkspaceId.Length == 0 || manifest.WorkspaceId == workspaceId) &&
                (manifest.AgentInstanceId.Length == 0 || manifest.AgentInstanceId == agentId));

    // Single manifest read for authorization, without loading prompts or avatar files.
    public async Task<ChatAgentEntry?> FindChatAgentAsync(string workspaceId, string agentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId is "." or ".." || Path.GetFileName(agentId) != agentId
            || string.IsNullOrWhiteSpace(workspaceId) || workspaceId is "." or ".." || Path.GetFileName(workspaceId) != workspaceId)
            return null;
        var reference = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
        if (reference?.AgentInstanceId != agentId || _creating.ContainsKey(agentId) ||
            (!string.IsNullOrEmpty(reference.WorkspaceId) && reference.WorkspaceId != workspaceId)) return null;
        var manifest = await LoadInstanceManifestAsync(agentId, ct);
        if (manifest is null || !MatchesWorkspace(manifest, workspaceId, agentId)) return null;
        var identity = Identity(manifest, agentId);
        return new(identity with { Enabled = identity.Enabled && reference.IsEnabled }, manifest.TemplateId, manifest.MainSessionId);
    }

    internal async Task<List<WorkspaceAgentDto>> ListVisibleAgentsAsync(string workspaceId, string? taskId, CancellationToken ct)
    {
        var agentsDir = Path.Combine(_paths.WorkspaceRoot(workspaceId), "agents");
        if (!Directory.Exists(agentsDir))
            return [];

        var agentDirs = Directory.GetDirectories(agentsDir);
        var result = new List<WorkspaceAgentDto>();

        foreach (var agentDir in agentDirs)
        {
            var refPath = Path.Combine(agentDir, "ref.json");
            if (!File.Exists(refPath)) continue;

            try
            {
                var refData = await AtomicFileWriter.ReadJsonAsync<WorkspaceAgentRef>(refPath, JsonOptions, ct);
                if (refData is null || _creating.ContainsKey(refData.AgentInstanceId)
                    || (!string.IsNullOrEmpty(refData.WorkspaceId) && refData.WorkspaceId != workspaceId)
                    || (taskId is not null && !refData.IsEnabled)) continue;

                var instanceManifest = await LoadInstanceManifestAsync(refData.AgentInstanceId, ct);
                if (instanceManifest is null || !MatchesWorkspace(instanceManifest, workspaceId, refData.AgentInstanceId)
                    || !Identity(instanceManifest, refData.AgentInstanceId).Visible(taskId)) continue;

                var avatar = await ResolveAgentAvatarAsync(instanceManifest, ct);
                result.Add(new WorkspaceAgentDto(
                    AgentId: refData.AgentInstanceId,
                    Name: instanceManifest.DisplayName ?? instanceManifest.TemplateId,
                    Description: instanceManifest.Description,
                    DisplayName: instanceManifest.DisplayName,
                    AvatarId: avatar.AvatarId,
                    AvatarUrl: avatar.AvatarUrl,
                    SourceTemplateId: instanceManifest.TemplateId,
                    MainSessionId: instanceManifest.MainSessionId,
                                        SystemPromptOverride: null,
                    PreferredProviderId: instanceManifest.PreferredProviderId,
                    PreferredModelId: instanceManifest.PreferredModelId,
                    IsEnabled: instanceManifest.IsEnabled,
                    IsFrozen: instanceManifest.IsFrozen,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    HeartbeatPrompt: await ReadAgentMdContentAsync(
                        _paths.AgentInstanceRoot(refData.AgentInstanceId),
                        instanceManifest.HeartbeatMdFile, ct),
                    Role: instanceManifest.Role,
                    SystemPrompt: instanceManifest.SystemPrompt,
                    UserPromptTemplate: instanceManifest.UserPromptTemplate,
                    MemorySearchMode: instanceManifest.MemorySearchMode,
                    ReasoningEffort: instanceManifest.ReasoningEffort,
                    MaxRounds: instanceManifest.MaxRounds,
                    MaxElapsedSeconds: instanceManifest.MaxElapsedSeconds,
                    MaxToolCallsTotal: instanceManifest.MaxToolCallsTotal,
                    ContainerImage: instanceManifest.ContainerImage,
                    MemoryLlmProviderId: instanceManifest.MemoryLlmProviderId,
                    MemoryLlmModelId: instanceManifest.MemoryLlmModelId,
                    EmbeddingProviderId: instanceManifest.EmbeddingProviderId,
                    EmbeddingModelId: instanceManifest.EmbeddingModelId,
                    AllowFileWrite: instanceManifest.Capabilities.AllowFileWrite,
                    AllowShellExecution: instanceManifest.Capabilities.AllowShellExecution,
                    AllowNetworkAccess: instanceManifest.Capabilities.AllowNetworkAccess,
                    SelectedCapabilityIds: instanceManifest.Capabilities.AllowedToolIds,
                    SkillPackageIds: instanceManifest.SkillPackageIds,
                    AllowedToolNames: instanceManifest.Capabilities.AllowedToolNames,
                    ExplorerModel: instanceManifest.ExplorerModel,
                    ResearcherModel: instanceManifest.ResearcherModel,
                    PlannerModel: instanceManifest.PlannerModel,
                    ReviewerModel: instanceManifest.ReviewerModel,
                    DeveloperModel: instanceManifest.DeveloperModel,
                    DeployerModel: instanceManifest.DeployerModel,
                    TesterModel: instanceManifest.TesterModel,
                    CliInstallationId: instanceManifest.CliBinding?.InstallationId,
                    CliModelId: instanceManifest.CliModelId,
                    CliAllowDelegationReadOnly: instanceManifest.CliAllowDelegationReadOnly,
                    CliAllowDelegationNativeTools: instanceManifest.CliAllowDelegationNativeTools,
                    CliTaskExecutionMode: instanceManifest.CliTaskExecutionMode,
                    ToolCalling: DescribeToolCalling(instanceManifest),
                    ChannelIds: instanceManifest.ChannelIds
                )
                {
                    NodeBinding = _nodes?.AgentNode(workspaceId, refData.AgentInstanceId),
                    CliActorId = instanceManifest.CliBinding?.ActorId,
                    Lifecycle = instanceManifest.Lifecycle ?? "Resident",
                    BoundTaskId = instanceManifest.BoundTaskId,
                    ReclaimedAtUtc = instanceManifest.ReclaimedAtUtc,
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load workspace agent from {Dir}", agentDir);
            }
        }

        if (_folderDatabase != null && taskId == null && result.Count != 0)
        {
            await using var db = await _folderDatabase.CreateDbContextAsync(ct);
            var folders = await db.AgentFolderMembers.AsNoTracking().Where(m => m.WorkspaceId == workspaceId)
                .ToDictionaryAsync(m => m.AgentId, m => m.FolderId, ct);
            for (var i = 0; i < result.Count; i++)
                if (folders.TryGetValue(result[i].AgentId, out var folderId))
                    result[i] = result[i] with { FolderId = folderId };
        }
        return result;
    }

    async Task<IReadOnlyList<WorkspaceAgentDto>> IWorkspaceAgentCatalog.ListAgentsAsync(
        string workspaceId,
        CancellationToken ct) =>
        await ListAgentsAsync(workspaceId, ct);

    /// <summary>获取单个 Agent 实例。</summary>
    public Task<WorkspaceAgentDto?> GetAgentAsync(string workspaceId, string agentId, CancellationToken ct = default)
        => GetVisibleAgentAsync(workspaceId, agentId, null, ct);

    internal async Task<WorkspaceAgentDto?> GetVisibleAgentAsync(string workspaceId, string agentId, string? taskId, CancellationToken ct)
    {
        var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
        if (refData is null || _creating.ContainsKey(agentId)) return null;

        var instanceManifest = await LoadInstanceManifestAsync(agentId, ct);
        if (refData.AgentInstanceId != agentId || instanceManifest is null || !MatchesWorkspace(instanceManifest, workspaceId, agentId)
            || (!string.IsNullOrEmpty(refData.WorkspaceId) && refData.WorkspaceId != workspaceId)
            || (taskId is not null && !refData.IsEnabled)
            || !Identity(instanceManifest, agentId).Visible(taskId)) return null;

        var avatar = await ResolveAgentAvatarAsync(instanceManifest, ct);
        return new WorkspaceAgentDto(
            AgentId: agentId,
            Name: instanceManifest.DisplayName ?? instanceManifest.TemplateId,
            Description: instanceManifest.Description,
            DisplayName: instanceManifest.DisplayName,
            AvatarId: avatar.AvatarId,
            AvatarUrl: avatar.AvatarUrl,
            SourceTemplateId: instanceManifest.TemplateId,
            MainSessionId: instanceManifest.MainSessionId,
                                SystemPromptOverride: null,
                    PreferredProviderId: instanceManifest.PreferredProviderId,
                    PreferredModelId: instanceManifest.PreferredModelId,
                    IsEnabled: instanceManifest.IsEnabled,
                    IsFrozen: instanceManifest.IsFrozen,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    HeartbeatPrompt: await ReadAgentMdContentAsync(
                        _paths.AgentInstanceRoot(agentId),
                        instanceManifest.HeartbeatMdFile, ct),
                    Role: instanceManifest.Role,
                    SystemPrompt: instanceManifest.SystemPrompt,
                    UserPromptTemplate: instanceManifest.UserPromptTemplate,
                    MemorySearchMode: instanceManifest.MemorySearchMode,
                    ReasoningEffort: instanceManifest.ReasoningEffort,
                    MaxRounds: instanceManifest.MaxRounds,
                    MaxElapsedSeconds: instanceManifest.MaxElapsedSeconds,
                    MaxToolCallsTotal: instanceManifest.MaxToolCallsTotal,
                    ContainerImage: instanceManifest.ContainerImage,
                    MemoryLlmProviderId: instanceManifest.MemoryLlmProviderId,
                    MemoryLlmModelId: instanceManifest.MemoryLlmModelId,
                    EmbeddingProviderId: instanceManifest.EmbeddingProviderId,
                    EmbeddingModelId: instanceManifest.EmbeddingModelId,
                    AllowFileWrite: instanceManifest.Capabilities.AllowFileWrite,
                    AllowShellExecution: instanceManifest.Capabilities.AllowShellExecution,
                    AllowNetworkAccess: instanceManifest.Capabilities.AllowNetworkAccess,
                    SelectedCapabilityIds: instanceManifest.Capabilities.AllowedToolIds,
                    SkillPackageIds: instanceManifest.SkillPackageIds,
                    AllowedToolNames: instanceManifest.Capabilities.AllowedToolNames,
                    ExplorerModel: instanceManifest.ExplorerModel,
                    ResearcherModel: instanceManifest.ResearcherModel,
                    PlannerModel: instanceManifest.PlannerModel,
                    ReviewerModel: instanceManifest.ReviewerModel,
                    DeveloperModel: instanceManifest.DeveloperModel,
                    DeployerModel: instanceManifest.DeployerModel,
                    TesterModel: instanceManifest.TesterModel,
                    SoulMdContent: await ReadAgentMdContentAsync(_paths.AgentInstanceRoot(agentId), instanceManifest.SoulMdFile, ct),
                    AgentsMdContent: await ReadAgentMdContentAsync(_paths.AgentInstanceRoot(agentId), instanceManifest.AgentsMdFile, ct),
                    ToolsMdContent: await ReadAgentMdContentAsync(_paths.AgentInstanceRoot(agentId), instanceManifest.ToolsMdFile, ct),
                    BootstrapMdContent: await ReadAgentMdContentAsync(_paths.AgentInstanceRoot(agentId), instanceManifest.BootstrapMdFile, ct),
                    MemoryMdContent: await ReadAgentMdContentAsync(_paths.AgentInstanceRoot(agentId), instanceManifest.MemoryMdFile, ct),
                    CliInstallationId: instanceManifest.CliBinding?.InstallationId,
                    CliModelId: instanceManifest.CliModelId,
                    CliAllowDelegationReadOnly: instanceManifest.CliAllowDelegationReadOnly,
                    CliAllowDelegationNativeTools: instanceManifest.CliAllowDelegationNativeTools,
                    CliTaskExecutionMode: instanceManifest.CliTaskExecutionMode,
                    ToolCalling: DescribeToolCalling(instanceManifest),
                    ChannelIds: instanceManifest.ChannelIds
                )
                {
                    NodeBinding = _nodes?.AgentNode(workspaceId, agentId),
                    FolderId = taskId == null ? await GetFolderIdAsync(workspaceId, agentId, ct) : null,
                    Lifecycle = instanceManifest.Lifecycle ?? "Resident",
                    BoundTaskId = instanceManifest.BoundTaskId,
                    ReclaimedAtUtc = instanceManifest.ReclaimedAtUtc,
                };
        }

    /// <summary>
    /// 在工作区下创建 Agent 实例。
    /// <paramref name="canEnableLocalCli"/> 表示调用方具有管理员权限，同时控制本机 CLI 启用及
    /// 创建时将 Chat 页面渠道信任设为 <c>verified</c> 的权限边界；未指定 <see cref="CreateWorkspaceAgentRequest.WebChatTrustMode"/>
    /// 时不写入 channel-trust 文件，保持既有 Agent 与外部渠道默认受限语义。
    /// </summary>
    public Task<WorkspaceAgentDto> CreateAgentAsync(string workspaceId, CreateWorkspaceAgentRequest req, CancellationToken ct = default,
        string? actorId = null, bool canEnableLocalCli = false, bool canBindNode = false)
        => CreateAgentCoreAsync(workspaceId, req, ct, actorId, canEnableLocalCli, requireEnabledTemplate: false,
            grantManagement: false, canBindNode: canBindNode, ensureMainSession: true);

    internal Task<WorkspaceAgentDto> CreateManagedAgentAsync(CrewPrincipal who, CreateWorkspaceAgentRequest req,
        bool grantManagement, CancellationToken ct) =>
        CreateAgentCoreAsync(who.WorkspaceId, req, ct, who.ActorId, canEnableLocalCli: false,
            requireEnabledTemplate: true, grantManagement: grantManagement, ensureMainSession: false);

    private async Task<WorkspaceAgentDto> CreateAgentCoreAsync(string workspaceId, CreateWorkspaceAgentRequest req,
        CancellationToken ct, string? actorId, bool canEnableLocalCli, bool requireEnabledTemplate, bool grantManagement,
        bool canBindNode = false, bool ensureMainSession = false)
    {
        await _writeLock.WaitAsync(ct);
        string? agentInstanceId = null;
        string? instanceRoot = null;
        string? refDir = null;
        Action? undoActivation = null;
        try
        {
            string? webChatTrustMode = null;
            if (req.WebChatTrustMode is { } rawWebChatTrustMode)
            {
                webChatTrustMode = rawWebChatTrustMode.Trim();
                if (webChatTrustMode is not ("restricted" or "verified"))
                    throw new ArgumentException("Chat 页面渠道信任设置无效，仅支持 restricted 或 verified。");
                if (webChatTrustMode == "verified" && !canEnableLocalCli)
                    throw new UnauthorizedAccessException("当前账号无权开启 Chat 页面渠道信任，请联系管理员设置。");
                if (_channelTrust is null)
                    throw new InvalidOperationException("渠道信任服务未配置，无法保存 Chat 页面渠道信任设置。");
            }

            AgentCliBinding? binding = null;
            if (req.LocalCliDriver is { } driver)
            {
                if (!canEnableLocalCli || string.IsNullOrWhiteSpace(actorId) || _cliInstallations == null)
                    throw new UnauthorizedAccessException();
                if (req.CliInstallationId != null) throw new ArgumentException("请选择一个工具。");
                var activation = _cliInstallations.EnableLocal(workspaceId, actorId, driver);
                undoActivation = activation.Undo;
                binding = new(activation.InstallationId, actorId);
            }
            if (req.CliInstallationId is { } installationId)
            {
                if (_cliInstallations is null || string.IsNullOrWhiteSpace(actorId))
                    throw new UnauthorizedAccessException("当前账号无权绑定此 CLI 安装。");
                _cliInstallations.Require(workspaceId, actorId, installationId);
                binding = new(installationId, actorId);
            }
            string? cliModel = null;
            if (req.CliModelId is { } rawCliModel)
            {
                var trimmed = rawCliModel.Trim();
                if (trimmed.Length > 0)
                {
                    if (binding is null)
                        throw new ArgumentException("仅本机 CLI 智能体支持指定 CLI 模型。");
                    if (!System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[a-zA-Z0-9_][a-zA-Z0-9_./:+-]{0,127}$"))
                        throw new ArgumentException("模型名称格式不正确，请从列表选择或输入工具支持的模型名称。");
                    cliModel = trimmed;
                }
            }

            var cliTaskExecutionMode = req.CliTaskExecutionMode is { } rawTaskExecutionMode
                ? NormalizeCliTaskExecutionMode(rawTaskExecutionMode)
                : null;
            if (cliTaskExecutionMode != null && binding is null)
                throw new ArgumentException("仅本机 CLI 智能体支持设置任务派单执行档位。");

            var requestedTemplateId = string.IsNullOrWhiteSpace(req.SourceTemplateId)
                ? "general-assistant"
                : req.SourceTemplateId.Trim();
            if (await IsAuditTemplateAsync(requestedTemplateId, ct))
                await EnsureNoOtherAuditAgentAsync(workspaceId, excludingAgentId: null, ct);

            var template = await ResolveTemplateAsync(requestedTemplateId, ct);
            if (requireEnabledTemplate && (template is { IsEnabled: false } ||
                template == null && requestedTemplateId != "general-assistant"))
                throw new ArgumentException("请选择已启用的模板。");

            var prefix = $"{workspaceId}.{req.SourceTemplateId ?? "agent"}";
            var readablePrefix = string.Join("_", prefix[..Math.Min(prefix.Length, 36)].Split(Path.GetInvalidFileNameChars()));
            agentInstanceId = $"{readablePrefix}.{Guid.NewGuid():N}";

            _nodes?.BindNew(workspaceId, agentInstanceId, req.NodeBinding, canBindNode);

            // 创建 agent instance 目录
            _creating.TryAdd(agentInstanceId, 0);
            instanceRoot = _paths.AgentInstanceRoot(agentInstanceId);
            Directory.CreateDirectory(instanceRoot);
            Directory.CreateDirectory(_paths.AgentInstanceConfigRoot(agentInstanceId));

            // 写入 Markdown 文件（从模板复制或使用默认内容）
            var soulMd = await WriteAgentMdFileAsync(
                instanceRoot, "SOUL.md", req.SoulMdContent ?? template?.PersonaPrompt, ct);
            var agentsMd = await WriteAgentMdFileAsync(
                instanceRoot, "AGENTS.md", req.AgentsMdContent ?? template?.AgentsPrompt, ct);
            var toolsMd = await WriteAgentMdFileAsync(
                instanceRoot, "TOOLS.md", req.ToolsMdContent ?? template?.ToolsDescription, ct);
            var bootstrapMd = await WriteAgentMdFileAsync(
                instanceRoot, "BOOTSTRAP.md", req.BootstrapMdContent ?? template?.BootstrapTemplate, ct);
            var memoryMd = await WriteAgentMdFileAsync(
                instanceRoot, "MEMORY.md", req.MemoryMdContent ?? template?.MemoryPrompt, ct);
            var heartbeatMd = await WriteAgentMdFileAsync(instanceRoot, "heartbeatPrompt.md",
                req.HeartbeatPrompt ?? ResolveDefaultHeartbeatPrompt($"create:{agentInstanceId}"), ct);

            var avatar = ResolveAvatarFromTemplate(template);

            var initialCapabilities = ResolveInitialCapabilities(binding is not null, req.SelectedCapabilityIds, template);
            if (grantManagement) initialCapabilities = WithManagementGrant(initialCapabilities, true);

            var instanceManifest = new AgentInstanceManifest
            {
                AgentInstanceId = agentInstanceId,
                CliBinding = binding,
                CliModelId = cliModel,
                CliAllowDelegationReadOnly = binding is null ? null : req.CliAllowDelegationNativeTools != true && (req.CliAllowDelegationReadOnly ?? true),
                CliAllowDelegationNativeTools = binding is null ? null : req.CliAllowDelegationNativeTools == true,
                CliTaskExecutionMode = binding is null ? null : cliTaskExecutionMode,
                TemplateId = requestedTemplateId,
                Runtime = template?.Runtime is { } runtime ? runtime with { PtcWorkspace = null } : null,
                WorkspaceId = workspaceId,
                DisplayName = req.DisplayName ?? req.Name,
                Description = req.Description,
                AvatarId = req.AvatarId ?? avatar.AvatarId,
                AvatarUrl = req.AvatarUrl ?? avatar.AvatarUrl,
                IsEnabled = req.IsEnabled,
                Paths = new AgentInstancePaths { Config = "config", Workspace = "workspace", State = "state", Logs = "logs" },

                Role = req.Role ?? template?.Role,
                SystemPrompt = req.SystemPrompt ?? template?.SystemPrompt,
                UserPromptTemplate = req.UserPromptTemplate ?? template?.UserPromptTemplate,
                MemorySearchMode = req.MemorySearchMode ?? template?.MemorySearchMode ?? "deep",
                ReasoningEffort = req.ReasoningEffort ?? template?.ReasoningEffort,
                MaxRounds = req.MaxRounds ?? template?.MaxRounds ?? 200,
                MaxElapsedSeconds = req.MaxElapsedSeconds ?? template?.MaxElapsedSeconds ?? 86400,
                MaxToolCallsTotal = req.MaxToolCallsTotal ?? template?.MaxToolCallsTotal ?? 400,
                ContainerImage = req.ContainerImage ?? template?.ContainerImage,
                DefaultLlmProfiles = new AgentDefaultLlmProfiles
                {
                    Conscious = template?.ConsciousProfileId,
                    Subconscious = template?.SubconsciousProfileId,
                },
                PreferredProviderId = req.PreferredProviderId ?? template?.PreferredProviderId,
                PreferredModelId = req.PreferredModelId ?? template?.PreferredModelId,
                MemoryLlmProviderId = req.MemoryLlmProviderId ?? template?.MemoryLlmProviderId,
                MemoryLlmModelId = req.MemoryLlmModelId ?? template?.MemoryLlmModelId,
                EmbeddingProviderId = req.EmbeddingProviderId ?? template?.EmbeddingProviderId,
                EmbeddingModelId = req.EmbeddingModelId ?? template?.EmbeddingModelId,
                ExplorerModel = NormalizeSmartRoleModel(req.ExplorerModel),
                ResearcherModel = NormalizeSmartRoleModel(req.ResearcherModel),
                PlannerModel = NormalizeSmartRoleModel(req.PlannerModel),
                ReviewerModel = NormalizeSmartRoleModel(req.ReviewerModel),
                DeveloperModel = NormalizeSmartRoleModel(req.DeveloperModel),
                DeployerModel = NormalizeSmartRoleModel(req.DeployerModel),
                TesterModel = NormalizeSmartRoleModel(req.TesterModel),
                Capabilities = initialCapabilities,
                SkillPackageIds = req.SkillPackageIds ?? template?.SelectedSkillPackageIds ?? [],

                SoulMdFile = soulMd,
                AgentsMdFile = agentsMd,
                ToolsMdFile = toolsMd,
                BootstrapMdFile = bootstrapMd,
                MemoryMdFile = memoryMd,
                HeartbeatMdFile = heartbeatMd,
            };

            await AtomicFileWriter.WriteJsonAsync(
                Path.Combine(instanceRoot, "manifest.json"),
                instanceManifest,
                JsonOptions,
                ct);

            // 写入管理兼容镜像；主 Agent 执行路由只以 manifest preferred* 字段为准。
            var llmSnapshot = new AgentInstanceLlmConfig
            {
                Conscious = new AgentLlmBinding
                {
                    ProfileId = null,
                    ProviderId = instanceManifest.PreferredProviderId,
                    ModelId = instanceManifest.PreferredModelId,
                    ReasoningEffort = instanceManifest.ReasoningEffort,
                },
                Subconscious = new AgentLlmBinding
                {
                    ProfileId = null,
                    ProviderId = instanceManifest.MemoryLlmProviderId,
                    ModelId = instanceManifest.MemoryLlmModelId,
                },
            };
            var configPath = _paths.AgentInstanceConfigFile(agentInstanceId, "llm.json");
            if (!File.Exists(configPath))
                await AtomicFileWriter.WriteJsonAsync(configPath, llmSnapshot, JsonOptions, ct);

            refDir = _paths.WorkspaceAgentRoot(workspaceId, agentInstanceId);
            Directory.CreateDirectory(refDir);
            var workspaceRef = new WorkspaceAgentRef { AgentInstanceId = agentInstanceId, WorkspaceId = workspaceId, AgentPath = Path.GetRelativePath(refDir, instanceRoot), IsEnabled = true };
            await AtomicFileWriter.WriteJsonAsync(Path.Combine(refDir, "ref.json"), workspaceRef, JsonOptions, ct);

            var resolvedAvatar = await ResolveAgentAvatarAsync(instanceManifest, ct);
            var result = new WorkspaceAgentDto(
                AgentId: agentInstanceId,
                Name: instanceManifest.DisplayName ?? instanceManifest.TemplateId,
                Description: instanceManifest.Description,
                DisplayName: instanceManifest.DisplayName,
                AvatarId: resolvedAvatar.AvatarId,
                AvatarUrl: resolvedAvatar.AvatarUrl,
                SourceTemplateId: instanceManifest.TemplateId,
                MainSessionId: instanceManifest.MainSessionId,
                SystemPromptOverride: null,
                PreferredProviderId: instanceManifest.PreferredProviderId,
                PreferredModelId: instanceManifest.PreferredModelId,
                IsEnabled: instanceManifest.IsEnabled,
                IsFrozen: instanceManifest.IsFrozen,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                HeartbeatPrompt: await ReadAgentMdContentAsync(instanceRoot, heartbeatMd, ct),
                Role: instanceManifest.Role,
                SystemPrompt: instanceManifest.SystemPrompt,
                UserPromptTemplate: instanceManifest.UserPromptTemplate,
                MemorySearchMode: instanceManifest.MemorySearchMode,
                ReasoningEffort: instanceManifest.ReasoningEffort,
                MaxRounds: instanceManifest.MaxRounds,
                MaxElapsedSeconds: instanceManifest.MaxElapsedSeconds,
                MaxToolCallsTotal: instanceManifest.MaxToolCallsTotal,
                ContainerImage: instanceManifest.ContainerImage,
                MemoryLlmProviderId: instanceManifest.MemoryLlmProviderId,
                MemoryLlmModelId: instanceManifest.MemoryLlmModelId,
                EmbeddingProviderId: instanceManifest.EmbeddingProviderId,
                EmbeddingModelId: instanceManifest.EmbeddingModelId,
                AllowFileWrite: instanceManifest.Capabilities.AllowFileWrite,
                AllowShellExecution: instanceManifest.Capabilities.AllowShellExecution,
                AllowNetworkAccess: instanceManifest.Capabilities.AllowNetworkAccess,
                SelectedCapabilityIds: instanceManifest.Capabilities.AllowedToolIds,
                SkillPackageIds: instanceManifest.SkillPackageIds,
                AllowedToolNames: instanceManifest.Capabilities.AllowedToolNames,
                ExplorerModel: instanceManifest.ExplorerModel,
                ResearcherModel: instanceManifest.ResearcherModel,
                PlannerModel: instanceManifest.PlannerModel,
                ReviewerModel: instanceManifest.ReviewerModel,
                DeveloperModel: instanceManifest.DeveloperModel,
                DeployerModel: instanceManifest.DeployerModel,
                TesterModel: instanceManifest.TesterModel,
                CliInstallationId: instanceManifest.CliBinding?.InstallationId,
                CliModelId: instanceManifest.CliModelId,
                CliAllowDelegationReadOnly: instanceManifest.CliAllowDelegationReadOnly,
                CliAllowDelegationNativeTools: instanceManifest.CliAllowDelegationNativeTools,
                    CliTaskExecutionMode: instanceManifest.CliTaskExecutionMode,
                ToolCalling: DescribeToolCalling(instanceManifest),
                ChannelIds: instanceManifest.ChannelIds
            );
            // The library commit is the last fallible write before publishing the instance to readers.
            await EnsureDefaultMemoryLibraryAsync(workspaceId, agentInstanceId, ct);
            if (webChatTrustMode is not null)
            {
                await _channelTrust!.SaveAsync(
                    workspaceId,
                    agentInstanceId,
                    ChannelDevelopmentTrust.Web,
                    new ChannelTrustSettings(webChatTrustMode, []),
                    ct);
            }
            if (ensureMainSession)
            {
                await using var scope = _serviceScopeFactory.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<ISessionRepository>() is not null)
                {
                    var main = await AgentMainSessionResolver.EnsureResidentMainAsync(
                        scope.ServiceProvider,
                        workspaceId,
                        agentInstanceId,
                        instanceManifest.TemplateId,
                        actorId,
                        knownMainSessionId: null,
                        resolveExisting: false,
                        ct);
                    instanceManifest = instanceManifest with { MainSessionId = main.SessionId };
                    await AtomicFileWriter.WriteJsonAsync(
                        Path.Combine(instanceRoot, "manifest.json"),
                        instanceManifest,
                        JsonOptions,
                        ct);
                    result = result with { MainSessionId = main.SessionId };
                    _logger.LogInformation(
                        "Workspace agent main session ensured on create: workspace={Workspace} agent={AgentId} session={SessionId}",
                        workspaceId,
                        agentInstanceId,
                        main.SessionId);
                }
            }
            return _nodes == null ? result : result with { NodeBinding = _nodes.AgentNode(workspaceId, agentInstanceId) };
        }
        catch
        {
            if (agentInstanceId != null) _nodes?.Release(workspaceId, agentInstanceId);
            if (refDir != null) TryDeleteDirectory(refDir);
            if (instanceRoot != null) TryDeleteDirectory(instanceRoot);
            undoActivation?.Invoke();
            throw;
        }
        finally
        {
            if (agentInstanceId != null) _creating.TryRemove(agentInstanceId, out _);
            _writeLock.Release();
        }
    }

    private static string? NormalizeCliTaskExecutionMode(string raw)
    {
        var mode = raw.Trim().ToLowerInvariant();
        return mode switch
        {
            "" => null,
            "none" or "readonly" or "worktree" => mode,
            _ => throw new ArgumentException("任务派单执行档位无效，仅支持 none、readonly 或 worktree。")
        };
    }

    /// <summary>更新 Agent 实例。</summary>
    public async Task<WorkspaceAgentDto> UpdateAgentAsync(string workspaceId, string agentId, UpdateWorkspaceAgentRequest req,
        CancellationToken ct = default, string? actorId = null)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var instanceManifest = await LoadInstanceManifestAsync(agentId, ct);
            if (instanceManifest is null || !Identity(instanceManifest, agentId).IsResident)
                throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var instanceRoot = _paths.AgentInstanceRoot(agentId);
            var requestedTemplateId = string.IsNullOrWhiteSpace(req.SourceTemplateId)
                ? instanceManifest.TemplateId
                : req.SourceTemplateId.Trim();

            if (await IsAuditTemplateAsync(requestedTemplateId, ct))
                await EnsureNoOtherAuditAgentAsync(workspaceId, excludingAgentId: agentId, ct);

            var cliModel = instanceManifest.CliModelId;
            if (req.CliModelId is { } selection)
            {
                if (string.IsNullOrWhiteSpace(actorId) || instanceManifest.WorkspaceId != workspaceId ||
                    _cliInstallations?.List(workspaceId, actorId).Any(i => instanceManifest.CliBinding is { } binding
                        ? binding.ActorId == actorId && i.InstallationId == binding.InstallationId
                        : i.AgentId == agentId) != true)
                    throw new UnauthorizedAccessException();
                selection = selection.Trim();
                if (selection.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(selection, @"^[a-zA-Z0-9_][a-zA-Z0-9_./:+-]{0,127}$"))
                    throw new ArgumentException("模型名称格式不正确，请从列表选择或输入工具支持的模型名称。");
                cliModel = selection.Length == 0 ? null : selection;
            }

            var cliTaskExecutionMode = instanceManifest.CliTaskExecutionMode;
            if (req.CliTaskExecutionMode is { } rawTaskExecutionMode)
            {
                cliTaskExecutionMode = NormalizeCliTaskExecutionMode(rawTaskExecutionMode);
                if (cliTaskExecutionMode != null && instanceManifest.CliBinding is null)
                    throw new ArgumentException("仅本机 CLI 智能体支持设置任务派单执行档位。");
            }

            var updatedCapabilities = ResolveUpdatedCapabilities(instanceManifest.Capabilities, req);
            var updated = instanceManifest with
            {
                TemplateId = requestedTemplateId,
                Runtime = ResolveToolCalling(instanceManifest, workspaceId, requestedTemplateId, req),
                CliModelId = cliModel,
                CliAllowDelegationReadOnly = instanceManifest.CliBinding is null
                    ? null
                    : req.CliAllowDelegationNativeTools == true ? false
                    : (req.CliAllowDelegationReadOnly ?? instanceManifest.CliAllowDelegationReadOnly),
                CliAllowDelegationNativeTools = instanceManifest.CliBinding is null
                    ? null
                    : req.CliAllowDelegationNativeTools ?? (req.CliAllowDelegationReadOnly.HasValue ? false : instanceManifest.CliAllowDelegationNativeTools),
                CliTaskExecutionMode = instanceManifest.CliBinding is null ? null : cliTaskExecutionMode,
                DisplayName = req.DisplayName ?? req.Name,
                Description = req.Description,
                AvatarId = req.AvatarId ?? instanceManifest.AvatarId,
                AvatarUrl = req.AvatarUrl ?? instanceManifest.AvatarUrl,
                IsEnabled = req.IsEnabled,
                Role = req.Role ?? instanceManifest.Role,
                SystemPrompt = req.SystemPrompt ?? instanceManifest.SystemPrompt,
                UserPromptTemplate = req.UserPromptTemplate ?? instanceManifest.UserPromptTemplate,
                MemorySearchMode = req.MemorySearchMode ?? instanceManifest.MemorySearchMode,
                ReasoningEffort = req.ReasoningEffort ?? instanceManifest.ReasoningEffort,
                MaxRounds = req.MaxRounds ?? instanceManifest.MaxRounds,
                MaxElapsedSeconds = req.MaxElapsedSeconds ?? instanceManifest.MaxElapsedSeconds,
                MaxToolCallsTotal = req.MaxToolCallsTotal ?? instanceManifest.MaxToolCallsTotal,
                ContainerImage = req.ContainerImage ?? instanceManifest.ContainerImage,
                PreferredProviderId = req.PreferredProviderId ?? instanceManifest.PreferredProviderId,
                PreferredModelId = req.PreferredModelId ?? instanceManifest.PreferredModelId,
                MemoryLlmProviderId = req.MemoryLlmProviderId ?? instanceManifest.MemoryLlmProviderId,
                MemoryLlmModelId = req.MemoryLlmModelId ?? instanceManifest.MemoryLlmModelId,
                EmbeddingProviderId = req.EmbeddingProviderId ?? instanceManifest.EmbeddingProviderId,
                EmbeddingModelId = req.EmbeddingModelId ?? instanceManifest.EmbeddingModelId,
                ExplorerModel = NormalizeSmartRoleModel(req.ExplorerModel),
                ResearcherModel = NormalizeSmartRoleModel(req.ResearcherModel),
                PlannerModel = NormalizeSmartRoleModel(req.PlannerModel),
                ReviewerModel = NormalizeSmartRoleModel(req.ReviewerModel),
                DeveloperModel = NormalizeSmartRoleModel(req.DeveloperModel),
                DeployerModel = NormalizeSmartRoleModel(req.DeployerModel),
                TesterModel = NormalizeSmartRoleModel(req.TesterModel),
                Capabilities = updatedCapabilities,
                SkillPackageIds = req.SkillPackageIds ?? instanceManifest.SkillPackageIds,
            };

            var llmConfigPath = _paths.AgentInstanceConfigFile(agentId, "llm.json");
            var existingLlm = File.Exists(llmConfigPath)
                ? await AtomicFileWriter.ReadJsonAsync<AgentInstanceLlmConfig>(
                    llmConfigPath,
                    JsonOptions,
                    ct)
                : null;
            var updatedLlm = new AgentInstanceLlmConfig
            {
                Conscious = new AgentLlmBinding
                {
                    ProfileId = existingLlm?.Conscious?.ProfileId
                        ?? instanceManifest.DefaultLlmProfiles.Conscious,
                    ProviderId = updated.PreferredProviderId,
                    ModelId = updated.PreferredModelId,
                    ReasoningEffort = updated.ReasoningEffort,
                    ThinkingMode = existingLlm?.Conscious?.ThinkingMode,
                },
                Subconscious = new AgentLlmBinding
                {
                    ProfileId = existingLlm?.Subconscious?.ProfileId
                        ?? instanceManifest.DefaultLlmProfiles.Subconscious,
                    ProviderId = updated.MemoryLlmProviderId,
                    ModelId = updated.MemoryLlmModelId,
                    ReasoningEffort = existingLlm?.Subconscious?.ReasoningEffort,
                    ThinkingMode = existingLlm?.Subconscious?.ThinkingMode,
                },
            };

            await AtomicFileWriter.WriteJsonAsync(
                llmConfigPath,
                updatedLlm,
                JsonOptions,
                ct);

            // null 表示未提交；空串表示清空。首次添加文档时必须同时登记 manifest 引用，
            // 否则编辑页和运行时都无法再次加载已写入的文件。
            updated = updated with
            {
                SoulMdFile = await WriteAgentMdFileAsync(instanceRoot, "SOUL.md", req.SoulMdContent, ct) ?? updated.SoulMdFile,
                AgentsMdFile = await WriteAgentMdFileAsync(instanceRoot, "AGENTS.md", req.AgentsMdContent, ct) ?? updated.AgentsMdFile,
                ToolsMdFile = await WriteAgentMdFileAsync(instanceRoot, "TOOLS.md", req.ToolsMdContent, ct) ?? updated.ToolsMdFile,
                BootstrapMdFile = await WriteAgentMdFileAsync(instanceRoot, "BOOTSTRAP.md", req.BootstrapMdContent, ct) ?? updated.BootstrapMdFile,
                MemoryMdFile = await WriteAgentMdFileAsync(instanceRoot, "MEMORY.md", req.MemoryMdContent, ct) ?? updated.MemoryMdFile,
                HeartbeatMdFile = await WriteAgentMdFileAsync(instanceRoot, "heartbeatPrompt.md", req.HeartbeatPrompt, ct) ?? updated.HeartbeatMdFile,
            };

            await AtomicFileWriter.WriteJsonAsync(
                Path.Combine(instanceRoot, "manifest.json"),
                updated, JsonOptions, ct);

            _logger.LogInformation("Workspace agent updated: {AgentId}", agentId);

            var heartbeatContent = await ReadAgentMdContentAsync(instanceRoot, updated.HeartbeatMdFile, ct);
            var avatar = await ResolveAgentAvatarAsync(updated, ct);
            return new WorkspaceAgentDto(
                AgentId: agentId,
                Name: updated.DisplayName ?? updated.TemplateId,
                Description: updated.Description,
                DisplayName: updated.DisplayName,
                AvatarId: avatar.AvatarId,
                AvatarUrl: avatar.AvatarUrl,
                SourceTemplateId: updated.TemplateId,
                MainSessionId: updated.MainSessionId,
                SystemPromptOverride: null,
                PreferredProviderId: updated.PreferredProviderId,
                PreferredModelId: updated.PreferredModelId,
                IsEnabled: req.IsEnabled,
                IsFrozen: updated.IsFrozen,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                HeartbeatPrompt: heartbeatContent,
                Role: updated.Role,
                SystemPrompt: updated.SystemPrompt,
                UserPromptTemplate: updated.UserPromptTemplate,
                MemorySearchMode: updated.MemorySearchMode,
                ReasoningEffort: updated.ReasoningEffort,
                MaxRounds: updated.MaxRounds,
                MaxElapsedSeconds: updated.MaxElapsedSeconds,
                MaxToolCallsTotal: updated.MaxToolCallsTotal,
                ContainerImage: updated.ContainerImage,
                MemoryLlmProviderId: updated.MemoryLlmProviderId,
                MemoryLlmModelId: updated.MemoryLlmModelId,
                EmbeddingProviderId: updated.EmbeddingProviderId,
                EmbeddingModelId: updated.EmbeddingModelId,
                AllowFileWrite: updated.Capabilities.AllowFileWrite,
                AllowShellExecution: updated.Capabilities.AllowShellExecution,
                AllowNetworkAccess: updated.Capabilities.AllowNetworkAccess,
                SelectedCapabilityIds: updated.Capabilities.AllowedToolIds,
                SkillPackageIds: updated.SkillPackageIds,
                AllowedToolNames: updated.Capabilities.AllowedToolNames,
                ExplorerModel: updated.ExplorerModel,
                ResearcherModel: updated.ResearcherModel,
                PlannerModel: updated.PlannerModel,
                ReviewerModel: updated.ReviewerModel,
                DeveloperModel: updated.DeveloperModel,
                DeployerModel: updated.DeployerModel,
                TesterModel: updated.TesterModel,
                SoulMdContent: await ReadAgentMdContentAsync(instanceRoot, updated.SoulMdFile, ct),
                AgentsMdContent: await ReadAgentMdContentAsync(instanceRoot, updated.AgentsMdFile, ct),
                ToolsMdContent: await ReadAgentMdContentAsync(instanceRoot, updated.ToolsMdFile, ct),
                BootstrapMdContent: await ReadAgentMdContentAsync(instanceRoot, updated.BootstrapMdFile, ct),
                MemoryMdContent: await ReadAgentMdContentAsync(instanceRoot, updated.MemoryMdFile, ct),
                CliInstallationId: updated.CliBinding?.InstallationId,
                CliModelId: updated.CliModelId,
                CliAllowDelegationReadOnly: updated.CliAllowDelegationReadOnly,
                CliAllowDelegationNativeTools: updated.CliAllowDelegationNativeTools,
                CliTaskExecutionMode: updated.CliTaskExecutionMode,
                ToolCalling: DescribeToolCalling(updated),
                ChannelIds: updated.ChannelIds
            ) { FolderId = await GetFolderIdAsync(workspaceId, agentId, ct), NodeBinding = _nodes?.AgentNode(workspaceId, agentId) };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Explicit management grants share the same write lock. Ordinary profile edits preserve them.</summary>
    public async Task<WorkspaceAgentDto> SetManagementGrantAsync(string workspaceId, string agentId, bool enabled,
        CancellationToken ct = default, string? operatorUserId = null)
    {
        if (!SafeKey(workspaceId) || !SafeKey(agentId)) throw new KeyNotFoundException();
        if (string.Equals(agentId, operatorUserId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();

        await _writeLock.WaitAsync(ct);
        try
        {
            var reference = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (reference?.AgentInstanceId != agentId || reference.WorkspaceId != workspaceId || _creating.ContainsKey(agentId))
                throw new KeyNotFoundException();
            var manifest = await LoadInstanceManifestAsync(agentId, ct);
            if (manifest?.WorkspaceId != workspaceId || manifest.AgentInstanceId != agentId || !Identity(manifest, agentId).IsResident)
                throw new KeyNotFoundException();

            var capabilities = manifest.Capabilities;
            var previous = capabilities.AllowedToolIds.Contains(IAgentManagementGrantChecker.Agents, StringComparer.OrdinalIgnoreCase);
            var next = WithManagementGrant(capabilities, enabled);
            if (next.AllowTools != capabilities.AllowTools || !next.AllowedToolIds.SequenceEqual(capabilities.AllowedToolIds))
            {
                await AtomicFileWriter.WriteJsonAsync(Path.Combine(_paths.AgentInstanceRoot(agentId), "manifest.json"),
                    manifest with { Capabilities = next }, JsonOptions, ct);
            }
            _logger.LogInformation("Management grant {WorkspaceId} {AgentId} by {OperatorUserId}: {PreviousGranted} -> {Granted} at {TimestampUtc}",
                workspaceId, agentId, operatorUserId, previous, enabled, DateTimeOffset.UtcNow);
            return await GetAgentAsync(workspaceId, agentId, ct) ?? throw new KeyNotFoundException();
        }
        finally { _writeLock.Release(); }
    }

    private static AgentCapabilitiesConfig WithManagementGrant(AgentCapabilitiesConfig capabilities, bool enabled)
    {
        var ids = capabilities.AllowedToolIds.Where(ExecutionOnly).ToList();
        if (enabled) ids.Add(IAgentManagementGrantChecker.Agents);
        return capabilities with { AllowedToolIds = ids, AllowTools = enabled || capabilities.AllowTools };
    }

    /// <summary>冻结/解冻 Agent 实例。冻结后心跳不再发送。</summary>
    public async Task<WorkspaceAgentDto> SetFrozenAsync(
        string workspaceId,
        string agentId,
        bool frozen,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct)
                ?? throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var manifest = await LoadInstanceManifestAsync(agentId, ct)
                ?? throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            if (!Identity(manifest, agentId).IsResident) throw new KeyNotFoundException();
            if (manifest.IsFrozen == frozen)
                return (await GetAgentAsync(workspaceId, agentId, ct))!;

            var updated = manifest with { IsFrozen = frozen };
            await AtomicFileWriter.WriteJsonAsync(
                Path.Combine(_paths.AgentInstanceRoot(agentId), "manifest.json"),
                updated, JsonOptions, ct);

            _logger.LogInformation("Agent {AgentId} {Action}", agentId, frozen ? "frozen" : "unfrozen");
            return (await GetAgentAsync(workspaceId, agentId, ct))!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>删除工作区中的 Agent 引用（硬删除文件），Agent 实例数据仍保留在 data/agents/ 中以备数据恢复。</summary>
    public async Task DeleteAgentAsync(string workspaceId, string agentId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            if (await LoadInstanceManifestAsync(agentId, ct) is { Lifecycle: "TaskBound" })
                throw new KeyNotFoundException();
            if (_folderDatabase != null)
                await SetMembershipAsync(workspaceId, agentId, null, ct);
            // 删除 workspace ref 文件及其目录
            var wsAgentRoot = _paths.WorkspaceAgentRoot(workspaceId, agentId);
            if (Directory.Exists(wsAgentRoot))
            {
                Directory.Delete(wsAgentRoot, recursive: true);
            }

            _nodes?.Release(workspaceId, agentId);
            _logger.LogInformation("Workspace agent deleted (ref removed): {AgentId} from workspace {WorkspaceId}", agentId, workspaceId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// 惰性确保已启用、未冻结的常驻 Agent 拥有持久化的主会话绑定（用于存量缺失 MainSessionId 的派单自愈）。
    /// 不为 TaskBound 队员、已停用或已冻结 Agent 创建主会话。
    /// </summary>
    internal async Task<string?> EnsureResidentMainSessionAsync(
        string workspaceId,
        string agentId,
        string? actorId,
        CancellationToken ct = default)
    {
        var agent = await FindChatAgentAsync(workspaceId, agentId, ct);
        if (agent is not { IsResident: true } || !agent.Identity.Enabled || agent.Identity.Frozen)
            return null;
        if (!string.IsNullOrWhiteSpace(agent.MainSessionId))
            return agent.MainSessionId;

        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<ISessionRepository>() is null)
            return null;

        var main = await AgentMainSessionResolver.EnsureResidentMainAsync(
            scope.ServiceProvider,
            workspaceId,
            agentId,
            agent.TemplateId,
            actorId,
            knownMainSessionId: null,
            resolveExisting: true,
            ct,
            matchAnyOwnerOnResolve: string.IsNullOrWhiteSpace(actorId));
        var bound = await SetAgentMainSessionAsync(workspaceId, agentId, main.SessionId, ct);
        return bound.MainSessionId;
    }

    /// <summary>将 Agent 实例当前绑定的主会话 ID 持久化到实例 manifest。</summary>
    public async Task<WorkspaceAgentDto> SetAgentMainSessionAsync(
        string workspaceId,
        string agentId,
        string mainSessionId,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var instanceManifest = await LoadInstanceManifestAsync(agentId, ct);
            if (instanceManifest is null)
                throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            if (!Identity(instanceManifest, agentId).IsResident || ScopedSessionKey.IsTaskSession(mainSessionId))
                throw new InvalidOperationException("Task chat cannot be bound as a main session.");
            if (string.Equals(instanceManifest.MainSessionId, mainSessionId, StringComparison.Ordinal))
                return (await GetAgentAsync(workspaceId, agentId, ct))!;

            var updated = instanceManifest with { MainSessionId = mainSessionId };
            await AtomicFileWriter.WriteJsonAsync(
                Path.Combine(_paths.AgentInstanceRoot(agentId), "manifest.json"),
                updated,
                JsonOptions,
                ct);

            _logger.LogInformation(
                "Workspace agent main session bound: workspace={Workspace} agent={AgentId} session={SessionId}",
                workspaceId,
                agentId,
                mainSessionId);

            return (await GetAgentAsync(workspaceId, agentId, ct))!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// 只改 Agent 实例的思考强度（reasoning effort），不动其它任何字段。
    ///
    /// 为什么不复用 <see cref="UpdateAgentAsync"/>：它的请求对象是「整份替换」语义
    /// （IsEnabled 是非空 bool、TemplateId / MemorySearchMode / Capabilities 缺省即覆盖），
    /// 从聊天面板或 /effort 命令调用它会把无关配置一并改掉。这里只碰一个字段。
    ///
    /// 真源是实例 manifest：聊天执行的 AgentRuntimeProfileResolver 只读它
    /// （llm.json 是早期绑定，已不参与主 Agent 路由）。llm.json 仅作管理端兼容镜像，
    /// 存在时一并同步，避免两处显示不一致。
    /// </summary>
    public async Task<WorkspaceAgentDto> UpdateReasoningEffortAsync(
        string workspaceId,
        string agentId,
        string? effort,
        CancellationToken ct = default)
    {
        if (!ReasoningEffortPolicy.TryNormalizeSelection(effort, out var normalized, out var error))
            throw new ArgumentException(error, nameof(effort));

        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var manifest = await LoadInstanceManifestAsync(agentId, ct);
            if (manifest is null)
                throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            var current = string.IsNullOrWhiteSpace(manifest.ReasoningEffort)
                ? null
                : manifest.ReasoningEffort.Trim().ToLowerInvariant();

            if (!string.Equals(current, normalized, StringComparison.Ordinal))
            {
                var updated = manifest with { ReasoningEffort = normalized };
                await AtomicFileWriter.WriteJsonAsync(
                    Path.Combine(_paths.AgentInstanceRoot(agentId), "manifest.json"),
                    updated,
                    JsonOptions,
                    ct);

                _logger.LogInformation(
                    "Agent reasoning effort updated: agent={AgentId} effort={Effort}",
                    agentId,
                    normalized ?? ReasoningEffortPolicy.AutoSelection);
            }

            await SyncMirrorReasoningEffortAsync(agentId, normalized, ct);

            return (await GetAgentAsync(workspaceId, agentId, ct))!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static readonly (string Ext, string ContentType)[] CustomAvatarFormats =
    [
        (".png", "image/png"),
        (".jpg", "image/jpeg"),
        (".webp", "image/webp"),
    ];

    /// <summary>
    /// 使用独立文件名写入图片，切换清单成功后再清理旧文件。
    /// 仅更新 manifest.json 的 AvatarId/AvatarUrl，不触碰其他字段。
    /// </summary>
    public async Task<WorkspaceAgentDto> SaveCustomAvatarAsync(
        string workspaceId,
        string agentId,
        byte[] content,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId is "." or ".." || Path.GetFileName(agentId) != agentId)
            throw new ArgumentException("无效的智能体标识。", nameof(agentId));
        if (content.Length == 0 || content.Length > 2 * 1024 * 1024)
            throw new ArgumentException("头像文件不能为空且大小不能超过 2 MB。", nameof(content));

        var detected = DetectAvatarImageFormat(content);
        if (detected is null)
            throw new InvalidDataException("不支持的图片格式，请上传 PNG、JPG 或 WebP 图片。");

        var (ext, _) = detected.Value;
        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var manifest = await LoadInstanceManifestAsync(agentId, ct);
            if (manifest is null)
                throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            var root = _paths.AgentInstanceRoot(agentId);
            Directory.CreateDirectory(root);
            var version = Guid.NewGuid().ToString("N");
            var targetPath = Path.Combine(root, $"avatar-{version}{ext}");
            var url = CustomAvatarUrl(workspaceId, agentId, version);
            var updated = manifest with { AvatarId = null, AvatarUrl = url };
            try
            {
                await File.WriteAllBytesAsync(targetPath, content, ct);
                await AtomicFileWriter.WriteJsonAsync(Path.Combine(root, "manifest.json"), updated, JsonOptions, ct);
            }
            catch
            {
                RemoveCustomAvatar(root, url);
                throw;
            }
            RemoveCustomAvatar(root, manifest.AvatarUrl);

            _logger.LogInformation("Agent custom avatar saved: workspace={WorkspaceId} agent={AgentId} ext={Ext}",
                workspaceId, agentId, ext);

            return (await GetAgentAsync(workspaceId, agentId, ct))!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static string CustomAvatarUrl(string workspaceId, string agentId, string version)
        => $"/api/workspaces/{Uri.EscapeDataString(workspaceId)}/agents/{Uri.EscapeDataString(agentId)}/avatar?v={version}";

    private void RemoveCustomAvatar(string root, string? url)
    {
        if (url is null || !Guid.TryParseExact(url.Split("?v=").Last(), "N", out var version)) return;
        foreach (var (ext, _) in CustomAvatarFormats)
        {
            try { File.Delete(Path.Combine(root, $"avatar-{version:N}{ext}")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove previous avatar file");
            }
        }
    }

    public async Task<(string FilePath, string ContentType)?> TryResolveCustomAvatarFileAsync(
        string workspaceId, string agentId, string? version, CancellationToken ct)
    {
        if (!Guid.TryParseExact(version, "N", out _)) return null;
        if (string.IsNullOrWhiteSpace(agentId) || agentId is "." or ".." || Path.GetFileName(agentId) != agentId)
            return null;
        if (await LoadWorkspaceRefAsync(workspaceId, agentId, ct) is null)
            return null;
        var manifest = await LoadInstanceManifestAsync(agentId, ct);
        if (manifest?.AvatarUrl != CustomAvatarUrl(workspaceId, agentId, version) || !string.IsNullOrEmpty(manifest.AvatarId))
            return null;
        var root = _paths.AgentInstanceRoot(agentId);
        foreach (var (ext, contentType) in CustomAvatarFormats)
        {
            var path = Path.Combine(root, $"avatar-{version}{ext}");
            if (File.Exists(path))
                return (path, contentType);
        }
        return null;
    }

    public Task<WorkspaceAgentDto> SetPresetAvatarAsync(
        string workspaceId, string agentId, string avatarId, CancellationToken ct = default)
    {
        if (_avatarCatalog.Find(avatarId) is not { IsEnabled: true } avatar)
            throw new ArgumentException("这个头像已不可用，请重新选择。");
        return ReplaceAvatarAsync(workspaceId, agentId, avatar, ct);
    }

    public Task<WorkspaceAgentDto> DeleteCustomAvatarAsync(
        string workspaceId, string agentId, CancellationToken ct = default)
        => ReplaceAvatarAsync(workspaceId, agentId, null, ct);

    // Resolve the URL from the catalog, never from a stale profile or a client-supplied URL.
    private async Task<WorkspaceAgentDto> ReplaceAvatarAsync(
        string workspaceId,
        string agentId,
        AgentAvatarDefinition? avatar,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId is "." or ".." || Path.GetFileName(agentId) != agentId)
            throw new ArgumentException("无效的智能体标识。", nameof(agentId));

        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var manifest = await LoadInstanceManifestAsync(agentId, ct);
            if (manifest is null)
                throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            var root = _paths.AgentInstanceRoot(agentId);
            var updated = manifest with { AvatarId = avatar?.AvatarId, AvatarUrl = null };
            await AtomicFileWriter.WriteJsonAsync(
                Path.Combine(root, "manifest.json"),
                updated,
                JsonOptions,
                ct);

            RemoveCustomAvatar(root, manifest.AvatarUrl);

            return (await GetAgentAsync(workspaceId, agentId, ct))!;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static (string Ext, string ContentType)? DetectAvatarImageFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return (".png", "image/png");

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return (".jpg", "image/jpeg");

        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return (".webp", "image/webp");

        return null;
    }

    /// <summary>
    /// 同步管理端兼容镜像 llm.json 的 Conscious.ReasoningEffort。
    /// 该文件不存在时**不创建**：创建语义属于 CreateAgentAsync，
    /// 这里凭空补一份会把「镜像」变成第二真源。
    /// </summary>
    private async Task SyncMirrorReasoningEffortAsync(
        string agentId,
        string? effort,
        CancellationToken ct)
    {
        var path = _paths.AgentInstanceConfigFile(agentId, "llm.json");
        if (!File.Exists(path))
            return;

        var existing = await AtomicFileWriter.ReadJsonAsync<AgentInstanceLlmConfig>(path, JsonOptions, ct);
        if (existing?.Conscious is null)
            return;

        if (string.Equals(existing.Conscious.ReasoningEffort, effort, StringComparison.Ordinal))
            return;

        var mirrored = existing with
        {
            Conscious = existing.Conscious with { ReasoningEffort = effort },
        };

        await AtomicFileWriter.WriteJsonAsync(path, mirrored, JsonOptions, ct);
    }

    public async Task SetChannelBindingAsync(
        string workspaceId,
        string channelId,
        string? agentId,
        CancellationToken ct = default)
    {
#pragma warning disable CS0618 // One-time removal of legacy manifest.feishu during binding migration.
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        await _writeLock.WaitAsync(ct);
        try
        {
            var agents = await ListAgentsAsync(workspaceId, ct);
            if (!string.IsNullOrWhiteSpace(agentId)
                && agents.All(agent => !string.Equals(
                    agent.AgentId,
                    agentId,
                    StringComparison.Ordinal)))
            {
                throw new KeyNotFoundException(
                    $"Agent '{agentId}' in workspace '{workspaceId}' 不存在");
            }

            foreach (var agent in agents)
            {
                var manifest = await LoadInstanceManifestAsync(agent.AgentId, ct)
                    ?? throw new KeyNotFoundException(
                        $"Agent instance '{agent.AgentId}' 不存在");
                var channelIds = manifest.ChannelIds
                    .Where(id => !string.Equals(id, channelId, StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (string.Equals(agent.AgentId, agentId, StringComparison.Ordinal))
                    channelIds.Add(channelId);

                var clearLegacyFeishu = string.Equals(
                    agent.AgentId,
                    agentId,
                    StringComparison.Ordinal);
                if (manifest.ChannelIds.SequenceEqual(channelIds, StringComparer.Ordinal)
                    && (!clearLegacyFeishu || manifest.Feishu is null))
                    continue;

                await AtomicFileWriter.WriteJsonAsync(
                    Path.Combine(_paths.AgentInstanceRoot(agent.AgentId), "manifest.json"),
                    clearLegacyFeishu
                        ? manifest with { ChannelIds = channelIds, Feishu = null }
                        : manifest with { ChannelIds = channelIds },
                    JsonOptions,
                    ct);
            }

            _logger.LogInformation(
                "Workspace channel binding updated: workspace={WorkspaceId} channel={ChannelId} agent={AgentId}",
                workspaceId,
                channelId,
                agentId ?? "<unbound>");
        }
        finally
        {
            _writeLock.Release();
        }
#pragma warning restore CS0618
    }

    // ─── 内部方法 ─────────────────────────────────────────

    private async Task EnsureDefaultMemoryLibraryAsync(
        string workspaceId,
        string agentInstanceId,
        CancellationToken ct)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var memoryAdmin = scope.ServiceProvider.GetRequiredService<IMemoryLibraryAdminService>();
        await memoryAdmin.EnsureDefaultLibraryAsync(workspaceId, agentInstanceId, ct);
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up workspace agent directory after create failure: {Path}", path);
        }
    }

    private async Task<AgentInstanceManifest> LoadRequiredInstanceManifestAsync(
        string agentInstanceId,
        CancellationToken ct)
    {
        var manifest = await LoadInstanceManifestAsync(agentInstanceId, ct);
        return manifest ?? throw new FileNotFoundException(
            $"Agent instance '{agentInstanceId}' does not have a manifest.json.");
    }

    private string ResolveAgentInstanceRoot(string agentInstanceId)
    {
        if (string.IsNullOrWhiteSpace(agentInstanceId)
            || !string.Equals(
                Path.GetFileName(agentInstanceId),
                agentInstanceId,
                StringComparison.Ordinal))
        {
            throw new ArgumentException("Agent instance ID is invalid.", nameof(agentInstanceId));
        }

        var agentsRoot = Path.GetFullPath(_paths.AgentInstancesRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var instanceRoot = Path.GetFullPath(_paths.AgentInstanceRoot(agentInstanceId));
        var requiredPrefix = agentsRoot + Path.DirectorySeparatorChar;
        if (!instanceRoot.StartsWith(requiredPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Agent instance path escaped the configured agents root.");

        return instanceRoot;
    }

    private static SelfDocumentDefinition ResolveSelfDocument(string document)
    {
        var normalized = document?.Trim();
        return SelfDocumentDefinitions.FirstOrDefault(definition =>
                   string.Equals(
                       definition.Document,
                       normalized,
                       StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException(
                   $"Unknown Agent state document '{document}'. Valid documents: {string.Join(", ", AgentSelfStateDocuments.All)}.",
                   nameof(document));
    }

    private static void EnsureCanonicalManifestReference(
        AgentInstanceManifest manifest,
        SelfDocumentDefinition definition)
    {
        var reference = definition.GetReference(manifest);
        if (!string.Equals(reference, definition.FileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Agent manifest does not reference canonical file '{definition.FileName}' for document " +
                $"'{definition.Document}'. Run agent_state action=inspect, then action=update to repair it.");
        }
    }

    private static string ComputeSha256(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))
            .ToLowerInvariant();

    internal async Task<string?> WorkspaceForAgentAsync(string agentId, CancellationToken ct)
    {
        if (!SafeKey(agentId)) return null;
        var manifest = await LoadInstanceManifestAsync(agentId, ct);
        if (manifest == null || !SafeKey(manifest.WorkspaceId) ||
            !MatchesWorkspace(manifest, manifest.WorkspaceId, agentId)) return null;
        var reference = await LoadWorkspaceRefAsync(manifest.WorkspaceId, agentId, ct);
        return reference?.AgentInstanceId == agentId && reference.WorkspaceId == manifest.WorkspaceId
            ? manifest.WorkspaceId : null;
    }

    private async Task<AgentInstanceManifest?> LoadInstanceManifestAsync(string agentInstanceId, CancellationToken ct)
    {
        var path = Path.Combine(_paths.AgentInstanceRoot(agentInstanceId), "manifest.json");
        if (!File.Exists(path)) return null;
        return await AtomicFileWriter.ReadJsonAsync<AgentInstanceManifest>(path, JsonOptions, ct);
    }

    private async Task<WorkspaceAgentRef?> LoadWorkspaceRefAsync(string workspaceId, string agentInstanceId, CancellationToken ct)
    {
        var path = _paths.WorkspaceAgentRefFile(workspaceId, agentInstanceId);
        if (!File.Exists(path)) return null;
        return await AtomicFileWriter.ReadJsonAsync<WorkspaceAgentRef>(path, JsonOptions, ct);
    }

    private async Task EnsureNoOtherAuditAgentAsync(
        string workspaceId,
        string? excludingAgentId,
        CancellationToken ct)
    {
        var existing = await FindAuditAgentAsync(workspaceId, excludingAgentId, enabledOnly: false, ct);
        if (existing is not null)
            throw new WorkspaceAuditAgentConflictException(workspaceId, existing.AgentInstanceId);
    }

    private async Task<WorkspaceAgentAuditProfile?> FindAuditAgentAsync(
        string workspaceId,
        string? excludingAgentId,
        bool enabledOnly,
        CancellationToken ct)
    {
        var agentsDir = Path.Combine(_paths.WorkspaceRoot(workspaceId), "agents");
        if (!Directory.Exists(agentsDir))
            return null;

        foreach (var agentDir in Directory.GetDirectories(agentsDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var refPath = Path.Combine(agentDir, "ref.json");
            if (!File.Exists(refPath))
                continue;

            try
            {
                var refData = await AtomicFileWriter.ReadJsonAsync<WorkspaceAgentRef>(refPath, JsonOptions, ct);
                if (refData is null)
                    continue;
                if (string.Equals(refData.AgentInstanceId, excludingAgentId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (enabledOnly && !refData.IsEnabled)
                    continue;

                var instanceManifest = await LoadInstanceManifestAsync(refData.AgentInstanceId, ct);
                if (instanceManifest is null)
                    continue;
                if (!Identity(instanceManifest, refData.AgentInstanceId).IsResident ||
                    (enabledOnly && !instanceManifest.IsEnabled)) continue;

                // 使用实例 manifest 的 Role（创建时嵌入），不再查模板
                if (!string.Equals(instanceManifest.Role, "Audit", StringComparison.OrdinalIgnoreCase))
                    continue;

                return new WorkspaceAgentAuditProfile
                {
                    WorkspaceId = workspaceId,
                    AgentInstanceId = refData.AgentInstanceId,
                    AgentTemplateId = instanceManifest.TemplateId,
                    ProfileId = instanceManifest.DefaultLlmProfiles?.Conscious,
                    ProviderId = instanceManifest.PreferredProviderId,
                    ModelId = instanceManifest.PreferredModelId,
                };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to inspect workspace audit agent from {Dir}", agentDir);
            }
        }

        return null;
    }

    private async Task<bool> IsAuditTemplateAsync(string sourceTemplateId, CancellationToken ct)
    {
        var template = await _templateFileService.GetTemplateAsync(NormalizeTemplateId(sourceTemplateId), ct);
        return string.Equals(template?.Role, "Audit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 返回指定 Agent 实例自己的心跳提示词，并在旧 manifest 缺字段时补齐。
    ///
    /// HeartbeatOrchestrator 只负责调度，不拥有提示词内容；这里作为实例配置服务
    /// 负责把默认种子写入每个 Agent 的 manifest，确保后续每个 Agent 可以独立演进。
    /// </summary>
    public async Task<string> GetAgentHeartbeatPromptAsync(
        string workspaceId,
        string agentId,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var refData = await LoadWorkspaceRefAsync(workspaceId, agentId, ct);
            if (refData is null)
                throw new KeyNotFoundException($"Agent '{agentId}' in workspace '{workspaceId}' 不存在");

            var instanceManifest = await LoadInstanceManifestAsync(agentId, ct);
            if (instanceManifest is null)
                throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");

            var instanceRoot = _paths.AgentInstanceRoot(agentId);
            var existing = await ReadAgentMdContentAsync(instanceRoot, instanceManifest.HeartbeatMdFile, ct);
            if (existing is not null)
                return string.IsNullOrWhiteSpace(existing)
                    ? ResolveDefaultHeartbeatPrompt($"empty:{agentId}")
                    : existing;

            var updated = instanceManifest with { HeartbeatMdFile = "heartbeatPrompt.md" };
            await AtomicFileWriter.WriteJsonAsync(
                Path.Combine(instanceRoot, "manifest.json"),
                updated,
                JsonOptions,
                ct);

            _logger.LogWarning(
                "[Heartbeat] heartbeatPrompt.md missing for agent={AgentId}; seeding from default heartbeat prompt source",
                agentId);

            await WriteAgentMdFileAsync(instanceRoot, "heartbeatPrompt.md", ResolveDefaultHeartbeatPrompt($"seed:{agentId}"), ct);
            var prompt = await ReadAgentMdContentAsync(instanceRoot, "heartbeatPrompt.md", ct);
            return prompt;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<GlobalAgentTemplateDto?> ResolveTemplateAsync(string sourceTemplateId, CancellationToken ct)
        => await _templateFileService.GetTemplateAsync(NormalizeTemplateId(sourceTemplateId), ct);

    /// <summary>
    /// 解析 Agent 头像，优先级：
    /// 1. AgentInstanceManifest.AvatarId
    /// 2. AgentInstanceManifest.AvatarUrl
    /// 3. 默认启用头像
    /// 4. null（前端使用 emoji fallback）
    /// </summary>
    private Task<(string? AvatarId, string? AvatarUrl)> ResolveAgentAvatarAsync(
        AgentInstanceManifest instance,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(instance.AvatarId))
        {
            var avatar = _avatarCatalog.Find(instance.AvatarId);
            if (avatar is not null)
                return Task.FromResult<(string?, string?)>((avatar.AvatarId, avatar.UrlPath));
        }

        if (!string.IsNullOrWhiteSpace(instance.AvatarUrl))
            return Task.FromResult<(string?, string?)>((instance.AvatarId, instance.AvatarUrl));

        var fallback = _avatarCatalog.GetDefault();
        return Task.FromResult<(string?, string?)>((fallback?.AvatarId, fallback?.UrlPath));
    }

    private static string NormalizeTemplateId(string templateId)
    {
        const string globalPrefix = "global:";
        return templateId.StartsWith(globalPrefix, StringComparison.OrdinalIgnoreCase)
            ? templateId[globalPrefix.Length..]
            : templateId;
    }

    private static string? NormalizeSmartRoleModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;

        var normalized = model.Trim();
        var separatorIndex = normalized.IndexOf('/');
        if (separatorIndex <= 0 || separatorIndex == normalized.Length - 1)
            throw new ArgumentException(
                $"Smart role model '{model}' must use the format '{{providerId}}/{{modelId}}'.");

        return normalized;
    }

    /// <summary>从已加载的模板 DTO 解析头像，用于创建时内联解析。</summary>
    private (string? AvatarId, string? AvatarUrl) ResolveAvatarFromTemplate(GlobalAgentTemplateDto? template)
    {
        if (template?.AvatarUrl is not null)
            return (template.AvatarId, template.AvatarUrl);

        var fallback = _avatarCatalog.GetDefault();
        return (fallback?.AvatarId, fallback?.UrlPath);
    }

    private static string ResolveHeartbeatPrompt(string? prompt) =>
        string.IsNullOrWhiteSpace(prompt)
            ? DefaultHeartbeatPrompt
            : prompt.Trim();

    // ── Markdown 文件读写辅助方法 ──

    /// <summary>原样写入 UTF-8 Markdown 并返回文件名。null 不写入；空串清空文档。</summary>
    private static async Task<string?> WriteAgentMdFileAsync(
        string instanceRoot, string fileName, string? content, CancellationToken ct)
    {
        if (content is null)
            return null;

        var path = Path.Combine(instanceRoot, fileName);
        await AtomicFileWriter.WriteAsync(path, content, ct);
        return fileName;
    }

    /// <summary>读取 Agent 实例目录下的 .md 文件内容，文件不存在时返回 null。</summary>
    private static async Task<string?> ReadAgentMdContentAsync(
        string instanceRoot, string? fileName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        var path = Path.Combine(instanceRoot, fileName);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
    }

    private static bool ExecutionOnly(string id) =>
        id is not null && id.Trim().ToLowerInvariant() is not (IAgentManagementGrantChecker.Agents or IAgentManagementGrantChecker.Tasks
            or "manage_agents" or "manage_tasks");

    private static string ToolIdToCapabilityId(string toolId) =>
        $"cap-{toolId.Trim().Replace('_', '-').ToLowerInvariant()}";

    private AgentCapabilitiesConfig ResolveInitialCapabilities(
        bool isCli,
        List<string>? requestedCapabilityIds,
        GlobalAgentTemplateDto? template)
    {
        // A template or a general profile request must never confer management rights.
        requestedCapabilityIds = requestedCapabilityIds?.Where(ExecutionOnly).ToList();
        if (requestedCapabilityIds is not null)
        {
            var derived = TrySummarizeCapabilityFlags(requestedCapabilityIds);
            return new AgentCapabilitiesConfig
            {
                AllowedToolIds = requestedCapabilityIds,
                AllowFileWrite = derived?.AllowFileWrite ?? template?.AllowFileWrite ?? false,
                AllowShellExecution = derived?.AllowShellExecution ?? template?.AllowShellExecution ?? false,
                AllowNetworkAccess = derived?.AllowNetworkAccess ?? template?.AllowNetworkAccess ?? false,
                AllowedToolNames = template?.AllowedToolNames ?? [],
            };
        }

        if (template?.SelectedCapabilityIds is { Count: > 0 } templateCaps)
        {
            return new AgentCapabilitiesConfig
            {
                AllowedToolIds = templateCaps.Where(ExecutionOnly).ToList(),
                AllowFileWrite = template.AllowFileWrite,
                AllowShellExecution = template.AllowShellExecution,
                AllowNetworkAccess = template.AllowNetworkAccess,
                AllowedToolNames = template.AllowedToolNames ?? [],
            };
        }

        if (!isCli && TryResolveDefaultCoreCapabilities() is { } defaults)
        {
            return new AgentCapabilitiesConfig
            {
                AllowedToolIds = defaults.CapabilityIds,
                AllowFileWrite = defaults.AllowFileWrite,
                AllowShellExecution = defaults.AllowShellExecution,
                AllowNetworkAccess = defaults.AllowNetworkAccess,
                AllowedToolNames = template?.AllowedToolNames ?? [],
            };
        }

        return new AgentCapabilitiesConfig
        {
            AllowedToolIds = [],
            AllowFileWrite = template?.AllowFileWrite ?? false,
            AllowShellExecution = template?.AllowShellExecution ?? false,
            AllowNetworkAccess = template?.AllowNetworkAccess ?? false,
            AllowedToolNames = template?.AllowedToolNames ?? [],
        };
    }

    private AgentCapabilitiesConfig ResolveUpdatedCapabilities(
        AgentCapabilitiesConfig existing,
        UpdateWorkspaceAgentRequest req)
    {
        // Keep the live grant even for an administrator saving a stale copy of the profile.
        var ordinaryIds = req.SelectedCapabilityIds?.Where(ExecutionOnly).ToList();
        var derived = ordinaryIds is null ? null : TrySummarizeCapabilityFlags(ordinaryIds);
        return existing with
        {
            AllowFileWrite = req.AllowFileWrite ?? derived?.AllowFileWrite ?? existing.AllowFileWrite,
            AllowShellExecution = req.AllowShellExecution ?? derived?.AllowShellExecution ?? existing.AllowShellExecution,
            AllowNetworkAccess = req.AllowNetworkAccess ?? derived?.AllowNetworkAccess ?? existing.AllowNetworkAccess,
            AllowedToolIds = ordinaryIds is null ? existing.AllowedToolIds
                : [.. ordinaryIds, .. existing.AllowedToolIds.Where(id => !ExecutionOnly(id))],
            AllowedToolNames = req.AllowedToolNames ?? existing.AllowedToolNames,
        };
    }

    private (List<string> CapabilityIds, bool AllowFileWrite, bool AllowShellExecution, bool AllowNetworkAccess)? TryResolveDefaultCoreCapabilities()
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var catalog = scope.ServiceProvider.GetService<IPuddingToolCatalogService>();
        var policy = scope.ServiceProvider.GetService<IToolPermissionPolicyService>();
        if (catalog is null || policy is null) return null;

        var ids = new List<string>();
        var allowWrite = false;
        var allowNetwork = false;
        foreach (var descriptor in catalog.ListTools())
        {
            var decision = policy.Classify(descriptor);
            var id = ToolIdToCapabilityId(descriptor.ToolId);
            if (decision.RequiresShellExecution || !ExecutionOnly(id)) continue;
            ids.Add(id);
            allowWrite |= decision.RequiresFileWrite;
            allowNetwork |= decision.RequiresNetworkAccess;
        }
        return (ids, allowWrite, false, allowNetwork);
    }

    private (bool AllowFileWrite, bool AllowShellExecution, bool AllowNetworkAccess)? TrySummarizeCapabilityFlags(
        IReadOnlyCollection<string> capabilityIds)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var catalog = scope.ServiceProvider.GetService<IPuddingToolCatalogService>();
        var policy = scope.ServiceProvider.GetService<IToolPermissionPolicyService>();
        if (catalog is null || policy is null) return null;

        var selected = new HashSet<string>(capabilityIds, StringComparer.OrdinalIgnoreCase);
        var allowWrite = false;
        var allowShell = false;
        var allowNetwork = false;
        foreach (var descriptor in catalog.ListTools())
        {
            if (!selected.Contains(ToolIdToCapabilityId(descriptor.ToolId))) continue;
            var decision = policy.Classify(descriptor);
            allowWrite |= decision.RequiresFileWrite;
            allowShell |= decision.RequiresShellExecution;
            allowNetwork |= decision.RequiresNetworkAccess;
        }
        return (allowWrite, allowShell, allowNetwork);
    }

    private sealed record SelfDocumentDefinition(
        string Document,
        string FileName,
        Func<AgentInstanceManifest, string?> GetReference,
        Func<AgentInstanceManifest, AgentInstanceManifest> SetReference);

}
