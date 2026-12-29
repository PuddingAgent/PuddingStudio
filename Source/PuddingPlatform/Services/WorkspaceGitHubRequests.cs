using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using PuddingGit;

namespace PuddingPlatform.Services;

/// <summary>A replay must not restore a link that the user subsequently removed.</summary>
internal sealed class GitHubWriteReceipt(GitHubWriteResult result)
{
    internal GitHubWriteResult Result => result;
    private readonly Lock _gate = new();
    private Task<bool>? _link;

    internal Task<bool> LinkOnceAsync(Func<Task<bool>> link)
    {
        lock (_gate)
        {
            if (_link is null or { IsFaulted: true } or { IsCanceled: true }) _link = link();
            return _link;
        }
    }
}

/// <summary>One coordinator per host's singleton reader. Read caches never include ACLs or local links.</summary>
internal sealed class WorkspaceGitHubRequests(TimeProvider clock)
{
    private static readonly ConditionalWeakTable<GitHubReader, WorkspaceGitHubRequests> Hosts = new();
    internal static WorkspaceGitHubRequests For(GitHubReader reader, TimeProvider? time) =>
        Hosts.GetValue(reader, _ => new(time ?? TimeProvider.System));

    internal const string KeyConflict = "idempotency_key_conflict";
    internal static string Digest(object data) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Workspace, string Repo, string Query), GitHubRequestEntry> _reads = [];
    private readonly Dictionary<(string Actor, string Workspace, string Root, string Repo, string Key), GitHubRequestEntry> _writes = [];
    private readonly Dictionary<string, Queue<DateTimeOffset>> _attempts = new(StringComparer.Ordinal);
    private sealed class GitHubRequestEntry(string digest, Lazy<Task<object>> work)
    {
        internal readonly string Digest = digest;
        internal readonly Lazy<Task<object>> Work = work;
        internal DateTimeOffset Until = DateTimeOffset.MaxValue;
    }

    internal async Task<T> ReadAsync<T>(string workspaceId, string repo, string operation, object? query,
        Func<Task<T>> load, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        var key = (workspaceId, repo, Digest(new { operation, query }));
        GitHubRequestEntry? entry = null;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var expired in _reads.Where(p => p.Value.Until <= now).ToArray()) _reads.Remove(expired.Key);
            if (!_reads.TryGetValue(key, out entry))
            {
                // Bound the number of cached pages. Never evict a running request for a duplicate.
                if (_reads.Count >= 64)
                {
                    var oldest = _reads.MinBy(p => p.Value.Until);
                    if (oldest.Value.Until < DateTimeOffset.MaxValue) _reads.Remove(oldest.Key);
                }
                entry = new("", new(async () =>
                {
                    try
                    {
                        var result = await load();
                        lock (_gate) entry!.Until = clock.GetUtcNow().AddSeconds(15);
                        return result;
                    }
                    catch
                    {
                        lock (_gate)
                            if (_reads.GetValueOrDefault(key) == entry) _reads.Remove(key);
                        throw;
                    }
                }));
                if (_reads.Count < 64) _reads.Add(key, entry);
            }
        }
        // Caller cancellation must not cancel another request sharing the same bounded gh command.
        return (T)await entry.Work.Value.WaitAsync(ct);
    }

    internal async Task<GitHubWriteReceipt> WriteAsync(GitWorkspace ws, string repo, string actor,
        string? clientKey, string digest, Func<Task<GitHubWriteResult>> publish, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (actor, ws.Id, ws.RootId, repo, Digest(clientKey ?? ""));
        GitHubRequestEntry? entry = null;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var expired in _writes.Where(p => p.Value.Until <= now).ToArray()) _writes.Remove(expired.Key);
            if (clientKey != null && _writes.TryGetValue(key, out entry))
            {
                if (entry.Digest != digest) return new(GitHubWriteResult.Failed(KeyConflict));
            }
            else
            {
                foreach (var idle in _attempts.Where(p => p.Value.Last() <= now.AddMinutes(-1)).ToArray())
                    _attempts.Remove(idle.Key);
                if (!_attempts.TryGetValue(actor, out var recent)) _attempts[actor] = recent = new();
                while (recent.TryPeek(out var first) && first <= now.AddMinutes(-1)) recent.Dequeue();
                if (recent.Count >= 10)
                    return new(GitHubWriteResult.Failed(GitHubErrorCodes.GhRateLimited,
                        (int)Math.Ceiling((recent.Peek().AddMinutes(1) - now).TotalSeconds)));
                recent.Enqueue(now);
                if (clientKey != null && _writes.Count >= 4096)
                    return new(GitHubWriteResult.Failed(GitHubErrorCodes.GhRateLimited, 60));

                entry = new(digest, new(async () =>
                {
                    GitHubWriteResult? result = null;
                    try
                    {
                        result = await publish();
                        return new GitHubWriteReceipt(result);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            // A timeout may have happened after GitHub accepted the write.
                            bool uncertain = result?.ErrorCode is GitHubErrorCodes.GhTimeout
                                or GitHubErrorCodes.OutputTruncated or GitHubErrorCodes.CommandFailed;
                            if (result?.Succeeded == true || uncertain)
                            {
                                foreach (var read in _reads.Keys.Where(k => k.Repo == repo).ToArray()) _reads.Remove(read);
                                entry!.Until = clock.GetUtcNow().AddMinutes(10);
                            }
                            else if (clientKey != null) _writes.Remove(key);
                        }
                    }
                }));
                if (clientKey != null) _writes.Add(key, entry);
            }
        }
        // Finish a dispatched write even on client disconnect so its receipt can be replayed.
        return (GitHubWriteReceipt)await entry.Work.Value;
    }
}
