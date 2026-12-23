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

    public McpSession(string id, string agentId, string workspaceId, DateTimeOffset createdAt)
    {
        Id = id;
        AgentId = agentId;
        WorkspaceId = workspaceId;
        CreatedAt = createdAt;
        _lastActivityTicks = createdAt.UtcTicks;
    }

    public string Id { get; }

    public string AgentId { get; }

    public string WorkspaceId { get; }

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

    internal McpSession Create(ExternalAgentPrincipal principal)
    {
        PruneExpired();
        var id = "mcp_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var session = new McpSession(id, principal.AgentId, principal.WorkspaceId, DateTimeOffset.UtcNow);
        _sessions[id] = session;
        return session;
    }

    internal bool TryGet(string id, ExternalAgentPrincipal principal, out McpSession session)
    {
        PruneExpired();
        if (!_sessions.TryGetValue(id, out var found) ||
            !string.Equals(found.AgentId, principal.AgentId, StringComparison.Ordinal) ||
            !string.Equals(found.WorkspaceId, principal.WorkspaceId, StringComparison.Ordinal))
        {
            session = null!;
            return false;
        }

        found.Touch();
        session = found;
        return true;
    }

    internal bool Remove(string id, ExternalAgentPrincipal principal)
    {
        if (!_sessions.TryGetValue(id, out var found) ||
            !string.Equals(found.AgentId, principal.AgentId, StringComparison.Ordinal) ||
            !string.Equals(found.WorkspaceId, principal.WorkspaceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (_sessions.TryRemove(id, out var removed))
        {
            removed.Close();
        }

        return true;
    }

    public void PruneExpired()
    {
        var cutoff = DateTimeOffset.UtcNow - _options.SessionIdleTimeout;
        foreach (var pair in _sessions)
        {
            if (pair.Value.LastActivity < cutoff && _sessions.TryRemove(pair.Key, out var removed))
            {
                removed.Close();
            }
        }
    }
}
