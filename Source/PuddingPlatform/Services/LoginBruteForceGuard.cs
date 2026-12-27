using System.Collections.Concurrent;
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
    private const int MaxTrackedKeys = 4096;

    private sealed class AttemptBucket
    {
        public readonly object Gate = new();
        public int Failures;
        public DateTimeOffset WindowStartUtc;
        public DateTimeOffset? LockedUntilUtc;
        public DateTimeOffset LastTouchedUtc;
    }

    private readonly ConcurrentDictionary<string, AttemptBucket> _buckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public LoginBruteForceGuard(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public readonly record struct GuardDecision(bool IsBlocked, int RetryAfterSeconds);

    public GuardDecision Check(string clientIp, string? username)
    {
        var now = _clock.GetUtcNow();
        var ipKey = IpKey(clientIp);
        var accountKey = AccountKey(clientIp, username);

        var ipWait = GetRemainingLockSeconds(ipKey, now);
        var acctWait = GetRemainingLockSeconds(accountKey, now);
        var wait = Math.Max(ipWait, acctWait);
        return wait > 0 ? new GuardDecision(true, wait) : new GuardDecision(false, 0);
    }

    public GuardDecision RecordFailure(string clientIp, string? username)
    {
        var now = _clock.GetUtcNow();
        var ipWait = IncrementFailure(IpKey(clientIp), MaxIpFailuresPerWindow, now);
        var acctWait = IncrementFailure(AccountKey(clientIp, username), MaxAccountFailuresPerWindow, now);
        var wait = Math.Max(ipWait, acctWait);
        return wait > 0 ? new GuardDecision(true, wait) : new GuardDecision(false, 0);
    }

    public void RecordSuccess(string clientIp, string? username)
    {
        _buckets.TryRemove(AccountKey(clientIp, username), out _);
    }

    // The configured proxy must overwrite incoming X-Forwarded-For headers.
    public static string ResolveClientIp(HttpContext context, IConfiguration config)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null) return "unknown";
        if (IPAddress.TryParse(config["Auth:TrustedProxy"], out var proxy) &&
            address.MapToIPv6().Equals(proxy.MapToIPv6()))
        {
            var first = context.Request.Headers["X-Forwarded-For"].FirstOrDefault()
                ?.Split(',', 2, StringSplitOptions.TrimEntries)[0];
            if (IPAddress.TryParse(first, out var client)) address = client;
        }
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    private int GetRemainingLockSeconds(string key, DateTimeOffset now)
    {
        if (!_buckets.TryGetValue(key, out var bucket))
            return 0;

        lock (bucket.Gate)
        {
            if (bucket.LockedUntilUtc is { } until && until > now)
                return Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds));
            return 0;
        }
    }

    private int IncrementFailure(string key, int threshold, DateTimeOffset now)
    {
        EvictIfOversized();
        var bucket = _buckets.GetOrAdd(key, _ => new AttemptBucket
        {
            WindowStartUtc = now,
            LastTouchedUtc = now,
        });

        lock (bucket.Gate)
        {
            bucket.LastTouchedUtc = now;
            if (bucket.LockedUntilUtc is { } until && until > now)
                return Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds));

            if (now - bucket.WindowStartUtc > FailureWindow || bucket.LockedUntilUtc is not null)
            {
                bucket.WindowStartUtc = now;
                bucket.Failures = 0;
                bucket.LockedUntilUtc = null;
            }

            bucket.Failures++;
            if (bucket.Failures >= threshold)
            {
                bucket.LockedUntilUtc = now + LockoutDuration;
                return (int)Math.Ceiling(LockoutDuration.TotalSeconds);
            }

            return 0;
        }
    }

    private void EvictIfOversized()
    {
        if (_buckets.Count <= MaxTrackedKeys)
            return;

        var oldest = _buckets
            .OrderBy(pair => pair.Value.LastTouchedUtc)
            .Take(MaxTrackedKeys / 4)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var k in oldest)
            _buckets.TryRemove(k, out _);
    }

    private static string IpKey(string clientIp)
        => "ip:" + (string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim().ToLowerInvariant());

    private static string AccountKey(string clientIp, string? username)
        => "acct:" + (string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim().ToLowerInvariant())
           + "|" + (username?.Trim().ToLowerInvariant() ?? "");
}
