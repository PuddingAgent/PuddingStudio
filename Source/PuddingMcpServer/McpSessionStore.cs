using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer;

/// <summary>One MCP session bound to the authenticated principal's AgentId + WorkspaceId.</summary>
internal sealed class McpSession
{
    private readonly ConcurrentDictionary<long, Channel<string>> _subscribers = new();
    private long _nextSubscription;
    private long _lastActivityTicks;
    private volatile bool _closed;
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

    public long Subscribe(Channel<string> channel)
    {
        var key = Interlocked.Increment(ref _nextSubscription);
        if (_closed)
        {
            channel.Writer.TryComplete();
            return key;
        }

        _subscribers[key] = channel;
        if (_closed && _subscribers.TryRemove(key, out var removed))
        {
            removed.Writer.TryComplete();
        }

        return key;
    }

    public void Unsubscribe(long subscription)
    {
        if (_subscribers.TryRemove(subscription, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public void Publish(string payload)
    {
        foreach (var pair in _subscribers)
        {
            pair.Value.Writer.TryWrite(payload);
        }
    }

    public void Close()
    {
        _closed = true;
        _revocation.Unregister();
        foreach (var key in _subscribers.Keys)
        {
            if (_subscribers.TryRemove(key, out var channel))
            {
                channel.Writer.TryComplete();
            }
        }
    }
}

/// <summary>In-memory MCP session registry scoped to the authenticated principal.</summary>
public sealed class McpSessionStore
{
    private readonly ConcurrentDictionary<string, McpSession> _sessions = new(StringComparer.Ordinal);
    private readonly McpServerOptions _options;

    internal McpSessionStore(McpServerOptions options)
    {
        _options = options;
    }

    public int Count => _sessions.Count;

    internal McpSession? Create(ExternalAgentPrincipal principal)
    {
        PruneExpired();
        var id = "mcp_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var session = new McpSession(id, principal, DateTimeOffset.UtcNow, () => Close(id));
        _sessions[id] = session;
        // Cancellation may have run synchronously before publication.
        if (!principal.Revoked.IsCancellationRequested) return session;
        Close(id);
        return null;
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
