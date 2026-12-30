using System.Net;

namespace PuddingPlatform.Services;

/// <summary>
/// In-memory brute-force &amp; credential-stuffing guard for <c>POST /api/login/account</c>.
/// Tracks failed attempts per (clientIp, username) pair and per clientIp with bounded memory.
/// </summary>
public sealed class LoginBruteForceGuard
{
    public const int MaxAccountFailuresPerWindow = 5;
    public const int MaxIpFailuresPerWindow = 20;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(10);
    internal const int MaxTrackedKeys = 4096;

    private sealed class AttemptBucket
    {
        public int Failures;
        public DateTimeOffset WindowStartUtc;
        public DateTimeOffset? LockedUntilUtc;
        public DateTimeOffset LastTouchedUtc;

        public bool IsExpired(DateTimeOffset now) => LockedUntilUtc is { } until
            ? until <= now : now - WindowStartUtc > FailureWindow;
    }

    // Update both counters and select eviction candidates in the same critical section.
    // A per-bucket lock cannot prevent removal of a bucket that has just become locked.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AttemptBucket> _buckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public LoginBruteForceGuard(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public readonly record struct GuardDecision(bool IsBlocked, int RetryAfterSeconds);

    public GuardDecision Check(string clientIp, string? username)
    {
        var ipKey = IpKey(clientIp);
        var accountKey = AccountKey(clientIp, username);

        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var wait = Math.Max(GetRemainingLockSeconds(ipKey, now), GetRemainingLockSeconds(accountKey, now));
            return new GuardDecision(wait > 0, wait);
        }
    }

    public GuardDecision RecordFailure(string clientIp, string? username)
    {
        var ipKey = IpKey(clientIp);
        var accountKey = AccountKey(clientIp, username);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            EvictIfOversized(ipKey, accountKey, now);
            var ipWait = IncrementFailure(ipKey, MaxIpFailuresPerWindow, now);
            var acctWait = IncrementFailure(accountKey, MaxAccountFailuresPerWindow, now);
            var wait = Math.Max(ipWait, acctWait);
            return new GuardDecision(wait > 0, wait);
        }
    }

    public void RecordSuccess(string clientIp, string? username)
    {
        var key = AccountKey(clientIp, username);
        lock (_gate)
            _buckets.Remove(key);
    }

    /// <summary>Returns the client or direct peer for diagnostics. Authentication must check TryResolveClientIp.</summary>
    public static string ResolveClientIp(HttpContext? context, string? trustedProxy = null)
    {
        TryResolveClientIp(context, trustedProxy, out var ip);
        return ip;
    }

    // Only literal addresses explicitly listed in Auth:TrustedProxy can vouch for the next hop.
    // A false result must not charge login failures to a shared proxy or an unknown peer.
    internal static bool TryResolveClientIp(HttpContext? context, string? trustedProxy, out string ip)
    {
        ip = "unknown";
        if (context?.Connection.RemoteIpAddress is not { } remote)
            return false;

        var peer = Normalize(remote);
        ip = peer.ToString();
        var headers = context.Request.Headers;
        var hasChain = headers.TryGetValue("X-Forwarded-For", out var chain);
        if (!hasChain && !headers.ContainsKey("X-Real-IP"))
            return true;

        var trusted = new HashSet<IPAddress>();
        foreach (var entry in (trustedProxy ?? "").Split(',', StringSplitOptions.TrimEntries))
        {
            if (ParseAddress(entry) is { } proxy)
                trusted.Add(proxy);
        }

        // Never trust a forwarded address just because the connection is local. An
        // unconfigured loopback proxy would charge every user to the same login bucket.
        if (!trusted.Contains(peer))
            return !IPAddress.IsLoopback(peer);

        if (!hasChain)
        {
            if (ParseAddress(headers["X-Real-IP"].ToString().Trim()) is not { } client)
                return false;
            ip = client.ToString();
            return true;
        }

        // Repeated fields form one ordered chain. Stop at the first untrusted hop;
        // never cross an empty/malformed entry or fall back to a competing header.
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var remaining = chain[i].AsSpan();
            while (true)
            {
                var comma = remaining.LastIndexOf(',');
                if (ParseAddress(remaining[(comma + 1)..].Trim()) is not { } hop)
                    return false;
                if (!trusted.Contains(hop) || (i == 0 && comma < 0))
                {
                    ip = hop.ToString();
                    return true;
                }
                if (comma < 0)
                    break;
                remaining = remaining[..comma];
            }
        }
        return false;
    }

    private static IPAddress Normalize(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress? ParseAddress(ReadOnlySpan<char> value)
    {
        // IPAddress.TryParse also accepts shorthand, octal and integer IPv4 forms.
        if (value.ContainsAny('%', '[', ']') || !IPAddress.TryParse(value, out var address))
            return null;
        if (!value.Contains(':') && !value.SequenceEqual(address.ToString()))
            return null;
        return Normalize(address);
    }

    private int GetRemainingLockSeconds(string key, DateTimeOffset now)
    {
        return _buckets.TryGetValue(key, out var bucket) && bucket.LockedUntilUtc is { } until && until > now
            ? (int)Math.Ceiling((until - now).TotalSeconds) : 0;
    }

    private int IncrementFailure(string key, int threshold, DateTimeOffset now)
    {
        if (!_buckets.TryGetValue(key, out var bucket))
            _buckets[key] = bucket = new AttemptBucket { WindowStartUtc = now };

        if (bucket.LockedUntilUtc is { } until && until > now)
            return (int)Math.Ceiling((until - now).TotalSeconds);

        if (bucket.IsExpired(now))
        {
            bucket.WindowStartUtc = now;
            bucket.Failures = 0;
            bucket.LockedUntilUtc = null;
        }

        bucket.LastTouchedUtc = now;
        if (++bucket.Failures < threshold)
            return 0;

        bucket.LockedUntilUtc = now + LockoutDuration;
        return (int)LockoutDuration.TotalSeconds;
    }

    private void EvictIfOversized(string ipKey, string accountKey, DateTimeOffset now)
    {
        if (_buckets.Count <= MaxTrackedKeys - 2)
            return;

        var slotsNeeded = _buckets.Count - MaxTrackedKeys
            + (_buckets.ContainsKey(ipKey) ? 0 : 1) + (_buckets.ContainsKey(accountKey) ? 0 : 1);
        if (slotsNeeded <= 0)
            return;

        // Never discard the counters about to be incremented, even on timestamp ties.
        var candidates = _buckets.Where(pair => pair.Key != ipKey && pair.Key != accountKey);
        var unlocked = candidates
            .Where(pair => !(pair.Value.LockedUntilUtc > now))
            .OrderByDescending(pair => pair.Value.IsExpired(now))
            .ThenBy(pair => pair.Value.LastTouchedUtc)
            .Take(MaxTrackedKeys / 4)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in unlocked)
            _buckets.Remove(key);

        // Only active locks remain. At most two slots are needed, so avoid sorting the full table.
        for (var i = unlocked.Length; i < slotsNeeded; i++)
            _buckets.Remove(candidates.MinBy(pair => pair.Value.LockedUntilUtc).Key);
    }

    private static string IpKey(string clientIp)
        => "ip:" + (string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim().ToLowerInvariant());

    private static string AccountKey(string clientIp, string? username)
        => "acct:" + (string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim().ToLowerInvariant())
           + "|" + (username?.Trim().ToLowerInvariant() ?? "");
}
