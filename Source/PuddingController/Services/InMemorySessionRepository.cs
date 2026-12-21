using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Configuration;
using PuddingCode.Platform;

namespace PuddingController.Services;

/// <summary>Session 仓储；以本地 JSON 文件持久化，并用内存索引加速读取与查询。</summary>
public sealed class InMemorySessionRepository : ISessionRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _sessionsRoot;

    private readonly IConversationEventStore? _ledger;

    public InMemorySessionRepository(PuddingDataPaths? paths = null, IConversationEventStore? ledger = null)
    {
        _ledger = ledger;
        var dataPaths = paths ?? PuddingDataPaths.FromRoot(Path.Combine(AppContext.BaseDirectory, "data"));
        _sessionsRoot = Path.Combine(dataPaths.RuntimeRoot, "sessions");
        LoadPersistedSessions();
    }

    public async Task<SessionRecord> EnsureMainAsync(string workspaceId, string principalKind, string principalId,
        string templateId, string ownerUserId, string? title, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var existing = await FindMainAsync(workspaceId, principalKind, principalId, ct);
            if (existing != null) return existing;
            var session = new SessionRecord
            {
                SessionId = Guid.NewGuid().ToString("N"), WorkspaceId = workspaceId, AgentTemplateId = templateId,
                AgentInstanceId = principalKind == "agent" ? principalId : null, OwnerUserId = ownerUserId,
                SessionType = SessionType.ServiceSession, SessionRole = SessionRole.Main, ChannelId = "admin",
                PrincipalKind = principalKind, PrincipalId = principalId, Status = SessionStatus.Active,
                Title = string.IsNullOrWhiteSpace(title) ? "主线" : title.Trim(),
            };
            await PersistUnlockedAsync(session, ct);
            _sessions[session.SessionId] = session;
            return session;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<SessionRecord> EnsureTaskChatAsync(SessionRecord candidate, CancellationToken ct = default)
    {
        if (candidate.PrincipalKind != "task-chat" || candidate.SessionRole != SessionRole.Task ||
            string.IsNullOrWhiteSpace(candidate.PrincipalId) || string.IsNullOrWhiteSpace(candidate.AgentInstanceId) ||
            !candidate.SessionId.StartsWith("tchat-", StringComparison.Ordinal))
            throw new ArgumentException("Invalid task binding.", nameof(candidate));

        await _writeLock.WaitAsync(ct);
        try
        {
            var path = SessionFilePath(candidate.WorkspaceId, candidate.SessionId);
            if (!_sessions.TryGetValue(candidate.SessionId, out var winner))
            {
                // The binding and session are one record. Only a complete file can win,
                // even when two repository instances start with empty indexes.
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(candidate, JsonOptions), ct);
                        try { File.Move(temp, path, overwrite: false); }
                        catch (IOException) when (File.Exists(path)) { /* another writer won */ }
                    }
                    finally { File.Delete(temp); }
                }

                winner = await AtomicFileWriter.ReadJsonAsync<SessionRecord>(path, JsonOptions, ct);
            }
            if (winner is null || winner.SessionId != candidate.SessionId || winner.SessionRole != SessionRole.Task ||
                winner.WorkspaceId != candidate.WorkspaceId || winner.OwnerUserId != candidate.OwnerUserId ||
                winner.PrincipalKind != candidate.PrincipalKind || winner.PrincipalId != candidate.PrincipalId ||
                winner.AgentInstanceId != candidate.AgentInstanceId)
                throw new InvalidDataException("Task chat binding mismatch.");
            return _sessions[winner.SessionId] = winner;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<SessionRecord> CreateAsync(SessionRecord record, CancellationToken ct = default)
    {
        if (record.PrincipalKind == "task-chat" || record.SessionId.StartsWith("tchat-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use EnsureTaskChatAsync for task chat.");
        await PersistAsync(record, ct);
        return record;
    }

    public Task<SessionRecord?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        return Task.FromResult(_sessions.TryGetValue(sessionId, out var record) ? record : null);
    }

    public Task<SessionRecord?> FindActiveAsync(
        string channelId, string ownerUserId, string workspaceId, string agentTemplateId,
        CancellationToken ct = default)
    {
        var session = _sessions.Values
            .Where(s => s.WorkspaceId == workspaceId
                     && s.ChannelId == channelId
                     && s.OwnerUserId == ownerUserId
                     && s.AgentTemplateId == agentTemplateId
                     && s.Status == SessionStatus.Active)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();
        return Task.FromResult(session);
    }

    public async Task<SessionRecord?> FindMainAsync(
        string workspaceId,
        string principalKind,
        string principalId,
        CancellationToken ct = default)
    {
        var sessions = await QueryAsync(workspaceId: workspaceId, ct: ct);
        return sessions
            .Where(s => s.SessionRole == SessionRole.Main)
            .Where(s => string.Equals(s.PrincipalKind, principalKind, StringComparison.OrdinalIgnoreCase))
            .Where(s => string.Equals(s.PrincipalId, principalId, StringComparison.Ordinal))
            .OrderByDescending(s => s.LastActiveAt)
            .FirstOrDefault();
    }

    public async Task<SessionRecord> RebindMainAsync(
        string workspaceId,
        string principalKind,
        string principalId,
        string successorSessionId,
        CancellationToken ct = default)
    {
        var normalizedKind = principalKind.Trim().ToLowerInvariant();
        await _writeLock.WaitAsync(ct);
        try
        {
            if (!_sessions.TryGetValue(successorSessionId, out var successor)
                || successor.PrincipalKind == "task-chat"
                || !string.Equals(successor.WorkspaceId, workspaceId, StringComparison.Ordinal))
            {
                throw new KeyNotFoundException(
                    $"Successor session '{successorSessionId}' does not exist in workspace '{workspaceId}'.");
            }

            var previousMains = _sessions.Values
                .Where(session =>
                    session.SessionId != successorSessionId
                    && string.Equals(session.WorkspaceId, workspaceId, StringComparison.Ordinal)
                    && session.SessionRole == SessionRole.Main
                    && string.Equals(session.PrincipalKind, normalizedKind, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(session.PrincipalId, principalId, StringComparison.Ordinal))
                .ToList();

            var isCurrentMain = successor.SessionRole == SessionRole.Main
                && successor.PrincipalKind == normalizedKind && successor.PrincipalId == principalId;
            foreach (var previous in previousMains)
                await PublishSwitchAsync(previous, ct);
            var prior = previousMains.OrderByDescending(s => s.LastActiveAt).FirstOrDefault();
            var receipt = isCurrentMain ? successor.MainSwitch :
                prior == null || normalizedKind != "agent" ? null : new MainSessionSwitchReceipt(Guid.NewGuid().ToString("N"), prior.SessionId);
            var promoted = successor with
            {
                SessionRole = SessionRole.Main,
                MainSwitch = receipt,
                PrincipalKind = normalizedKind,
                PrincipalId = principalId,
                AgentInstanceId = normalizedKind == "agent"
                    ? principalId
                    : successor.AgentInstanceId,
                LastActiveAt = DateTimeOffset.UtcNow,
            };

            // Promote first. If the process stops before all older records are
            // demoted, FindMainAsync still deterministically selects the newest
            // promoted session.
            await PersistUnlockedAsync(promoted, ct);
            _sessions[successorSessionId] = promoted;
            foreach (var previous in previousMains)
            {
                var demoted = previous with { SessionRole = SessionRole.Task };
                await PersistUnlockedAsync(demoted, ct);
                // Publish each durable step. A later demotion failure must not
                // leave live routing different from routing after restart.
                _sessions[previous.SessionId] = demoted;
            }

            await PublishSwitchAsync(promoted, ct);
            return promoted;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task PublishSwitchAsync(SessionRecord session, CancellationToken ct)
    {
        if (_ledger == null || session.MainSwitch is not { } receipt) return;
        var fact = new NewConversationEvent(receipt.EventId, "SessionSwitched", 1, session.WorkspaceId,
            null, null, null, null, receipt.EventId, null, null, JsonSerializer.SerializeToElement(new
            {
                sourceSessionId = receipt.FromSessionId, newSessionId = session.SessionId, agentId = session.PrincipalId
            }), AgentId: session.PrincipalId, SourceKind: ConversationEventSourceKind.System, ProducerComponent: "session.main");
        await _ledger.AppendAsync(session.SessionId, -1, [fact], EventWriteCondition.ForRun(receipt.EventId, 0), ct);
    }

    public Task<IReadOnlyList<SessionRecord>> QueryAsync(
        string? channelId = null, string? userId = null, string? workspaceId = null,
        CancellationToken ct = default)
    {
        var query = _sessions.Values.AsEnumerable();
        if (workspaceId is not null)
            query = query.Where(s => s.WorkspaceId == workspaceId);
        if (channelId is not null)
            query = query.Where(s => s.ChannelId == channelId);
        if (userId is not null)
            query = query.Where(s => s.OwnerUserId == userId);

        return Task.FromResult<IReadOnlyList<SessionRecord>>(query.OrderByDescending(s => s.CreatedAt).ToList());
    }

    public async Task UpdateAsync(SessionRecord record, CancellationToken ct = default)
    {
        await PersistAsync(record, ct);
    }

    public async Task DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            _sessions.TryGetValue(sessionId, out var existing);
            if (existing is not null)
            {
                var path = SessionFilePath(existing.WorkspaceId, sessionId);
                if (File.Exists(path))
                    File.Delete(path);
                _sessions.TryRemove(sessionId, out _);
                return;
            }

            if (!Directory.Exists(_sessionsRoot))
                return;

            foreach (var path in Directory.EnumerateFiles(_sessionsRoot, SessionFileName(sessionId), SearchOption.AllDirectories))
                File.Delete(path);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task PersistAsync(SessionRecord record, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await PersistUnlockedAsync(record, ct);
            _sessions[record.SessionId] = record;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private Task PersistUnlockedAsync(SessionRecord record, CancellationToken ct) =>
        AtomicFileWriter.WriteJsonAsync(
            SessionFilePath(record.WorkspaceId, record.SessionId),
            record,
            JsonOptions,
            ct);

    private void LoadPersistedSessions()
    {
        if (!Directory.Exists(_sessionsRoot))
            return;

        foreach (var path in Directory.EnumerateFiles(_sessionsRoot, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var session = JsonSerializer.Deserialize<SessionRecord>(stream, JsonOptions);
                if (session is not null && !string.IsNullOrWhiteSpace(session.SessionId))
                    _sessions[session.SessionId] = session;
            }
            catch (JsonException)
            {
                // 单个损坏文件不应阻止服务启动，后续可通过日志/诊断定位该文件。
            }
            catch (IOException)
            {
                // 启动期文件被短暂占用时跳过，避免阻塞 Controller 初始化。
            }
        }
    }

    private string SessionFilePath(string workspaceId, string sessionId) =>
        Path.Combine(_sessionsRoot, WorkspaceSegment(workspaceId), SessionFileName(sessionId));

    private static string WorkspaceSegment(string workspaceId) =>
        string.IsNullOrWhiteSpace(workspaceId) ? "_default" : SafeFileToken(workspaceId);

    private static string SessionFileName(string sessionId) => $"{SafeFileToken(sessionId)}.json";

    private static string SafeFileToken(string value)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && value.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
            return value;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
