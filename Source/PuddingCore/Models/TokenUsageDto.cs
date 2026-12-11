namespace PuddingCode.Models;

/// <summary>
/// LLM token usage reported by OpenAI-compatible providers.
/// Prompt/completion/total values come from the provider's usage payload;
/// context window is optional metadata filled by upper layers when known.
/// </summary>
public sealed record TokenUsageDto
{
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    /// <summary>Provider-reported reasoning tokens within completion tokens; null means unavailable.</summary>
    public int? ReasoningTokens { get; init; }
    public int? TotalTokens { get; init; }
    public int? ContextWindowTokens { get; init; }

    /// <summary>Reported total, or both reported components when the provider omits the total.</summary>
    public long? GetReportedTotal() => TotalTokens is >= 0 ? TotalTokens.Value :
        PromptTokens is >= 0 && CompletionTokens is >= 0 ? (long)PromptTokens.Value + CompletionTokens.Value : null;

    /// <summary>DeepSeek/OpenAI 兼容：prompt 缓存命中 tokens 数</summary>
    public int? PromptCacheHitTokens { get; init; }

    /// <summary>DeepSeek/OpenAI 兼容：prompt 缓存未命中 tokens 数</summary>
    public int? PromptCacheMissTokens { get; init; }
}
