using System.Collections.Immutable;
using PuddingExecution.Contracts;

namespace PuddingNode.CA;

public sealed record RevocationSnapshot(
    ImmutableHashSet<NodeId> Nodes,
    ImmutableDictionary<string, DateTimeOffset> SerialDeadlines)
{
    public ImmutableHashSet<string> TokenDigests { get; init; } = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
    public static RevocationSnapshot Empty { get; } = new([], ImmutableDictionary.Create<string, DateTimeOffset>(
        StringComparer.OrdinalIgnoreCase));
}

/// <summary>纯组件只处理不可变快照。可注入持久化回调与启动时读回的快照，无需引用宿主存储。</summary>
public sealed class RevokedNodeRegistry
{
    private readonly Lock _gate = new();
    private readonly Lock _storage = new();
    private readonly Action<RevocationSnapshot>? _persist;
    private volatile RevocationSnapshot _current;

    public RevokedNodeRegistry(RevocationSnapshot? initial = null, Action<RevocationSnapshot>? persist = null)
    {
        _current = initial is null ? RevocationSnapshot.Empty : Normalize(initial);
        _persist = persist;
    }

    public event Action? Changed;
    public RevocationSnapshot Snapshot => _current;

    public bool IsRevoked(NodeId node, string serial, DateTimeOffset now)
    {
        var snapshot = _current;
        return snapshot.Nodes.Contains(node)
            || snapshot.SerialDeadlines.TryGetValue(serial, out var end) && now >= end;
    }

    public bool IsRevoked(TokenIdentity token)
    {
        var snapshot = _current;
        return snapshot.Nodes.Contains(token.Id) || snapshot.TokenDigests.Contains(token.TokenDigest);
    }

    public void RevokeToken(string digest)
    {
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) throw new ArgumentException(nameof(digest));
        Update(s => s with { TokenDigests = s.TokenDigests.Add(digest) });
    }

    public void Revoke(NodeId node) => Update(s => s with { Nodes = s.Nodes.Add(node) });
    public void RevokeSerial(string serial) => Retire(serial, DateTimeOffset.MinValue);

    internal void Retire(string serial, DateTimeOffset deadline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        Update(s => s.SerialDeadlines.TryGetValue(serial, out var prior) && prior <= deadline
            ? s : s with { SerialDeadlines = s.SerialDeadlines.SetItem(serial, deadline) });
    }

    // 只合并新增吊销或更早的截止时间，旧快照不能让已失效的凭据复活。
    public void Reload(RevocationSnapshot snapshot)
    {
        Update(s =>
        {
            var deadlines = s.SerialDeadlines;
            foreach (var (serial, end) in snapshot.SerialDeadlines)
                if (!deadlines.TryGetValue(serial, out var prior) || prior > end)
                    deadlines = deadlines.SetItem(serial, end);
            return new(s.Nodes.Union(snapshot.Nodes), deadlines) { TokenDigests = s.TokenDigests.Union(snapshot.TokenDigests) };
        });
    }

    private static RevocationSnapshot Normalize(RevocationSnapshot snapshot) =>
        snapshot with
        {
            SerialDeadlines = snapshot.SerialDeadlines.WithComparers(StringComparer.OrdinalIgnoreCase),
            TokenDigests = snapshot.TokenDigests.WithComparer(StringComparer.OrdinalIgnoreCase)
        };

    private void Update(Func<RevocationSnapshot, RevocationSnapshot> change)
    {
        lock (_gate) _current = change(_current);

        // 先断流，慢存储或写入失败均不得延长旧授权。串行写最新快照，防止乱序覆盖。
        try { Changed?.Invoke(); }
        finally
        {
            if (_persist != null)
                lock (_storage) _persist(_current);
        }
    }
}
