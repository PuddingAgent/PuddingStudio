namespace PuddingCode.Platform;

/// <summary>
/// Lightweight workspace projection for repository queries.
/// </summary>
public sealed class WorkspaceRow
{
    public int Id { get; init; }
    public string WorkspaceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? ProjectBasePath { get; init; }
    public bool IsEnabled { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Lightweight chat message row for transcript queries.
/// </summary>
public sealed class ChatMessageRow
{
    public long Id { get; init; }
    public string MessageId { get; init; } = string.Empty;
    public string? TurnId { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public string WorkspaceId { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public string? UsageJson { get; init; }
    public string? ThinkingJson { get; init; }
    public long CreatedAt { get; init; }
    public string? AgentInstanceId { get; init; }
    public string? MetadataJson { get; init; }
    /// <summary>ADR-077：多模态 canonical 信封；null 表示纯文本消息。</summary>
    public string? ContentPartsJson { get; init; }
}

/// <summary>
/// Aggregated token usage stats for a provider/model combination.
/// </summary>
public sealed class TokenUsageMonthlyStats
{
    public string ProviderId { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    public long TotalPromptTokens { get; init; }
    public long TotalCompletionTokens { get; init; }
    public long TotalTokens { get; init; }
    public long TotalCacheHitTokens { get; init; }
    public long TotalCacheMissTokens { get; init; }
    public int RequestCount { get; init; }
    public string Month { get; init; } = string.Empty;
}

/// <summary>
/// Paginated token usage events.
/// </summary>
public sealed class TokenUsageEventRow
{
    public long Id { get; init; }
    public string? WorkspaceId { get; init; }
    public string? SessionId { get; init; }
    public string ProviderId { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    public long PromptTokens { get; init; }
    public long CompletionTokens { get; init; }
    public long TotalTokens { get; init; }
    public long? CacheHitTokens { get; init; }
    public long? CacheMissTokens { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public long OccurredAt { get; init; }
}

public sealed class TokenUsageEventPage
{
    public IReadOnlyList<TokenUsageEventRow> Events { get; init; } = Array.Empty<TokenUsageEventRow>();
    public int TotalCount { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
}

/// <summary>
/// Repository for workspace aggregate.
/// </summary>
public interface IWorkspaceRepository
{
    Task<WorkspaceRow?> FindByIdAsync(string workspaceId, CancellationToken ct = default);
    Task<bool> ExistsAsync(string workspaceId, CancellationToken ct = default);
    Task CreateAsync(string workspaceId, string name, string? description, bool isEnabled, CancellationToken ct = default);
    Task UpdateAsync(int id, string name, string? description, bool isEnabled, CancellationToken ct = default);
}

/// <summary>
/// Repository for chat messages (transcripts).
/// </summary>
public interface IChatMessageRepository
{
    Task<IReadOnlyList<ChatMessageRow>> GetMessagesCursorAsync(
        string sessionId, long? beforeId = null, int limit = 50, CancellationToken ct = default);
    Task<bool> AnyBySessionIdAsync(string sessionId, CancellationToken ct = default);
    /// <summary>ADR-058: Load user message by stable business ID.</summary>
    Task<ChatMessageRow?> GetByMessageIdAsync(string messageId, CancellationToken ct = default);
}

/// <summary>
/// Repository for token usage aggregation queries.
/// </summary>
public interface ITokenUsageStatsRepository
{
    Task<IReadOnlyList<TokenUsageMonthlyStats>> GetMonthlyStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>
/// Repository for raw token usage events.
/// </summary>
public interface ITokenUsageEventRepository
{
    Task<TokenUsageEventPage> GetFilteredAsync(
        string? workspaceId = null,
        string? sessionId = null,
        string? providerId = null,
        string? modelId = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default);

    Task<SessionTokenStats?> GetLatestStatsAsync(string sessionId, CancellationToken ct = default);

    Task<SessionTokenDiagnostics?> GetLatestLayerDiagnosticsAsync(
        string sessionId,
        CancellationToken ct = default);

    Task<SessionTokenDiagnostics?> GetLatestEntropyDiagnosticsAsync(
        string sessionId,
        CancellationToken ct = default);
}

/// <summary>
/// Token statistics for a session.
/// </summary>
public sealed class SessionTokenStats
{
    public long PromptTokens { get; init; }
    public long CompletionTokens { get; init; }
    public long TotalTokens { get; init; }
    public DateTimeOffset OccurredAtUtc { get; init; }
    public long? MostRecentEventId { get; init; }
}

/// <summary>Latest persisted context-layer diagnostics for one session.</summary>
public sealed record SessionTokenDiagnostics
{
    public string? SessionId { get; init; }
    public DateTimeOffset OccurredAtUtc { get; init; }
    public int? MessageTokens { get; init; }
    public int? ToolDefinitionTokens { get; init; }
    public int? SystemMessageTokens { get; init; }
    public int? HistoryMessageTokens { get; init; }
    /// <summary>系统提示词层（不含压缩摘要）；行由新写入路径产生时才非空。</summary>
    public int? SystemPromptTokens { get; init; }
    /// <summary>压缩摘要层（压缩后记忆占用）。</summary>
    public int? CompactionSummaryTokens { get; init; }
    /// <summary>对话消息层。</summary>
    public int? ConversationTokens { get; init; }
    /// <summary>工具结果层。</summary>
    public int? ToolResultTokens { get; init; }
    /// <summary>思维链层（已从角色桶中扣除）。</summary>
    public int? ReasoningTokens { get; init; }
    public long PromptTokens { get; init; }
    public long CompletionTokens { get; init; }
    public double? SystemMessageEntropy { get; init; }
    public double? HistoryMessageEntropy { get; init; }
    public double? ToolDefinitionEntropy { get; init; }
}

/// <summary>
/// Extended chat message methods for compaction decisions.
/// </summary>
public interface ICompactionChatMessageStore
{
    Task<IReadOnlyList<ChatMessageRow>> GetForSessionAfterIdAsync(
        string sessionId,
        long afterId,
        int limit,
        CancellationToken ct = default);
    Task<IReadOnlyList<ChatMessageRow>> GetRecentForSessionAsync(
        string sessionId,
        int limit,
        CancellationToken ct = default);
    Task<int> GetCountForSessionAsync(string sessionId, CancellationToken ct = default);
}


