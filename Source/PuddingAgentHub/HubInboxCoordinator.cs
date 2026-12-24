using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

/// <summary>Single Core writer. Acknowledgement keeps a cursor tombstone so projection retries cannot revive mail.</summary>
public sealed class HubInboxCoordinator(string directory)
{
    private sealed record Slot(string Id, HubInboxEntry? Entry);

    private sealed class Mailbox
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public TaskCompletionSource Changed { get; set; } = Signal();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<(string, string), Mailbox> boxes = new();

    private async Task<T> AccessAsync<T>(string workspace, string agent,
        Func<List<Slot>, Mailbox, (T Value, bool Save)> apply, CancellationToken ct)
    {
        var box = boxes.GetOrAdd((workspace, agent), _ => new());
        var key = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { workspace, agent }));
        var path = Path.Combine(directory, Convert.ToHexString(key) + ".json");
        await box.Gate.WaitAsync(ct);
        try
        {
            List<Slot> slots = File.Exists(path)
                ? JsonSerializer.Deserialize<List<Slot>>(await File.ReadAllBytesAsync(path, ct))
                    ?? throw new InvalidDataException()
                : [];
            var (value, save) = apply(slots, box);
            if (save)
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(slots), ct);
                File.Move(path + ".tmp", path, overwrite: true);
                box.Changed.TrySetResult();
                box.Changed = Signal();
            }
            return value;
        }
        finally { box.Gate.Release(); }
    }

    public Task AppendAsync(HubInboxEntry entry, CancellationToken ct = default) =>
        AccessAsync(entry.WorkspaceId, entry.RecipientAgentId, (slots, _) =>
        {
            if (slots.Any(s => s.Id == entry.Id)) return (false, false);
            slots.Add(new(entry.Id, entry));
            return (true, true);
        }, ct);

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
