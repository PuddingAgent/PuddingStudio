using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer;

/// <summary>One MCP session bound to the authenticated principal's AgentId + WorkspaceId.</summary>
internal sealed class McpSession
{
    internal const int MaxSubscribers = 4;
    internal const int ProgressCapacity = 64;
    private readonly HashSet<Channel<string>> _subscribers = [];
    private long _lastActivityTicks;
    private bool _closed;
    private readonly CancellationTokenRegistration _revocation;

    public McpSession(string id, ExternalAgentPrincipal principal, DateTimeOffset createdAt, Action revoke)
    {
        Id = id;
        AgentId = principal.AgentId;
        WorkspaceId = principal.WorkspaceId;
        Revoked = principal.Revoked;
        _revocation = Revoked.UnsafeRegister(static state => ((Action)state!)(), revoke);
        CreatedAt = createdAt;
        _lastActivityTicks = createdAt.UtcTicks;
    }

    public string Id { get; }

    public string AgentId { get; }

    public string WorkspaceId { get; }

    public CancellationToken Revoked { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset LastActivity => new(Interlocked.Read(ref _lastActivityTicks), TimeSpan.Zero);

    public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTimeOffset.UtcNow.UtcTicks);

    public bool TrySubscribe(out Channel<string> channel)
    {
        lock (_subscribers)
        {
            if (_closed || _subscribers.Count >= MaxSubscribers)
            {
                channel = null!;
                return false;
            }
            channel = Channel.CreateBounded<string>(new BoundedChannelOptions(ProgressCapacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            return _subscribers.Add(channel);
        }
    }

    public void Unsubscribe(Channel<string> channel)
    {
        lock (_subscribers)
            if (_subscribers.Remove(channel)) channel.Writer.TryComplete();
    }

    public void Publish(string payload)
    {
        lock (_subscribers)
            foreach (var channel in _subscribers) channel.Writer.TryWrite(payload);
    }

    public void Close()
    {
        _revocation.Unregister();
        lock (_subscribers)
        {
            _closed = true;
            foreach (var channel in _subscribers) channel.Writer.TryComplete();
            _subscribers.Clear();
        }
    }
}

/// <summary>In-memory MCP session registry scoped to the authenticated principal.</summary>
public sealed class McpSessionStore
{
    private readonly ConcurrentDictionary<string, McpSession> _sessions = new(StringComparer.Ordinal);
    internal const int MaxSessions = 256;
    internal const int MaxPerPrincipal = 32;
    private readonly object _admission = new();
    private readonly McpServerOptions _options;

    internal McpSessionStore(McpServerOptions options)
    {
        _options = options;
    }

    public int Count => _sessions.Count;

    internal McpSession? Create(ExternalAgentPrincipal principal)
    {
        lock (_admission)
        {
            PruneExpired();
            if (principal.Revoked.IsCancellationRequested || Count >= MaxSessions ||
                _sessions.Values.Count(s => s.WorkspaceId == principal.WorkspaceId &&
                    s.AgentId == principal.AgentId) >= MaxPerPrincipal)
                return null;

            var id = "mcp_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var session = new McpSession(id, principal, DateTimeOffset.UtcNow, () => Close(id));
            _sessions[id] = session;
            // Cancellation may have run synchronously before publication.
            if (!principal.Revoked.IsCancellationRequested) return session;
            Close(id);
            return null;
        }
    }

    internal bool TryGet(string id, ExternalAgentPrincipal principal, out McpSession session)
    {
        PruneExpired();
        if (!_sessions.TryGetValue(id, out var found) || !BelongsTo(found, principal))
        {
            session = null!;
            return false;
        }

        found.Touch();
        session = found;
        return true;
    }

    private static bool BelongsTo(McpSession session, ExternalAgentPrincipal principal) =>
        session.AgentId == principal.AgentId && session.WorkspaceId == principal.WorkspaceId &&
        session.Revoked == principal.Revoked && !session.Revoked.IsCancellationRequested;

    internal bool Remove(string id, ExternalAgentPrincipal principal) =>
        _sessions.TryGetValue(id, out var found) && BelongsTo(found, principal) && Close(id);

    private bool Close(string id)
    {
        if (!_sessions.TryRemove(id, out var session)) return false;
        session.Close();
        return true;
    }

    public void RevokePrincipal(string workspaceId, string agentId)
    {
        foreach (var (id, session) in _sessions)
            if (session.WorkspaceId == workspaceId && session.AgentId == agentId) Close(id);
    }

    public void CloseAll()
    {
        foreach (var id in _sessions.Keys) Close(id);
    }

    public void PruneExpired()
    {
        var cutoff = DateTimeOffset.UtcNow - _options.SessionIdleTimeout;
        foreach (var pair in _sessions)
        {
            if (pair.Value.LastActivity < cutoff) Close(pair.Key);
        }
    }
}
