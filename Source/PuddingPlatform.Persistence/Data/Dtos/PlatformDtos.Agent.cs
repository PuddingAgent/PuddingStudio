namespace PuddingPlatform.Data.Dtos;

// ════════════════════════════════════════════════════════════════
// Agent DTOs — Agent 模板、实例、能力、Skill、Avatar。
// ════════════════════════════════════════════════════════════════

// ── Agent Avatar 头像 ──────────────────────────────────────────

public record AgentAvatarDto(
    string AvatarId,
    string Name,
    string Url,
    string? Personality,
    string? HairColor,
    string? Expression,
    List<string> VisualTraits,
    string? RecommendedUse,
    bool IsBuiltIn,
    bool IsEnabled,
    int SortOrder,
    bool IsDefault
);

// ── Global Agent Template 全局模板 ─────────────────────────────

/// <summary>Capability 能力项 DTO。</summary>
public record CapabilityDto(
    int Id,
    string CapabilityId,
    string Name,
    string? Description,
    string ToolName,
    string? ToolDescription,
    string? ToolParametersJson,
    bool RequiresShellExecution,
    bool RequiresFileWrite,
    bool RequiresNetworkAccess,
    bool IsEnabled,
    int SortOrder,
    string SourceKind,
    string? SourceId,
    string RuntimeStatus,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
);

public record UpsertCapabilityRequest(
    string CapabilityId,
    string Name,
    string? Description,
    string ToolName,
    string? ToolDescription,
    string? ToolParametersJson,
    bool RequiresShellExecution,
    bool RequiresFileWrite,
    bool RequiresNetworkAccess,
    bool IsEnabled,
    int SortOrder
);

// ── Skill Package 技能包 ───────────────────────────────────────

public record SkillPackageDto(
    int Id,
    string SkillPackageId,
    string Name,
    string? Description,
    string Version,
    string FileName,
    long FileSizeBytes,
    bool IsEnabled,
    int SortOrder,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
);

public record UpdateSkillPackageRequest(
    string Name,
    string? Description,
    bool IsEnabled,
    int SortOrder
);

/// <summary>全局 Agent 模板完整配置。</summary>
public record GlobalAgentTemplateDto(
    int Id,
    string TemplateId,
    string Name,
    string? Description,
    string Role,
    string? SystemPrompt,
    string? UserPromptTemplate,
    string? PreferredProviderId,
    string? PreferredModelId,
    int MaxContextTokens,
    string? ContainerImage,
    List<string> SelectedCapabilityIds,
    List<string> SelectedSkillPackageIds,
    bool IsBuiltIn,
    bool IsEnabled,
    int SortOrder,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? PersonaPrompt = null,
    string? ToolsDescription = null,
    string? BootstrapTemplate = null,
    string? AvatarEmoji = null,
    string? AvatarId = null,
    string? AvatarUrl = null,
    string? AvatarName = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? EmbeddingProviderId = null,
    string? EmbeddingModelId = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null,
    int MaxRounds = 200,
    int MaxElapsedSeconds = 86400,
    int MaxToolCallsTotal = 100,
    string? ConsciousProfileId = null,
    string? SubconsciousProfileId = null,
    string? AgentsPrompt = null,
    string? MemoryPrompt = null,
    bool AllowFileWrite = false,
    bool AllowShellExecution = false,
    bool AllowNetworkAccess = false,
    List<string>? AllowedToolNames = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    PuddingCode.Platform.RuntimeProfile? Runtime = null
);

public record UpsertGlobalAgentTemplateRequest(
    string TemplateId,
    string Name,
    string? Description,
    string Role,
    string? SystemPrompt,
    string? UserPromptTemplate,
    string? PreferredProviderId,
    string? PreferredModelId,
    int MaxContextTokens,
    string? ContainerImage,
    List<string>? SelectedCapabilityIds,
    List<string>? SelectedSkillPackageIds,
    bool IsEnabled,
    int SortOrder,
    string? PersonaPrompt = null,
    string? ToolsDescription = null,
    string? BootstrapTemplate = null,
    string? AvatarEmoji = null,
    string? AvatarId = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? EmbeddingProviderId = null,
    string? EmbeddingModelId = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null,
    int? MaxRounds = null,
    int? MaxElapsedSeconds = null,
    int? MaxToolCallsTotal = null,
    string? ConsciousProfileId = null,
    string? SubconsciousProfileId = null,
    string? AgentsPrompt = null,
    string? MemoryPrompt = null
);

// ── Workspace Agent Template 工作区级模板 ──────────────────────

public record WorkspaceAgentTemplateDto(
    int Id,
    string WorkspaceId,
    string TemplateId,
    string Name,
    string? Description,
    string Role,
    string? SystemPrompt,
    string? UserPromptTemplate,
    string? PreferredProviderId,
    string? PreferredModelId,
    int MaxContextTokens,
    string? ContainerImage,
    string? BaseGlobalTemplateId,
    List<string> SelectedCapabilityIds,
    bool IsEnabled,
    int SortOrder,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? PersonaPrompt = null,
    string? ToolsDescription = null,
    string? BootstrapTemplate = null,
    string? AvatarEmoji = null,
    string? AvatarId = null,
    string? AvatarUrl = null,
    string? AvatarName = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null
);

public record UpsertWorkspaceAgentTemplateRequest(
    string WorkspaceId,
    string TemplateId,
    string Name,
    string? Description,
    string Role,
    string? SystemPrompt,
    string? UserPromptTemplate,
    string? PreferredProviderId,
    string? PreferredModelId,
    int MaxContextTokens,
    string? ContainerImage,
    string? BaseGlobalTemplateId,
    List<string>? SelectedCapabilityIds,
    bool IsEnabled,
    int SortOrder,
    string? PersonaPrompt = null,
    string? ToolsDescription = null,
    string? BootstrapTemplate = null,
    string? AvatarEmoji = null,
    string? AvatarId = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null
);

// ── WorkspaceAgent 工作区 Agent 实例 ───────────────────────────

/// <summary>单个 CLI 额度窗口项（如周限额 / 5 小时限额）。</summary>
public record CliQuotaLimitDto(
    string Window,
    string WindowKind,
    int? RemainingPercent,
    bool IsDisabled,
    DateTimeOffset? ResetAtUtc
);

/// <summary>单个模型组的 CLI 额度聚合（如 Gemini Models / Claude and GPT models）。</summary>
public record CliQuotaGroupDto(
    string GroupName,
    List<CliQuotaLimitDto> Limits
);

/// <summary>CLI 额度查询响应 DTO。</summary>
public record CliQuotaDto(
    string Tool,
    string Driver,
    bool IsAvailable,
    List<CliQuotaGroupDto> Groups,
    DateTimeOffset QueriedAtUtc,
    DateTimeOffset? CacheExpiresAtUtc,
    bool FromCache,
    string? Error,
    string? ErrorCode
);

/// <summary>
/// 挂在 Agent 列表项上的非阻塞额度/余额摘要（只读缓存，不触发慢查询）。
/// </summary>
public record AgentQuotaSummaryDto(
    string Kind,
    string Source,
    bool IsAvailable,
    DateTimeOffset? QueriedAtUtc = null,
    List<CliQuotaGroupDto>? Groups = null,
    decimal? Balance = null,
    string? Currency = null,
    string? Error = null
);

/// <summary>工作区 Agent 实例列表项。</summary>
public sealed record AgentToolCalling(string Mode, PuddingCode.Runtime.AgentCodeAccess? Workspace = null,
    bool Managed = false);

public record WorkspaceAgentDto(
    string AgentId,
    string Name,
    string? Description,
    string? DisplayName,
    string? AvatarId,
    string? AvatarUrl,
    string? SourceTemplateId,
    string? MainSessionId,
    string? SystemPromptOverride,
    string? PreferredProviderId,
    string? PreferredModelId,
    bool IsEnabled,
    bool IsFrozen,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? HeartbeatPrompt = null,
    // ── 嵌入的模板配置（Phase 4: 供 AgentRuntimeProfileResolver 使用）──
    string? Role = null,
    string? SystemPrompt = null,
    string? UserPromptTemplate = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null,
    int MaxRounds = 200,
    int MaxElapsedSeconds = 86400,
    int MaxToolCallsTotal = 100,
    string? ContainerImage = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? EmbeddingProviderId = null,
    string? EmbeddingModelId = null,
    bool AllowFileWrite = false,
    bool AllowShellExecution = false,
    bool AllowNetworkAccess = false,
    List<string>? SelectedCapabilityIds = null,
    List<string>? SkillPackageIds = null,
    List<string>? AllowedToolNames = null,
    // ── Smart 工具模型配置（子代理角色→模型）──
    string? ExplorerModel = null,
    string? ResearcherModel = null,
    string? PlannerModel = null,
    string? ReviewerModel = null,
    string? DeveloperModel = null,
    string? DeployerModel = null,
    string? TesterModel = null,
    // ── Markdown 文件内容（仅在 GetAgentAsync 中填充）──
    string? SoulMdContent = null,
    string? AgentsMdContent = null,
    string? ToolsMdContent = null,
    string? BootstrapMdContent = null,
    string? MemoryMdContent = null,
    List<string>? ChannelIds = null,
    string? CliInstallationId = null,
    string? CliDriver = null,
    string? CliModelId = null,
    bool? CliAllowDelegationReadOnly = null,
    AgentToolCalling? ToolCalling = null,
    bool? CliAllowDelegationNativeTools = null,
    AgentQuotaSummaryDto? Quota = null,
    string? CliTaskExecutionMode = null
)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeBinding { get; init; }
    public string? FolderId { get; init; }
    public bool SupportsImageInput { get; init; }
    public string Lifecycle { get; init; } = "Resident";
    public string? BoundTaskId { get; init; }
    public DateTimeOffset? ReclaimedAtUtc { get; init; }

    internal PuddingChatScope.ChatAgent ChatIdentity() =>
        new(AgentId, Lifecycle, BoundTaskId, ReclaimedAtUtc, IsEnabled, IsFrozen);

    // Installation IDs are scoped to the manifest's actor. Keep that lookup key off the wire.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? CliActorId { get; init; }
}

public record CreateWorkspaceAgentRequest(
    string Name,
    string? Description,
    string? DisplayName,
    string? AvatarId,
    string? AvatarUrl,
    string? SourceTemplateId,
    string? SystemPromptOverride,
    string? PreferredProviderId,
    string? PreferredModelId,
    string? HeartbeatPrompt = null,
    bool IsEnabled = true,
    string? Role = null,
    string? SystemPrompt = null,
    string? UserPromptTemplate = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null,
    int? MaxRounds = null,
    int? MaxElapsedSeconds = null,
    int? MaxToolCallsTotal = null,
    string? ContainerImage = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? EmbeddingProviderId = null,
    string? EmbeddingModelId = null,
    List<string>? SelectedCapabilityIds = null,
    List<string>? SkillPackageIds = null,
    string? SoulMdContent = null,
    string? AgentsMdContent = null,
    string? ToolsMdContent = null,
    string? BootstrapMdContent = null,
    string? MemoryMdContent = null,
    // ── Smart 工具模型配置 ──
    string? ExplorerModel = null,
    string? ResearcherModel = null,
    string? PlannerModel = null,
    string? ReviewerModel = null,
    string? DeveloperModel = null,
    string? DeployerModel = null,
    string? TesterModel = null,
    string? CliInstallationId = null,
    string? LocalCliDriver = null,
    string? CliModelId = null,
    string? WebChatTrustMode = null,
    bool? CliAllowDelegationReadOnly = null,
    bool? CliAllowDelegationNativeTools = null,
    string? CliTaskExecutionMode = null,
    string? NodeBinding = null
);

public record UpdateWorkspaceAgentRequest(
    string Name,
    string? Description,
    string? DisplayName,
    string? AvatarId,
    string? AvatarUrl,
    string? SourceTemplateId,
    string? SystemPromptOverride,
    string? PreferredProviderId,
    string? PreferredModelId,
    bool? IsEnabled = null,
    string? HeartbeatPrompt = null,
    // ── Agent 自身配置（可独立覆盖模板默认）──
    string? Role = null,
    string? SystemPrompt = null,
    string? UserPromptTemplate = null,
    string? MemorySearchMode = null,
    string? ReasoningEffort = null,
    int? MaxRounds = null,
    int? MaxElapsedSeconds = null,
    int? MaxToolCallsTotal = null,
    string? ContainerImage = null,
    string? MemoryLlmProviderId = null,
    string? MemoryLlmModelId = null,
    string? EmbeddingProviderId = null,
    string? EmbeddingModelId = null,
    bool? AllowFileWrite = null,
    bool? AllowShellExecution = null,
    bool? AllowNetworkAccess = null,
    List<string>? SelectedCapabilityIds = null,
    List<string>? SkillPackageIds = null,
    List<string>? AllowedToolNames = null,
    // ── Smart 工具模型配置（子代理角色→模型）──
    string? ExplorerModel = null,
    string? ResearcherModel = null,
    string? PlannerModel = null,
    string? ReviewerModel = null,
    string? DeveloperModel = null,
    string? DeployerModel = null,
    string? TesterModel = null,
    // ── Markdown 文件内容（不传则保留原文件）──
    string? SoulMdContent = null,
    string? AgentsMdContent = null,
    string? ToolsMdContent = null,
    string? BootstrapMdContent = null,
    string? MemoryMdContent = null,
    // Omitted keeps the selection. An empty string restores the native tool's default.
    string? CliModelId = null,
    bool? CliAllowDelegationReadOnly = null,
    AgentToolCalling? ToolCalling = null,
    bool? CliAllowDelegationNativeTools = null,
    string? CliTaskExecutionMode = null
);
