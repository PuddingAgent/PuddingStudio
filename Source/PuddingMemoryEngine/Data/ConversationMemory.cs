using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Entities;

namespace PuddingMemoryEngine.Data;

public sealed class ConversationMemoryFactory(
    IDbContextFactory<MemoryDbContext> factory, ILoggerFactory? logging = null) : IConversationMemoryFactory
{
    public async Task<IConversationMemory> OpenAsync(CancellationToken ct) =>
        new ConversationMemory(await factory.CreateDbContextAsync(ct),
            (logging ?? NullLoggerFactory.Instance).CreateLogger("PuddingRuntime.Services.ContextCompactionService"));
}

internal sealed class ConversationMemory(MemoryDbContext db, ILogger logger) : IConversationMemory
{
    // 500 is a database page size, never a session-coverage limit.  A previous
    // implementation used it as Take(500), then marked messages outside the
    // summary input as compacted.
    private const int ActiveMessageLoadPageSize = 500;

    public ValueTask DisposeAsync() => db.DisposeAsync();

    public Task<TranscriptSyncResult> SynchronizeAsync(ICompactionChatMessageStore messageStore, string sessionId,
        string? fallbackWorkspaceId, string? fallbackAgentId, CancellationToken ct)
        => CanonicalChatTranscriptSynchronizer.SynchronizeAsync(db, messageStore, sessionId, fallbackWorkspaceId, fallbackAgentId, ct);

    public Task<SessionEntity?> FindSessionAsync(string sessionId, CancellationToken ct)
        => db.Sessions.FirstOrDefaultAsync(s => s.SessionId == sessionId, ct);

    public void AddSession(SessionEntity session) => db.Sessions.Add(session);

    public async Task<int> GetGenerationAsync(string sessionId, CancellationToken ct)
        => await db.Sessions
            .Where(s => s.SessionId == sessionId)
            .Select(s => (int?)s.CompactionGeneration)
            .FirstOrDefaultAsync(ct) ?? 0;

    public Task<long?> LastCheckpointAsync(string sessionId, CancellationToken ct)
        => db.CompactionCoverageManifests.AsNoTracking()
            .Where(m => m.SessionId == sessionId && m.FinalSummaryId != null)
            .OrderByDescending(m => m.TargetGeneration)
            .Select(m => (long?)m.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

    public Task<List<CompactionCoverageManifestEntity>> CoverageAsync(string sessionId, CancellationToken ct)
        => db.CompactionCoverageManifests
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .ToListAsync(ct);

    public async Task<List<MessageEntity>> LoadActiveMessagesAsync(
        string sessionId,
        CancellationToken ct,
        // 提交前重算候选窗口时必须**绕过变更跟踪**：同一 DbContext 里的跟踪实体会返回冻结时的旧值，
        // 那样「读库重算」就等于读内存副本（复核探针正是打穿这一点）。
        bool refresh = false)
    {
        var activeMessages = new List<MessageEntity>();
        long? lastSequence = null;

        while (true)
        {
            var query = db.Messages
                .Where(m => m.SessionId == sessionId && m.CompactedBy == null);
            if (refresh)
                query = query.AsNoTracking();
            if (lastSequence is not null)
                query = query.Where(m => m.Sequence > lastSequence.Value);

            var page = await query
                .OrderBy(m => m.Sequence)
                .Take(ActiveMessageLoadPageSize)
                .ToListAsync(ct);
            if (page.Count == 0)
                break;

            activeMessages.AddRange(page);
            if (page.Count < ActiveMessageLoadPageSize)
                break;

            lastSequence = page[^1].Sequence;
        }

        return activeMessages;
    }

    public Task<int> CountActiveMessagesAsync(string sessionId, CancellationToken ct)
        => db.Messages
            .Where(m => m.SessionId == sessionId && m.CompactedBy == null)
            .CountAsync(ct);

    public Task<List<string?>> SampleActiveContentAsync(string sessionId, int sampleSize, CancellationToken ct)
        => db.Messages
            .Where(m => m.SessionId == sessionId && m.CompactedBy == null)
            .OrderBy(m => m.Sequence)
            .Select(m => m.Content)
            .Take(sampleSize)
            .ToListAsync(ct);

    public Task<List<MessageEntity>> SupplementalAsync(string sessionId, long firstSequence, int needed, CancellationToken ct)
        => db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .Where(m => m.Sequence < firstSequence)
            // 只补读 active 原文：已被压缩覆盖的消息语义已在对应摘要里（设计 §9 去重规则），
            // 回流原文会虚增摘要输入并让上一代摘要被再压缩成套娃。
            .Where(m => m.CompactedBy == null)
            .Where(m => m.ContentType == "text")
            .Where(m => m.Role != "system")
            .OrderByDescending(m => m.Sequence)
            .Take(needed)
            .ToListAsync(ct);

    public Task<List<MessageEntity>> WarmPrefixSourcesAsync(string sessionId, string?[] sourceIds, CancellationToken ct)
        => db.Messages.AsNoTracking()
            .Where(m => m.SessionId == sessionId && (m.CompactedBy == null || sourceIds.Contains(m.MessageId)))
            .ToListAsync(ct);

    public async Task<long> LastSequenceAsync(string sessionId, CancellationToken ct)
        => await db.Messages.Where(m => m.SessionId == sessionId).MaxAsync(m => (long?)m.Sequence, ct) ?? 0L;

    public Task<List<MessageEntity>> CoveredRowsAsync(string sessionId, string[] coveredIds, CancellationToken ct)
        => db.Messages
            .Where(m => m.SessionId == sessionId && coveredIds.Contains(m.MessageId))
            .ToListAsync(ct);

    public Task<int> CountCoveredAsync(string sessionId, string[] commitSourceIds, CancellationToken ct)
        => db.Messages.CountAsync(
            m => m.SessionId == sessionId
                 && commitSourceIds.Contains(m.MessageId)
                 && m.CompactedBy != null,
            ct);

    public void ReleaseCandidates(IEnumerable<MessageEntity> messages)
    {
        foreach (var message in messages)
            db.Entry(message).State = EntityState.Detached;
    }

    /// <summary>
    /// **唯一提交原语**（R2 §2 / R3）：普通压缩与 warm-prefix/hard-protection 都走这里。
    /// <para>
    /// 一个显式事务内：① 先插入摘要行与覆盖清单（覆盖标注的外键指向摘要行，必须先存在）；
    /// ② **条件更新**代次（<c>WHERE CompactionGeneration = expected</c>，受影响行数必须为 1）；
    /// ③ **逐行条件更新**覆盖标注（<c>WHERE CompactedBy IS NULL</c>，每行受影响行数必须为 1）；
    /// ④ 提交。任一条件不满足即整体回滚 —— 绝不出现「写了一半」的历史。
    /// </para>
    /// <para>
    /// 覆盖行必须**不**由 EF 跟踪修改（本原语用原始 SQL 打标），否则跟踪实体会把陈旧值写回去。
    /// </para>
    /// </summary>
    public async Task<WarmPrefixCheckpointCommitResult> WriteCheckpointAtomicallyAsync(
        string sessionId,
        string compactionId,
        int expectedGeneration,
        int targetGeneration,
        MessageEntity summaryMessage,
        CompactionCoverageManifestEntity manifestEntity,
        IReadOnlyList<MessageEntity> rows,
        CancellationToken ct,
        // 冻结的候选行版本期望（顺序与 <paramref name="rows"/> 对应）。给出时，覆盖标注的
        // 条件更新会额外要求 **顺序 + 角色 + 正文 hash** 未变 —— 把版本条件纳入事务内 CAS，
        // 而不只是「未覆盖」。为 null 时保持原语义（warm-prefix 的身份 CAS 在应用边界完成）。
        IReadOnlyList<FrozenCoverageRow>? expectedRows = null,
        IReadOnlyList<MessageEntity>? archiveRows = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        if (archiveRows is { Count: > 0 })
            db.Messages.AddRange(archiveRows);

        db.Messages.Add(summaryMessage);
        db.CompactionCoverageManifests.Add(manifestEntity);
        await db.SaveChangesAsync(ct);

        var advancedRows = await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE Sessions SET CompactionGeneration = {targetGeneration}
             WHERE SessionId = {sessionId} AND CompactionGeneration = {expectedGeneration}
             """,
            ct);
        if (advancedRows != 1)
        {
            await transaction.RollbackAsync(ct);
            var currentGeneration = await db.Sessions
                .AsNoTracking()
                .Where(s => s.SessionId == sessionId)
                .Select(s => s.CompactionGeneration)
                .FirstOrDefaultAsync(ct);
            logger.LogWarning(
                "[ContextCompaction] Checkpoint commit lost generation CAS session={Session} compactionId={CompactionId} expected={Expected} current={Current}",
                sessionId,
                compactionId,
                expectedGeneration,
                currentGeneration);
            return new WarmPrefixCheckpointCommitResult(
                WarmPrefixCheckpointCommitStatus.GenerationMismatch,
                TargetGeneration: currentGeneration);
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var fallbackHash = row.CanonicalContentHash ?? MemoryContentHash.Sha256Hex(row.Content ?? string.Empty);
            var expected = expectedRows is not null && index < expectedRows.Count ? expectedRows[index] : null;

            // 版本条件（给出期望时）：顺序 + 角色 + 正文 hash 必须与冻结值一致。
            // 正文 hash 用 SQLite 侧 sha256 不现实，因此把冻结 hash 与「读库重算」分开：
            // 这里比较 Sequence/Role（廉价、可入 WHERE），正文一致性由上层的读库重算把关 +
            // 下方 `Content` 全等条件兜底（Content 为 NULL 时用 IS NULL 语义处理）。
            var markedRows = expected is null
                ? await db.Database.ExecuteSqlAsync(
                    $"""
                     UPDATE Messages SET CompactedBy = {summaryMessage.MessageId},
                         CanonicalContentHash = COALESCE(CanonicalContentHash, {fallbackHash})
                     WHERE MessageId = {row.MessageId} AND SessionId = {sessionId} AND CompactedBy IS NULL
                     """,
                    ct)
                : await db.Database.ExecuteSqlAsync(
                    $"""
                     UPDATE Messages SET CompactedBy = {summaryMessage.MessageId},
                         CanonicalContentHash = COALESCE(CanonicalContentHash, {fallbackHash})
                     WHERE MessageId = {row.MessageId} AND SessionId = {sessionId} AND CompactedBy IS NULL
                         AND Sequence = {expected.Sequence} AND Role = {expected.Role}
                         AND Content IS NOT NULL AND Content = {row.Content}
                     """,
                    ct);

            if (markedRows != 1)
            {
                await transaction.RollbackAsync(ct);
                logger.LogWarning(
                    "[ContextCompaction] Checkpoint commit lost coverage CAS session={Session} compactionId={CompactionId} messageId={MessageId} versionChecked={VersionChecked}",
                    sessionId,
                    compactionId,
                    row.MessageId,
                    expected is not null);
                return new WarmPrefixCheckpointCommitResult(
                    WarmPrefixCheckpointCommitStatus.AlreadyCovered,
                    ProblemMessageIds: [row.MessageId]);
            }
        }

        await transaction.CommitAsync(ct);
        return new WarmPrefixCheckpointCommitResult(
            WarmPrefixCheckpointCommitStatus.Committed,
            summaryMessage.MessageId,
            targetGeneration,
            rows.Count);
    }

    public async Task<List<MessageEntity>> HydrateAsync(string sessionId, string? currentTurnId, string? currentMessageId,
        int limit, CancellationToken ct)
    {
        var queryable = db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId && m.CompactedBy == null);
        if (!string.IsNullOrWhiteSpace(currentTurnId))
        {
            var turnPrefix = currentTurnId + "\n";
            queryable = queryable.Where(m =>
                m.Source != "chat_transcript"
                || m.Metadata == null
                || !m.Metadata.StartsWith(turnPrefix));
        }
        // Message Fabric can persist the accepted user row before a TurnId is attached.
        // Always apply its stable MessageId fence as well; TurnId alone misses that row
        // and duplicates the active instruction in hydrated history and the current tail.
        if (!string.IsNullOrWhiteSpace(currentMessageId))
        {
            var messageSuffix = "\n" + currentMessageId;
            queryable = queryable.Where(m =>
                m.Source != "chat_transcript"
                || m.Metadata == null
                || !m.Metadata.EndsWith(messageSuffix));
        }

        return await queryable
            .OrderByDescending(m => m.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public Task<List<MessageEntity>> ActiveSummariesAsync(string sessionId, string contentType, int limit, CancellationToken ct)
        => db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId
                && m.ContentType == contentType
                && m.CompactedBy == null)
            .OrderByDescending(m => m.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);

    public Task<MessageEntity?> FindInputAsync(string sessionId, string expectedOpening, string expectedClosing, CancellationToken ct)
        => db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId
                && m.Role == "user"
                && m.Content != null
                && m.Content!.Contains(expectedOpening)
                && m.Content!.Contains(expectedClosing))
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefaultAsync(ct);

    public async Task<MessageEntity?> FindFenceRowAsync(string sessionId, string? currentMessageId,
        string? currentTurnId, string marker, CancellationToken ct)
    {
        // 精确身份优先：chat_transcript 镜像行以 Metadata="{turnId}\n{messageId}" 标注归属。
        if (!string.IsNullOrWhiteSpace(currentTurnId))
        {
            var turnPrefix = currentTurnId + "\n";
            var byTurn = await db.Messages
                .AsNoTracking()
                .Where(m => m.SessionId == sessionId
                    && m.Role == "user"
                    && m.Content != null
                    && m.Content!.Contains(marker)
                    && m.Source == "chat_transcript"
                    && m.Metadata != null
                    && m.Metadata!.StartsWith(turnPrefix))
                .OrderByDescending(m => m.Sequence)
                .FirstOrDefaultAsync(ct);
            if (byTurn is not null)
                return byTurn;
        }

        if (!string.IsNullOrWhiteSpace(currentMessageId))
        {
            var messageSuffix = "\n" + currentMessageId;
            var byMessage = await db.Messages
                .AsNoTracking()
                .Where(m => m.SessionId == sessionId
                    && m.Role == "user"
                    && m.Content != null
                    && m.Content!.Contains(marker)
                    && m.Source == "chat_transcript"
                    && m.Metadata != null
                    && m.Metadata!.EndsWith(messageSuffix))
                .OrderByDescending(m => m.Sequence)
                .FirstOrDefaultAsync(ct);
            if (byMessage is not null)
                return byMessage;
        }

        // 兜底：含围栏的最后一条 User 行（不要求 chat_transcript 身份标注）。
        return await db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId
                && m.Role == "user"
                && m.Content != null
                && m.Content!.Contains(marker))
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefaultAsync(ct);
    }

    public Task<List<MessageEntity>> TailAsync(string sessionId, long sequence, CancellationToken ct)
        => db.Messages
            .AsNoTracking()
            .Where(m => m.SessionId == sessionId && m.Sequence >= sequence)
            .OrderBy(m => m.Sequence)
            .ToListAsync(ct);
}
