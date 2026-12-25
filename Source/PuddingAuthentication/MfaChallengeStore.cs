using System.Buffers.Text;
using System.Security.Cryptography;

namespace PuddingAuthentication;

/// <summary>每个验证流程独立的、绑定客户端的短期票据。验证失败的动态码可重试，成功只能消费一次。</summary>
public sealed class MfaChallengeStore<T>(TimeProvider clock) where T : class
{
    public const int LifetimeSeconds = 300;
    private sealed record ChallengeEntry(T Payload, string Ip, DateTimeOffset Expires);
    private readonly Dictionary<string, ChallengeEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public string Issue(string ip, T payload)
    {
        var id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            if (_entries.Count >= 2048)
                _entries.Remove(_entries.MinBy(e => e.Value.Expires).Key);
            _entries.Add(id, new(payload, ip, clock.GetUtcNow().AddSeconds(LifetimeSeconds)));
        }
        return id;
    }

    public T? Peek(string id, string ip)
    {
        lock (_gate)
        {
            if (id is not { Length: 43 } || !_entries.TryGetValue(id, out var entry)) return null;
            if (entry.Expires <= clock.GetUtcNow())
            {
                _entries.Remove(id);
                return null;
            }
            return entry.Ip == ip ? entry.Payload : null;
        }
    }

    public T? Take(string id, string ip)
    {
        lock (_gate)
        {
            var value = Peek(id, ip);
            if (value != null) _entries.Remove(id);
            return value;
        }
    }
}
