using System.Text.Json.Serialization;

namespace PuddingCode.Configuration;

/// <summary>
/// Provider compatibility settings for non-standard OpenAI-compatible APIs.
/// Stored in llm.providers.json under "compat" on a provider entry.
/// </summary>
public sealed record PuddingProviderCompatConfig
{
    /// <summary>Override the max tokens field name (e.g., "max_tokens" for Kimi K3). Default: "max_completion_tokens".</summary>
    public string MaxTokensField { get; init; } = "max_completion_tokens";

    /// <summary>Message content must be a plain string, not an array of content parts.</summary>
    public bool RequiresStringContent { get; init; }

    /// <summary>Use top-level "reasoning_effort" instead of nested "thinking" object.</summary>
    public bool UseReasoningEffort { get; init; }

    /// <summary>Default reasoning effort when UseReasoningEffort=true (K3: "max").</summary>
    public string? DefaultReasoningEffort { get; init; }

    /// <summary>Streaming responses include usage statistics. Default: true.</summary>
    public bool SupportsUsageInStreaming { get; init; } = true;

    /// <summary>Require reasoning_content field in assistant messages with tool_calls.</summary>
    public bool RequiresReasoningContentInToolMessages { get; init; }
}

/// <summary>
/// 结构化配置加载结果 — 包含成功标志、配置数据、验证错误列表。
/// 验证错误不抛异常，由调用方决定如何处理。
/// </summary>
public sealed record ConfigLoadResult<T>
{
    public bool Success { get; init; }
    public T? Config { get; init; }
    public List<string> Errors { get; init; } = [];

    public static ConfigLoadResult<T> Ok(T config) => new() { Success = true, Config = config };

    public static ConfigLoadResult<T> Fail(List<string> errors) => new() { Success = false, Errors = errors };

    public static ConfigLoadResult<T> Fail(string error) => new() { Success = false, Errors = [error] };
}

public sealed record PuddingSystemConfig
{
    public string Environment { get; init; } = "production";
    public PuddingHttpConfig Http { get; init; } = new();
    public PuddingLoggingConfig Logging { get; init; } = new();
    public PuddingRuntimeConfig Runtime { get; init; } = new();
    public PuddingPathConfig Paths { get; init; } = new();
    public PuddingDesktopConfig Desktop { get; init; } = new();

    /// <summary>
    /// ADR-075 外部任务看板 API 策略。默认关闭；Secret 永不进入此配置。
    /// 缺失节 = 全默认值（Enabled=false）；显式越界值在启动期报配置错误，不静默回默认。
    /// </summary>
    public PuddingExternalTaskApiConfig? ExternalTaskApi { get; init; }

    /// <summary>
    /// ADR-076 存储管理策略（config/system.json → storageManagement）。
    /// 全部字段可空：缺失 = 代码安全默认值；非法值使自动作业 fail closed 并在页面报警。
    /// </summary>
    public PuddingStorageManagementConfig? StorageManagement { get; init; }
}

/// <summary>ADR-076 存储管理策略根（system.json → storageManagement）。</summary>
public sealed record PuddingStorageManagementConfig
{
    /// <summary>乐观并发 revision；API 修改必须携带 expectedRevision。</summary>
    public int? PolicyRevision { get; init; }
    public PuddingStorageAutomaticCleanupConfig? AutomaticCleanup { get; init; }
    /// <summary>调度器持久状态：上次自动清理完成时间（判断是否到期）。</summary>
    public DateTimeOffset? LastCompletedAtUtc { get; init; }
}

public sealed record PuddingStorageAutomaticCleanupConfig
{
    public bool? Enabled { get; init; }
    public int? RunIntervalHours { get; init; }
    public int? StartupDelaySeconds { get; init; }
    public Dictionary<string, PuddingStorageTargetPolicy>? Targets { get; init; }
}

/// <summary>单语义类型策略。缺失 = 目录默认；0 不是合法保留期，禁用用 Enabled=false。</summary>
public sealed record PuddingStorageTargetPolicy
{
    public bool? Enabled { get; init; }
    public int? RetentionDays { get; init; }
}

/// <summary>ADR-075 External Task API 运行策略（config/system.json → externalTaskApi）。</summary>
public sealed record PuddingExternalTaskApiConfig
{
    public bool Enabled { get; init; }
    public string? PublicBaseUrl { get; init; }
    public bool RequireHttps { get; init; } = true;
    public int DefaultTokenLifetimeDays { get; init; } = 90;
    public int MaxTokenLifetimeDays { get; init; } = 365;
    public int MaxActiveTokensPerOwner { get; init; } = 20;
    public int RequestsPerMinutePerToken { get; init; } = 120;
    public int MutationConcurrencyPerToken { get; init; } = 4;
    public int SseConnectionsPerToken { get; init; } = 3;
    public int IdempotencyRetentionDays { get; init; } = 7;
}

public sealed record PuddingDesktopConfig
{
    public PuddingDesktopCoreConfig Core { get; init; } = new();
    public PuddingDesktopBootstrapConfig Bootstrap { get; init; } = new();
    public PuddingDesktopGuardianConfig Guardian { get; init; } = new();
}

/// <summary>Independent process supervising the packaged Desktop/Core pair.</summary>
public sealed record PuddingDesktopGuardianConfig
{
    public bool Enabled { get; init; } = true;
    public int HttpPort { get; init; } = 8200;
    public string? RepositoryRoot { get; init; }
    public string Configuration { get; init; } = "Debug";
    public int StartupTimeoutSeconds { get; init; } = 120;
    public int StableSeconds { get; init; } = 15;
    public int PollSeconds { get; init; } = 5;
    public int FailureThreshold { get; init; } = 3;
    public int BuildTimeoutSeconds { get; init; } = 600;
}

public sealed record PuddingDesktopCoreConfig
{
    public const int DefaultPort = 8080;

    public bool AutoStart { get; init; } = true;
    public bool AutoRestart { get; init; } = true;
    public int RestartMaxAttempts { get; init; } = 3;
    public int RestartWindowSeconds { get; init; } = 60;
    public int RestartInitialDelaySeconds { get; init; } = 2;
    public int RestartMaxDelaySeconds { get; init; } = 30;
    /// <summary>Fixed IPv4 wildcard listen port used by the Desktop-managed Core.</summary>
    public int Port { get; init; } = DefaultPort;
    public int StartupTimeoutSeconds { get; init; } = 60;
    public int ShutdownTimeoutSeconds { get; init; } = 15;
    public string? ControlToken { get; init; }
}

/// <summary>
/// Desktop guided-bootstrap configuration (system.json → desktop.bootstrap).
/// The Desktop exposes a loopback HTTP control endpoint (default on) plus an
/// opt-in signal-file polling loop. On a valid "rebuild-restart" trigger it
/// stops Core, prepares a Core artifact, deploys it into the actual Core launch
/// directory, optionally writes yolo.signal and restarts Core.
/// All paths are dynamic; nothing is hardcoded at runtime.
/// </summary>
public sealed record PuddingDesktopBootstrapConfig
{
    /// <summary>Master switch for the signal-file polling loop. Defaults to false — polling is opt-in; the HTTP endpoint is the primary trigger.</summary>
    public bool Enabled { get; init; } = false;

    /// <summary>When true (default), starts the loopback-only HTTP control endpoint (POST /desktop/bootstrap/start, GET /desktop/bootstrap/status).</summary>
    public bool HttpEnabled { get; init; } = true;

    /// <summary>Loopback-only HTTP port for the control endpoint. Default 8199, deliberately away from the Core HTTP port (8080). Only 127.0.0.1 is bound — never a LAN interface.</summary>
    public int HttpPort { get; init; } = 8199;

    /// <summary>
    /// Default deployment mode used when a caller omits deploymentMode.
    /// desktop-build: Desktop builds, transactionally deploys and verifies the
    /// Core artifact; prebuilt-artifact: caller supplies a prepared directory;
    /// restart-only: explicitly restart without changing assemblies.
    /// </summary>
    public string DefaultDeploymentMode { get; init; } = "desktop-build";

    /// <summary>Absolute signal file path. When null/empty defaults to &lt;DataRoot&gt;\config\rebuild.signal.</summary>
    public string? SignalPath { get; init; }

    /// <summary>Project to build, relative to the repository root. Default matches dev-up.py backend_build_command.</summary>
    public string BuildProjectRelativePath { get; init; } = "Source/PuddingAgent/PuddingAgent.csproj";

    /// <summary>
    /// Absolute path of the csproj to build. When set, it takes precedence over
    /// BuildProjectRelativePath (absolute path prevents accidental re-routing).
    /// </summary>
    public string? BuildProjectPath { get; init; }

    /// <summary>Extra arguments appended to "dotnet build &lt;project&gt;". Empty by default.</summary>
    public string BuildArguments { get; init; } = "";

    /// <summary>When true, write yolo.signal after a successful build (Core enters YOLO mode on restart).</summary>
    public bool AutoYolo { get; init; } = true;

    /// <summary>Build timeout in seconds. Default 300.</summary>
    public int BuildTimeoutSeconds { get; init; } = 300;
}

public sealed record PuddingHttpConfig
{
    public int Port { get; init; } = 8080;
    public string? PublicBaseUrl { get; init; }
}

public sealed record PuddingLoggingConfig
{
    public string Level { get; init; } = "Information";
    public bool StructuredJson { get; init; }
}

public sealed record PuddingRuntimeConfig
{
    public int MaxAgentRounds { get; init; } = 200;
    public bool EnableRuntimeDiagnostics { get; init; } = true;
    public bool EnableFrontendDebug { get; init; }
    public bool EnableFakeLlm { get; init; }
    public PuddingFuseConfig? Fuse { get; init; }
}

/// <summary>Session-level sliding-window fuse configuration.</summary>
public sealed record PuddingFuseConfig
{
    /// <summary>Maximum errors within the sliding window before fuse triggers (default 10).</summary>
    public int MaxErrorsInWindow { get; init; } = 10;

    /// <summary>Error count at which warnings begin (default 5).</summary>
    public int WarningThreshold { get; init; } = 5;

    /// <summary>Sliding window duration in seconds (default 60).</summary>
    public int WindowSeconds { get; init; } = 60;
}

public sealed record PuddingPathConfig
{
    public string? DataRoot { get; init; }
}

public sealed record PuddingLlmProvidersConfig
{
    public List<PuddingLlmProviderConfig> Providers { get; init; } = [];
    public Dictionary<string, PuddingLlmProfileConfig> Profiles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public PuddingLlmRoleConfig Roles { get; init; } = new();
    public PuddingLlmImageGenerationConfig? ImageGeneration { get; init; }
    public PuddingLlmEmbeddingConfig? Embedding { get; init; }
    public PuddingVoiceProvidersConfig? Voice { get; init; }
}

public sealed record PuddingLlmProviderConfig
{
    public string NetworkScope { get; init; } = "public";
    public string ProviderId { get; init; } = "";
    public string Name { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    [JsonPropertyName("apiKey")]
    public string? ApiKey { get; init; }
    public string? ApiKeyRef { get; init; }
    public bool IsEnabled { get; init; } = true;
    public string? Description { get; init; }
    public List<PuddingLlmModelConfig> Models { get; init; } = [];

    // ── 服务商额度元数据 ────────────────────────────────
    /// <summary>服务商级最大并发请求数（null=使用内置默认值 50）</summary>
    public int? MaxConcurrentRequests { get; init; }
    /// <summary>服务商声明的每分钟 Token 配额（TPM）</summary>
    public long? TokensPerMinute { get; init; }
    /// <summary>服务商声明的每分钟请求配额（RPM）</summary>
    public int? RequestsPerMinute { get; init; }

    // ── 超时策略 ──────────────────────────────────────
    /// <summary>非流式请求超时秒数（默认 240）</summary>
    public int? RequestTimeoutSeconds { get; init; }
    /// <summary>流式请求超时秒数（默认 300）</summary>
    public int? StreamTimeoutSeconds { get; init; }
    /// <summary>等待 HTTP 响应头超时秒数（默认 30）</summary>
    public int? ResponseHeadersTimeoutSeconds { get; init; }

    // ── 重试策略 ──────────────────────────────────────
    /// <summary>最大重试次数（默认 2，仅对瞬态错误）</summary>
    public int? MaxRetries { get; init; }
    /// <summary>重试基础间隔秒数（默认 1）</summary>
    public int? RetryDelaySeconds { get; init; }
    /// <summary>指数退避最大等待秒数上限（默认 16）</summary>
    public int? MaxRetryDelaySeconds { get; init; }

    // ── 熔断策略 ──────────────────────────────────────
    /// <summary>连续失败阈值（默认 5，达到后熔断）</summary>
    public int? CircuitBreakerFailureThreshold { get; init; }
    /// <summary>熔断恢复等待秒数（默认 60）</summary>
    public int? CircuitBreakerRecoverySeconds { get; init; }

    /// <summary>Provider compatibility settings for non-standard APIs (e.g., Kimi K3).</summary>
    public PuddingProviderCompatConfig? Compat { get; init; }
}

public sealed record PuddingLlmModelConfig
{
    public string ModelId { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Wire protocol used by this model. Supported values: openai, responses, anthropic.</summary>
    public string Protocol { get; init; } = "";
    public int? MaxContextTokens { get; init; }
    public int? MaxInputTokens { get; init; }
    public int? MaxOutputTokens { get; init; }
    public List<string> CapabilityTags { get; init; } = [];
    public bool IsDefault { get; init; }
    public bool IsDeprecated { get; init; }
    public int SortOrder { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool IsEmbedding { get; init; }
    public decimal? PricePer1MInputTokens { get; init; }
    public decimal? PricePer1MOutputTokens { get; init; }
    public decimal? PricePer1MCacheHitTokens { get; init; }
    /// <summary>
    /// Versioned provider/model price windows used by automatic task admission.
    /// Empty means the low-price window is unknown and off-peak work fails closed.
    /// </summary>
    public List<PuddingLlmPriceWindowConfig> PriceWindows { get; init; } = [];
    public string? PriceWindowProfileVersion { get; init; }
    public string? PriceWindowSourceUrl { get; init; }
    /// <summary>模型级最大并发请求数（null=继承 Provider 默认 50）</summary>
    public int? MaxConcurrentRequests { get; init; }
    /// <summary>
    /// 模型级视觉能力合同（V5-T2，可选节）。仅当模型具备 vision 标签且非 embedding/图像生成时生效
    /// （快照工厂负责模型类别判定）。存在即必须完整有效（loader fail-fast），不静默容忍半成品合同。
    /// </summary>
    public PuddingVisionCapabilityConfig? Vision { get; init; }
}

/// <summary>
/// 模型级视觉能力合同（V5-T2）：llm.providers.json 模型条目的可选 "vision" 节（文件层 DTO）。
/// 字节口径显式区分：*BytesPerImage / *TotalBytes = 解码后原始字节；*WireBytes = base64 data URI 的 wire 字节。
/// 全部字段可空：null = 沿用产品默认（VisionRequestPolicy.Default）。
/// </summary>
public sealed record PuddingVisionCapabilityConfig
{
    /// <summary>合同版本（必填，如 "deepseek-2026-09-12-1024"），投影为 VisionRequestPolicy.ImageTokenEstimatorVersion。</summary>
    public string? Version { get; init; }
    /// <summary>单请求图片份数上限（产品门槛口径）。</summary>
    public int? MaxImagesPerRequest { get; init; }
    /// <summary>inline 单图「解码后」字节上限。</summary>
    public long? InlineMaxBytesPerImage { get; init; }
    /// <summary>inline 累计「解码后」字节上限。</summary>
    public long? InlineMaxTotalBytes { get; init; }
    /// <summary>inline 累计「wire 字节」（base64 data URI）上限。</summary>
    public long? InlineMaxTotalWireBytes { get; init; }
    /// <summary>Files 单文件「上传原始编码」字节上限。</summary>
    public long? FilesMaxBytesPerImage { get; init; }
    /// <summary>Files 累计「wire 字节」上限。</summary>
    public long? FilesMaxTotalBytes { get; init; }
    /// <summary>单图 token 保守上界（仅记录，不硬校验）。</summary>
    public int? EstimatedTokensPerImageUpperBound { get; init; }
}

/// <summary>
/// A recurring provider/model billing window. Local start is inclusive and end
/// is exclusive; an end earlier than start crosses midnight. DaysOfWeek, when
/// present, apply to the local start date.
/// </summary>
public sealed record PuddingLlmPriceWindowConfig
{
    public string WindowKey { get; init; } = "";
    public string TimeZoneId { get; init; } = "UTC";
    public string StartLocalTime { get; init; } = "";
    public string EndLocalTime { get; init; } = "";
    public List<string> DaysOfWeek { get; init; } = [];
    public bool IsOffPeak { get; init; } = true;
    public DateTimeOffset? EffectiveAtUtc { get; init; }
    public DateTimeOffset? ExpiresAtUtc { get; init; }
}

public sealed record PuddingLlmProfileConfig
{
    public string ProviderId { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string? ReasoningEffort { get; init; }
    public string? ThinkingMode { get; init; }
    public int? MaxContextTokens { get; init; }
    public string? SystemPrompt { get; init; }
    public float? Temperature { get; init; }
}

/// <summary>
/// [Obsolete] LLM 角色→Profile 映射。主 Agent 应直接在自己的 manifest.json
/// 中指定 preferredProviderId/preferredModelId，不再通过全局资源池的 profiles/roles 间接寻址。
/// 保留该类型仅为兼容已有配置文件的反序列化，新配置应整体留空。
/// </summary>
// 保留原因：PuddingLlmProvidersConfig.Roles 属性（非[Obsolete]）仍使用此类型作为属性类型，
// 且测试代码（LlmProfileResolverTests 等）通过此类型构造测试数据。
[Obsolete("Agent should define preferredProviderId/preferredModelId directly in manifest.json. Global roles are no longer required.")]
public sealed record PuddingLlmRoleConfig
{
    public string? Conscious { get; init; }
    public string? Subconscious { get; init; }
}

public sealed record PuddingSecurityConfig
{
    public PuddingJwtConfig Jwt { get; init; } = new();
    public PuddingKeyVaultConfig KeyVault { get; init; } = new();
}

public sealed record PuddingJwtConfig
{
    public string Issuer { get; init; } = "pudding-platform";
    public string Audience { get; init; } = "pudding-admin";

    /// <summary>登录态 JWT 有效期（小时）。缺省 168 = 7 天。</summary>
    public int ExpiryHours { get; init; } = 168;
    public string? Key { get; init; }
}

public sealed record PuddingKeyVaultConfig
{
    public string Mode { get; init; } = "local-file";
    public string? MasterKeyRef { get; init; }
}

public sealed record PuddingConnectorsConfig
{
    public PuddingConnectorConfig Http { get; init; } = new();
    public PuddingConnectorConfig Websocket { get; init; } = new();
    public PuddingConnectorConfig Mqtt { get; init; } = new();
    public PuddingP2pConfig P2p { get; init; } = new();
}

public sealed record PuddingConnectorConfig
{
    public bool Enabled { get; init; } = true;
}

public sealed record PuddingP2pConfig
{
    public bool Enabled { get; init; } = true;
    public int Port { get; init; } = 9527;
}

/// <summary>Embedding 服务全局默认配置。</summary>
public sealed record PuddingLlmEmbeddingConfig
{
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public int? Dimension { get; init; }
}

/// <summary>Default provider/model binding for image generation tools.</summary>
public sealed record PuddingLlmImageGenerationConfig
{
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
}

public sealed record AgentTemplateManifest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PuddingCode.Platform.RuntimeProfile? Runtime { get; init; }
    public string TemplateId { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public string Role { get; init; } = "Service";
    public AgentDefaultLlmProfiles DefaultLlmProfiles { get; init; } = new();
    public string MemorySearchMode { get; init; } = "deep";
    public string? ReasoningEffort { get; init; }
    public string? SystemPrompt { get; init; }
    public string? UserPromptTemplate { get; init; }
    public int MaxContextTokens { get; init; } = 65536;
    public int MaxRounds { get; init; } = 200;
    public int MaxElapsedSeconds { get; init; } = 86400;
    public int MaxToolCallsTotal { get; init; } = 400;
    public string? ContainerImage { get; init; }
    public bool IsBuiltIn { get; init; }
    public bool IsEnabled { get; init; } = true;
    public int SortOrder { get; init; }
    public AgentCapabilitiesConfig Capabilities { get; init; } = new();
    public List<string> SkillPackageIds { get; init; } = [];
    public string? AvatarId { get; init; }
    public string? PreferredProviderId { get; init; }
    public string? PreferredModelId { get; init; }
    public string? MemoryLlmProviderId { get; init; }
    public string? MemoryLlmModelId { get; init; }
    public string? EmbeddingProviderId { get; init; }
    public string? EmbeddingModelId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record AgentDefaultLlmProfiles
{
    public string? Conscious { get; init; }
    public string? Subconscious { get; init; }
}

public sealed record AgentCapabilitiesConfig
{
    public bool AllowTools { get; init; } = true;
    public List<string> AllowedToolIds { get; init; } = [];
    public bool AllowFileWrite { get; init; }
    public bool AllowShellExecution { get; init; }
    public bool AllowNetworkAccess { get; init; }
    public List<string> AllowedToolNames { get; init; } = [];
}

/// <summary>
/// Agent 实例 manifest — 创建时从模板复制全部配置，运行时自包含，不再跨目录引用模板。
/// </summary>
public sealed record AgentInstanceManifest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskCrewProfile? Crew { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lifecycle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoundTaskId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReclaimedAtUtc { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PuddingCode.Platform.RuntimeProfile? Runtime { get; init; }
    /// <summary>Stable operator grant. CLI credentials remain in the vendor's account store.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentCliBinding? CliBinding { get; init; }
    /// <summary>Optional main-chat model for the native tool, independent of inherited API settings.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CliModelId { get; init; }
    /// <summary>Optional opt-in allowing delegated CLI peer turns to use scoped read-only native tools.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CliAllowDelegationReadOnly { get; init; }
    /// <summary>Optional opt-in allowing delegated CLI peer turns to use native tools subject to Core guardrails.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CliAllowDelegationNativeTools { get; init; }
    /// <summary>System assignments only. Null inherits existing grants. Unknown modes fail closed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CliTaskExecutionMode { get; init; }
    /// <summary>Opaque configuration receipts/change journal, owned by the configuration adapter.
    /// All existing manifest writers preserve it through record copies; it contains no model credentials.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? ConfigurationControl { get; init; }

    // ── 实例身份字段 ──
    public string AgentInstanceId { get; init; } = "";
    public string TemplateId { get; init; } = "";
    public string WorkspaceId { get; init; } = "";
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public string? AvatarId { get; init; }
    public string? AvatarUrl { get; init; }
    public string? MainSessionId { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool IsFrozen { get; init; }
    public AgentInstancePaths Paths { get; init; } = new();
    /// <summary>
    /// Workspace channel instance references. Channel credentials and provider
    /// settings live under data/channels and never belong to the Agent manifest.
    /// </summary>
    public List<string> ChannelIds { get; init; } = [];
    /// <summary>
    /// One-time migration source for pre channel-catalog development data.
    /// New writes clear this value after moving the binding to data/channels.
    /// </summary>
    // 保留原因：WorkspaceAgentFileService.cs:1041 在迁移过程中使用 #pragma warning disable CS0618
    // 引用此属性进行一次性清理。
    [Obsolete("Use ChannelIds and ChannelInstanceManifest instead.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentFeishuBotConfig? Feishu { get; init; }

    /// <summary>PA-06 instance-level purpose model policy; null means the instance has no overrides yet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentModelPolicy? ModelPolicy { get; init; }

    // ── 模板配置（创建时嵌入，运行时不再查模板）──
    public string? Role { get; init; }
    public string? SystemPrompt { get; init; }
    public string? UserPromptTemplate { get; init; }
    public string? MemorySearchMode { get; init; }
    public string? ReasoningEffort { get; init; }
    public int MaxRounds { get; init; } = 200;
    public int MaxElapsedSeconds { get; init; } = 86400;
    public int MaxToolCallsTotal { get; init; } = 400;
    public string? ContainerImage { get; init; }
    public AgentDefaultLlmProfiles DefaultLlmProfiles { get; init; } = new();
    public AgentCapabilitiesConfig Capabilities { get; init; } = new();
    public List<string> SkillPackageIds { get; init; } = [];
    public string? PreferredProviderId { get; init; }
    public string? PreferredModelId { get; init; }
    public string? MemoryLlmProviderId { get; init; }
    public string? MemoryLlmModelId { get; init; }
    public string? EmbeddingProviderId { get; init; }
    public string? EmbeddingModelId { get; init; }

    // ── Smart 工具模型配置（子代理角色→模型映射）──
    public string? ExplorerModel { get; init; }
    public string? ResearcherModel { get; init; }
    public string? PlannerModel { get; init; }
    public string? ReviewerModel { get; init; }
    public string? DeveloperModel { get; init; }
    public string? DeployerModel { get; init; }
    public string? TesterModel { get; init; }


    // ── Markdown 文件引用（相对于实例根目录的文件名，如 "SOUL.md"）──
    public string? SoulMdFile { get; init; }
    public string? AgentsMdFile { get; init; }
    public string? ToolsMdFile { get; init; }
    public string? BootstrapMdFile { get; init; }
    public string? MemoryMdFile { get; init; }
    public string? HeartbeatMdFile { get; init; }
}

public sealed record TaskCrewProfile(string RoleTag, string Driver, string[] WriteScopes, string RequestDigest, string? OwnerId)
{
    public string? StageRunId { get; init; }
    public ModelParameters? ModelParameters { get; init; }
}

public sealed record AgentCliBinding(string InstallationId, string ActorId);

/// <summary>
/// Agent 级飞书机器人配置。V1 中飞书是唯一的第三方聊天渠道；
/// 后续渠道扩展不得改变本配置作为 Agent 私有配置的事实。
/// </summary>
public sealed record AgentFeishuBotConfig
{
    public bool Enabled { get; init; }
    public string AppId { get; init; } = "";
    public string AppSecret { get; init; } = "";
    public string? Description { get; init; }
    /// <summary>
    /// Project committed Agent deltas to a CardKit streaming reply. When CardKit
    /// is unavailable, the terminal reply falls back to the normal text delivery.
    /// </summary>
    public bool StreamingRepliesEnabled { get; init; } = true;
    /// <summary>
    /// Allows explicit voice output through Markdown voice fences or send_voice.
    /// Plain successful replies remain text-only.
    /// </summary>
    public bool TtsRepliesEnabled { get; init; }
    public string TtsVoice { get; init; } = "Cherry";
    /// <summary>
    /// Feishu sender open_ids allowed to execute privileged Pudding commands
    /// through this Agent-owned bot. Regular chat is not restricted by this list.
    /// </summary>
    public IReadOnlyList<string> PrivilegedUserOpenIds { get; init; } = [];
}

public sealed record AgentInstancePaths
{
    public string Config { get; init; } = "config";
    public string Workspace { get; init; } = "workspace";
    public string State { get; init; } = "state";
    public string Logs { get; init; } = "logs";
}

public sealed record AgentInstanceLlmConfig
{
    public AgentLlmBinding? Conscious { get; init; }
    public AgentLlmBinding? Subconscious { get; init; }
}

public sealed record AgentLlmBinding
{
    public string? ProfileId { get; init; }
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public string? ReasoningEffort { get; init; }
    public string? ThinkingMode { get; init; }
}

public sealed record WorkspaceAgentRef
{
    public string AgentInstanceId { get; init; } = "";
    public string WorkspaceId { get; init; } = "";
    public string AgentPath { get; init; } = "";
    public bool IsEnabled { get; init; } = true;
}

// ── TTS/ASR 语音服务商配置 ──────────────────────────────────────

/// <summary>语音服务商根配置，存储于 config/voice/providers.json。</summary>
public sealed record PuddingVoiceProvidersConfig
{
    public List<PuddingVoiceProviderConfig> Providers { get; init; } = [];
    public string? DefaultTtsProviderId { get; init; }
    public string? DefaultTtsModelId { get; init; }
    public string? DefaultAsrProviderId { get; init; }
    public string? DefaultAsrModelId { get; init; }
}

public sealed record PuddingVoiceProviderConfig
{
    public string ProviderId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public bool IsEnabled { get; init; } = true;
    public string? Description { get; init; }
    public List<PuddingTtsModelConfig> TtsModels { get; init; } = [];
    public List<PuddingAsrModelConfig> AsrModels { get; init; } = [];
}

public sealed record PuddingTtsModelConfig
{
    public string ModelId { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Path { get; init; }
    public List<string> Voices { get; init; } = [];
    public List<string> AudioFormats { get; init; } = [];
    public List<int> SampleRates { get; init; } = [];
    public bool SupportsStreaming { get; init; }
    public bool SupportsInstructions { get; init; }
    public bool SupportsVoiceCloning { get; init; }
    public bool SupportsVoiceDesign { get; init; }
    public bool IsDeprecated { get; init; }
    public bool IsDefault { get; init; }
    public int SortOrder { get; init; }
}

public sealed record PuddingAsrModelConfig
{
    public string ModelId { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Path { get; init; }
    public List<string> Languages { get; init; } = [];
    public List<int> SampleRates { get; init; } = [];
    public bool SupportsEmotion { get; init; }
    public bool SupportsTimestamps { get; init; }
    public bool SupportsHotWords { get; init; }
    public bool IsDeprecated { get; init; }
    public bool IsDefault { get; init; }
    public int SortOrder { get; init; }
}

// ── TTS 前端请求 ────────────────────────────────────────────────

/// <summary>前端 TTS 合成请求，不暴露提供者密钥。</summary>
public sealed record TtsSynthesizeRequest
{
    public required string Text { get; init; }
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public string? Voice { get; init; }
    public string? Format { get; init; }
    public int SampleRate { get; init; }
    public string? Instructions { get; init; }
}
