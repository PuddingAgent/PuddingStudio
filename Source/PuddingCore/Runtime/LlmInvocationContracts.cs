using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;

namespace PuddingCode.Runtime;

/// <summary>
/// LLM 调用 Profile — 将 provider/profile/model 严格分离。
/// 禁止把 ProfileId 和 ModelId 混用。
/// </summary>
public sealed record LlmInvocationProfile
{
    /// <summary>LLM 服务商标识（如 openai / deepseek / local）。</summary>
    public required string ProviderId { get; init; }
    /// <summary>Provider 内 profile 名（如 conscious.default / subconscious.default）。</summary>
    public required string ProfileId { get; init; }
    /// <summary>具体模型 ID（如 gpt-4o / deepseek-chat）。</summary>
    public required string ModelId { get; init; }
    /// <summary>LLM 角色：conscious / subconscious。</summary>
    public string Role { get; init; } = "conscious";
}

/// <summary>返回显式配置的辅助角色备选档位，不跨边界传递密钥。无可用建议时保留原路由。</summary>
public interface IFastLlmProfileSelector
{
    LlmInvocationProfile? SelectFastProfile(string role, string? providerId, string modelId);
}

/// <summary>LLM 调用请求。</summary>
public sealed record LlmInvocationRequest
{
    /// <summary>
    /// Stable identity for this logical provider invocation. Retries inside the
    /// invocation service retain the same identity, allowing usage facts to be idempotent.
    /// </summary>
    public string InvocationId { get; init; } = Guid.NewGuid().ToString("N");
    /// <summary>本次请求已冻结的原始 token 估算，仅用于诊断，不发送给 provider。</summary>
    public int? LocalEstimatedTokens { get; init; }
    public required string WorkspaceId { get; init; }
    public required string SessionId { get; init; }
    public required string AgentInstanceId { get; init; }
    public required string AgentTemplateId { get; init; }
    /// <summary>LLM 调用 Profile（provider/profile/model/role 完整建模）。</summary>
    public required LlmInvocationProfile Profile { get; init; }
    /// <summary>
    /// Non-model-visible billing/diagnostic purpose (agent / approval / compaction).
    /// It must never be inferred from SessionId or injected into prompt text.
    /// </summary>
    public string Purpose { get; init; } = "agent";
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public IReadOnlyList<LlmToolDefinition> Tools { get; init; } = Array.Empty<LlmToolDefinition>();
    public RuntimeTraceContext? Trace { get; init; }
    /// <summary>Prefix 缓存诊断快照；用于归因缓存命中率变化，不包含 raw prompt。</summary>
    public PromptPrefixSnapshot? PrefixSnapshot { get; init; }
    /// <summary>
    /// Optional call-site override for infrastructure adapters.
    /// Used when a semantic caller, such as subconscious memory processing,
    /// needs to preserve a legacy per-call model override while still routing
    /// through the shared LLM invocation facade.
    /// </summary>
    public LlmConfig? ConfigOverride { get; init; }
    /// <summary>
    /// PA-01 P2: optional host-bound budget attempt identity. When present, the invocation facade gates the provider
    /// call through IModelAttemptBudgetPort before dispatch and settles/marks unknown afterwards.
    /// </summary>
    public LlmAttemptBudget? BudgetAttempt { get; init; }
}

/// <summary>LLM 调用结果。</summary>

/// <summary>Host-bound model attempt budget identity (no secrets or provider objects).</summary>
public sealed record LlmAttemptBudget(string AccountId, IReadOnlyList<string> Ancestors, string RootKind, string RootId,
    string WorkspaceId, string AgentId, string SessionId, string AttemptId, string ModelRevision, string PriceVersion,
    long MaxInputTokens, long MaxOutputTokens, string CostUnit)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(AccountId) && AccountId.Length <= 128
        && Ancestors is not null && !string.IsNullOrWhiteSpace(RootKind)
        && !string.IsNullOrWhiteSpace(RootId) && RootId.Length <= 128
        && !string.IsNullOrWhiteSpace(WorkspaceId) && WorkspaceId.Length <= 128
        && !string.IsNullOrWhiteSpace(AgentId) && AgentId.Length <= 128
        && !string.IsNullOrWhiteSpace(SessionId) && SessionId.Length <= 128
        && !string.IsNullOrWhiteSpace(AttemptId) && AttemptId.Length <= 128
        && !string.IsNullOrWhiteSpace(ModelRevision) && ModelRevision.Length <= 128
        && !string.IsNullOrWhiteSpace(PriceVersion) && PriceVersion.Length <= 128
        && MaxInputTokens >= 0 && MaxOutputTokens >= 0
        && !string.IsNullOrWhiteSpace(CostUnit) && CostUnit.Length <= 32;
}
public sealed record LlmInvocationResult
{
    public required bool Success { get; init; }
    public string? ReplyText { get; init; }
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = Array.Empty<ToolCall>();
    public string? ReasoningContent { get; init; }
    public TokenUsageDto? Usage { get; init; }
    public LlmContinuationState? ContinuationState { get; init; }
    public string? FinishReason { get; init; }
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public PromptPrefixSnapshot? PrefixSnapshot { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public bool IsVisionError { get; init; }
}

/// <summary>LLM 调用服务，隔离执行引擎与 provider 协议细节。</summary>
public interface ILlmInvocationService
{
    Task<LlmInvocationResult> InvokeAsync(LlmInvocationRequest request, CancellationToken ct = default);
    IAsyncEnumerable<StreamDelta> InvokeStreamAsync(LlmInvocationRequest request, CancellationToken ct = default);
}

/// <summary>LLM Profile 解析结果 — provider/profile/model/role 完整记录。</summary>
public sealed record ResolvedLlmInvocationProfile
{
    public required string ProviderId { get; init; }
    public required string ProfileId { get; init; }
    public required string ModelId { get; init; }
    public required string Role { get; init; }
    public required LlmConfig Config { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>LLM Profile 解析器 — 将 provider/profile/model/role 解析为可调用的 LlmConfig。</summary>
public interface ILlmProfileResolver
{
    Task<ResolvedLlmInvocationProfile> ResolveAsync(
        string workspaceId,
        string agentInstanceId,
        LlmInvocationProfile profile,
        CancellationToken ct = default);
}
