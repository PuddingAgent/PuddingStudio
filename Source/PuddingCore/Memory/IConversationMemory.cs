using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Entities;

namespace PuddingCode.Abstractions;

public interface IConversationMemoryFactory
{
    Task<IConversationMemory> OpenAsync(CancellationToken ct);
}

public sealed record TranscriptSyncResult(int RowsRead, int Imported, long HighWatermark);

/// <summary>
/// 冻结的候选行**版本期望**：提交时既用于重算比对，也作为事务内条件更新的一部分
/// （正文 hash + 顺序 + 角色），使「读库重算」与「事务内 CAS」两道闸门都拦截过期候选。
/// </summary>
public sealed record FrozenCoverageRow(
    string MessageId,
    long Sequence,
    string Role,
    string ContentHash);

/// <summary>One operation owns one session of work, including transcript import and checkpoint CAS.
/// Implementations must re-read committed rows for the final coverage check.</summary>
public interface IConversationMemory : IAsyncDisposable
{
    Task<TranscriptSyncResult> SynchronizeAsync(ICompactionChatMessageStore messageStore, string sessionId,
        string? fallbackWorkspaceId, string? fallbackAgentId, CancellationToken ct);
    Task<SessionEntity?> FindSessionAsync(string sessionId, CancellationToken ct);
    void AddSession(SessionEntity session);
    Task<int> GetGenerationAsync(string sessionId, CancellationToken ct);
    Task<long?> LastCheckpointAsync(string sessionId, CancellationToken ct);
    Task<List<CompactionCoverageManifestEntity>> CoverageAsync(string sessionId, CancellationToken ct);
    Task<List<MessageEntity>> LoadActiveMessagesAsync(string sessionId, CancellationToken ct, bool refresh = false);
    Task<int> CountActiveMessagesAsync(string sessionId, CancellationToken ct);
    Task<List<string?>> SampleActiveContentAsync(string sessionId, int sampleSize, CancellationToken ct);
    Task<List<MessageEntity>> SupplementalAsync(string sessionId, long firstSequence, int needed, CancellationToken ct);
    Task<List<MessageEntity>> WarmPrefixSourcesAsync(string sessionId, string?[] sourceIds, CancellationToken ct);
    Task<long> LastSequenceAsync(string sessionId, CancellationToken ct);
    Task<List<MessageEntity>> CoveredRowsAsync(string sessionId, string[] coveredIds, CancellationToken ct);
    Task<int> CountCoveredAsync(string sessionId, string[] commitSourceIds, CancellationToken ct);
    void ReleaseCandidates(IEnumerable<MessageEntity> messages);
    Task<WarmPrefixCheckpointCommitResult> WriteCheckpointAtomicallyAsync(
        string sessionId, string compactionId, int expectedGeneration, int targetGeneration,
        MessageEntity summaryMessage, CompactionCoverageManifestEntity manifestEntity,
        IReadOnlyList<MessageEntity> rows, CancellationToken ct,
        IReadOnlyList<FrozenCoverageRow>? expectedRows = null, IReadOnlyList<MessageEntity>? archiveRows = null);

    Task<List<MessageEntity>> HydrateAsync(string sessionId, string? currentTurnId, string? currentMessageId,
        int limit, CancellationToken ct);
    Task<List<MessageEntity>> ActiveSummariesAsync(string sessionId, string contentType, int limit, CancellationToken ct);
    Task<MessageEntity?> FindInputAsync(string sessionId, string expectedOpening, string expectedClosing, CancellationToken ct);
    Task<MessageEntity?> FindFenceRowAsync(string sessionId, string? currentMessageId,
        string? currentTurnId, string marker, CancellationToken ct);
    Task<List<MessageEntity>> TailAsync(string sessionId, long sequence, CancellationToken ct);
}
