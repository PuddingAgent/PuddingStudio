using PuddingCode.Platform;

namespace PuddingCode.Abstractions;

/// <summary>
/// Provider-specific compatibility settings for non-standard OpenAI-compatible APIs.
/// Based on reference implementations: Pi Agent (@earendil-works/pi-ai) and DeepSeek-Reasonix.
/// </summary>
public sealed record ProviderCompatConfig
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

    public static readonly ProviderCompatConfig None = new();
}

/// <summary>
/// 统一 LLM 配置服务 — 所有 LLM 服务商、模型、密钥的唯一数据入口。
/// 
/// 设计原则：
///   · 单一来源：所有 LLM 配置从 data/config/llm.providers.json 读取
///   · 启动时加载一次，运行时不热重载
///   · DB 之前存储的 LLM 配置表（LlmProviderEntity 等）已不再作为配置来源
/// </summary>
public interface ILlmConfigService
{
    IReadOnlyList<LlmProviderInfo> GetEnabledProviders();
    IReadOnlyList<LlmModelInfo> GetAllModels();
    /// <summary>
    /// Resolves one explicitly configured provider/model pair.
    /// This registry never chooses a default model on behalf of an Agent.
    /// </summary>
    LlmConfig? Resolve(string providerId, string modelId);
    LlmProfileInfo? ResolveProfile(string profileId);
    LlmConfig? GetMemoryConfig();
    LlmConfig? GetEmbeddingConfig();
    LlmProfileInfo? GetImageGenerationProfile() => null;
    LlmProviderStrategy? GetProviderStrategy(string providerId);

    /// <summary>
    /// 根据 providerId + modelId 获取模型级别的并发/重试策略。
    /// 模型级配置优先于 Provider 级；模型未单独配置时回退到 Provider 策略。
    /// </summary>
    LlmProviderStrategy? GetModelStrategy(string providerId, string modelId);

    /// <summary>
    /// 从配置对象重新加载内存缓存（热更新）。
    /// </summary>
    void Reload(object config);
}

/// <summary>Provider 信息（用于管理后台展示和 Agent 选择）。</summary>
public sealed record LlmProviderInfo
{
    public string NetworkScope { get; init; } = "public";
    public string ProviderId { get; init; } = "";
    public string Name { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public bool IsEnabled { get; init; }
    public bool HasApiKey { get; init; }
}

/// <summary>Model 信息（用于管理后台展示和 Agent 选择）。</summary>
public sealed record LlmModelInfo
{
    public string ModelId { get; init; } = "";
    public string ProviderId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Protocol { get; init; } = "";
    public int MaxContextTokens { get; init; }
    public int? MaxInputTokens { get; init; }
    public int MaxOutputTokens { get; init; }
    public decimal InputPricePer1MTokens { get; init; }
    public decimal OutputPricePer1MTokens { get; init; }
    public decimal CacheHitPricePer1MTokens { get; init; }
    public IReadOnlyList<LlmPriceWindowInfo> PriceWindows { get; init; } = [];
    public string? PriceWindowProfileVersion { get; init; }
    public string? PriceWindowSourceUrl { get; init; }
    public bool IsDefault { get; init; }
    public bool IsDeprecated { get; init; }
    public bool IsEmbedding { get; init; }
        public int SortOrder { get; init; }
    public List<string> CapabilityTags { get; init; } = [];
    public int? MaxConcurrentRequests { get; init; }
    /// <summary>
    /// 模型级视觉能力合同（V5-T2，可选；来源 = llm.providers.json 模型条目 "vision" 节）。
    /// null = 未配置视觉合同；快照端对 vision 模型回退产品默认策略，对非视觉模型明确不投影。
    /// </summary>
    public PuddingCode.Core.VisionCapabilityContract? VisionContract { get; init; }
}

public sealed record LlmPriceWindowInfo
{
    public string WindowKey { get; init; } = "";
    public string TimeZoneId { get; init; } = "UTC";
    public string StartLocalTime { get; init; } = "";
    public string EndLocalTime { get; init; } = "";
    public IReadOnlyList<string> DaysOfWeek { get; init; } = [];
    public bool IsOffPeak { get; init; } = true;
    public DateTimeOffset? EffectiveAtUtc { get; init; }
    public DateTimeOffset? ExpiresAtUtc { get; init; }
}

/// <summary>显式 LLM profile 解析结果。</summary>
public sealed record LlmProfileInfo
{
    public string? ProfileId { get; init; }
    public required string ProviderId { get; init; }
    public required string ModelId { get; init; }
    public required LlmConfig Config { get; init; }
}

/// <summary>
/// LLM Provider 超时/重试/熔断策略配置。
/// 所有字段均可为 null，null 时使用内置默认值。
/// </summary>
public sealed record LlmProviderStrategy
{
    public static readonly LlmProviderStrategy Default = new();

    public int? RequestTimeoutSeconds { get; init; }
    public int? StreamTimeoutSeconds { get; init; }
    /// <summary>等待 HTTP 响应头超时秒数（默认 30s，分层早于首块超时）。</summary>
    public int? ResponseHeadersTimeoutSeconds { get; init; }
    public int? MaxRetries { get; init; }
    public int? RetryDelaySeconds { get; init; }
    /// <summary>指数退避最大等待秒数上限（默认 16s）。</summary>
    public int? MaxRetryDelaySeconds { get; init; }
    public int? CircuitBreakerFailureThreshold { get; init; }
    public int? CircuitBreakerRecoverySeconds { get; init; }
    public int? MaxConcurrentRequests { get; init; }
    public long? TokensPerMinute { get; init; }
    public int? RequestsPerMinute { get; init; }

    /// <summary>Provider-specific compatibility settings. Null = use defaults.</summary>
    public ProviderCompatConfig? Compat { get; init; }

    public int EffectiveRequestTimeoutSeconds => RequestTimeoutSeconds ?? 240;
    public int EffectiveMaxConcurrentRequests => MaxConcurrentRequests ?? 50;
    public int EffectiveStreamTimeoutSeconds => StreamTimeoutSeconds ?? 300;
    public int EffectiveResponseHeadersTimeoutSeconds => ResponseHeadersTimeoutSeconds is > 0 ? ResponseHeadersTimeoutSeconds.Value : 30;
    public int EffectiveMaxRetries => MaxRetries ?? 2;
    public int EffectiveRetryDelaySeconds => RetryDelaySeconds ?? 1;
    public int EffectiveMaxRetryDelaySeconds => MaxRetryDelaySeconds is >= 0 ? MaxRetryDelaySeconds.Value : 16;
    public int EffectiveCircuitBreakerFailureThreshold => CircuitBreakerFailureThreshold ?? 5;
    public int EffectiveCircuitBreakerRecoverySeconds => CircuitBreakerRecoverySeconds ?? 60;
}
