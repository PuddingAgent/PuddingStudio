using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

/// <summary>Single Core writer. Retain recent acknowledged IDs for cursors and projection deduplication.</summary>
public sealed class HubInboxCoordinator(string directory)
{
    private const int MaxTombstones = 1024;
    internal const int PendingBatchSize = 4;
    private sealed record Slot(string Id, HubInboxEntry? Entry);

    private sealed class Mailbox
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public TaskCompletionSource Changed { get; set; } = Signal();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<(string, string), Mailbox> boxes = new();

    // The binding owner supplies a live lookup. A projection can outlive the binding it resolved.
    public Func<string, string, bool>? RecipientExists { private get; set; }

    private string PathFor(string workspace, string agent)
    {
        var key = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { workspace, agent }));
        return Path.Combine(directory, Convert.ToHexString(key) + ".json");
    }

    public void Remove(string workspace, string agent)
    {
        var key = (workspace, agent);
        var box = boxes.GetOrAdd(key, _ => new());
        box.Gate.Wait();
        try
        {
            var path = PathFor(workspace, agent);
            if (Directory.Exists(directory)) HubJsonFile.Delete(path);
        }
        finally
        {
            boxes.TryRemove(new KeyValuePair<(string, string), Mailbox>(key, box));
            box.Changed.TrySetResult();
            box.Gate.Release();
        }
    }

    private async Task<T> AccessAsync<T>(string workspace, string agent,
        Func<List<Slot>, Mailbox, (T Value, bool Save)> apply, CancellationToken ct)
    {
        var box = boxes.GetOrAdd((workspace, agent), _ => new());
        await box.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (RecipientExists?.Invoke(workspace, agent) == false)
            {
                boxes.TryRemove(new KeyValuePair<(string, string), Mailbox>((workspace, agent), box));
                throw new HubException(HubError.Forbidden);
            }
            var path = PathFor(workspace, agent);
            List<Slot> slots = File.Exists(path)
                ? JsonSerializer.Deserialize<List<Slot>>(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false))
                    ?? throw new InvalidDataException()
                : [];
            var (value, save) = apply(slots, box);
            if (save)
            {
                var excess = slots.Count(slot => slot.Entry is null) - MaxTombstones;
                if (excess > 0) slots.RemoveAll(slot => slot.Entry is null && excess-- > 0);
                await HubJsonFile.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(slots), ct).ConfigureAwait(false);
                box.Changed.TrySetResult();
                box.Changed = Signal();
            }
            return value;
        }
        finally { box.Gate.Release(); }
    }

    public Task AppendAsync(HubInboxEntry entry, CancellationToken ct = default) => AppendPendingAsync(entry, ct);

    // A tombstone means an earlier attempt was already acknowledged.
    internal Task<bool> AppendPendingAsync(HubInboxEntry entry, CancellationToken ct = default)
    {
        if (RecipientExists?.Invoke(entry.WorkspaceId, entry.RecipientAgentId) == false)
            return Task.FromResult(false);
        return AccessAsync(entry.WorkspaceId, entry.RecipientAgentId, (slots, _) =>
        {
            if (slots.Find(s => s.Id == entry.Id) is { } prior) return (prior.Entry != null, false);
            slots.Add(new(entry.Id, entry));
            return (true, true);
        }, ct);
    }

    public Task<int> AckAsync(string workspace, string agent, string[] ids, CancellationToken ct = default) =>
        AccessAsync(workspace, agent, (slots, _) =>
        {
            var unique = ids.ToHashSet(StringComparer.Ordinal);
            if (unique.Count is < 1 or > 100 || unique.Except(slots.Select(s => s.Id)).Any())
                throw new HubException(HubError.InvalidRequest);
            var count = 0;
            for (var i = 0; i < slots.Count; i++)
                if (slots[i].Entry != null && unique.Contains(slots[i].Id))
                {
                    slots[i] = slots[i] with { Entry = null };
                    count++;
                }
            return (count, count > 0);
        }, ct);

    internal Task<HubInboxEntry[]> PendingAsync(string workspace, string agent,
        Func<HubInboxEntry, bool> eligible, CancellationToken ct) =>
        AccessAsync(workspace, agent, (slots, _) =>
            (slots.Select(s => s.Entry).OfType<HubInboxEntry>().Where(eligible)
                .OrderByDescending(e => e.TargetSessionId != null).Take(PendingBatchSize).ToArray(), false), ct);

    public Task<HubInboxEntry[]> ReadAsync(string workspace, string agent, int limit = 50,
        string? sinceCursor = null, CancellationToken ct = default) =>
        AccessAsync(workspace, agent, (slots, _) =>
        {
            var index = sinceCursor == null ? -1 : slots.FindIndex(s => s.Id == sinceCursor);
            if (limit is < 1 or > 100 || (sinceCursor != null && index < 0))
                throw new HubException(HubError.InvalidRequest);
            return (slots.Skip(index + 1).Select(s => s.Entry).OfType<HubInboxEntry>().Take(limit).ToArray(), false);
        }, ct);

    public async Task<HubInboxWaitResult> WaitAsync(string workspace, string agent, string? correlationId,
        string? from, TimeSpan timeout, CancellationToken ct = default)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            // Capture the signal under the same gate as the snapshot, including replies arriving before registration.
            var (messages, signal) = await AccessAsync(workspace, agent, (slots, box) =>
            {
                var matches = slots.Select(s => s.Entry).OfType<HubInboxEntry>()
                    .Where(m => (correlationId == null || correlationId == m.CorrelationId)
                        && (from == null || from == m.FromAgentId)).Take(50).ToArray();
                return ((matches, box.Changed.Task), false);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (messages.Length != 0)
                return new("ready", correlationId ?? messages[0].CorrelationId, messages);
            var remaining = timeout - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return new("pending", correlationId, []);
            try { await signal.WaitAsync(remaining, ct); }
            catch (TimeoutException) { return new("pending", correlationId, []); }
        }
    }
}

/// <summary>Same-directory atomic replacement for the single-writer binding and inbox stores.</summary>
public static class HubJsonFile
{
    private const int Attempts = 5;

    // Windows may report a sharing conflict on an existing destination as ERROR_ACCESS_DENIED.
    private static bool CanRetry(Exception error, int attempt) =>
        attempt < Attempts && (error is IOException || OperatingSystem.IsWindows() && error is UnauthorizedAccessException);

    public static async Task WriteAsync(string path, byte[] content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, content, ct).ConfigureAwait(false);
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception error) when (CanRetry(error, attempt))
                {
                    await Task.Delay(25 * attempt, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) Delete(temp);
        }
    }

    public static void Delete(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { File.Delete(path); return; }
            catch (Exception error) when (CanRetry(error, attempt)) { Thread.Sleep(25 * attempt); }
        }
    }
}
