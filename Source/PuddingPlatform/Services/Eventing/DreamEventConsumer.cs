using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Eventing;

/// <summary>Consumes committed workspace events. Checkpoints move only after durable enqueue.
/// Jobs carry row bounds, never message content. Replays use the original session as their scope.</summary>
public sealed partial class DreamEventConsumer(IDbContextFactory<PlatformDbContext> platform,
    IDbContextFactory<MemoryLibraryDbContext> memory, ISubconsciousJobQueue queue,
    ILogger<DreamEventConsumer> logger) : IDreamEvidenceSource
{
    private const int Window = 12;
    private DateTimeOffset _nextCatalogCheck;
    private static string Key(params object[] parts) =>
        "dream:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    private static async Task<long> Position(MemoryLibraryDbContext db, string key, CancellationToken ct) =>
        await db.Database.SqlQuery<long>($"SELECT Position AS Value FROM DreamProgress WHERE Id={key}")
            .SingleOrDefaultAsync(ct);

    private static Task Advance(MemoryLibraryDbContext db, string key, long position, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO DreamProgress(Id,Position) VALUES ({key},{position})
            ON CONFLICT(Id) DO UPDATE SET Position=MAX(Position,excluded.Position)
            """, ct);

    public async Task PollAsync(bool idle, CancellationToken ct)
    {
        await using var db = await platform.CreateDbContextAsync(ct);
        await using var ledger = await memory.CreateDbContextAsync(ct);
        await ledger.Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS DreamProgress(Id TEXT PRIMARY KEY,Position INTEGER NOT NULL)", ct);
        // Do not spend the user's model budget replaying the whole platform at first installation.
        var since = await Position(ledger, "enabled", ct);
        if (since == 0)
        {
            since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Advance(ledger, "enabled", since, ct);
        }
        var events = db.EventOutbox.AsNoTracking().Where(e => e.OccurredAtUnixMs >= since &&
            ((e.Kind == "SessionSwitched" && e.Producer == "session.main") ||
             (e.Kind == "ContextCompacted" && e.Producer == "runtime.compaction")));
        foreach (var ws in await events.Select(e => e.WorkspaceId).Distinct().ToListAsync(ct))
        {
            var key = Key("stream", ws);
            var cursor = await Position(ledger, key, ct);
            var batch = await events.Where(e => e.WorkspaceId == ws && e.StreamId == ws && e.Sequence > cursor)
                .OrderBy(e => e.Sequence).Take(32).ToListAsync(ct);
            foreach (var item in batch)
            {
                var fact = await db.ConversationEvents.AsNoTracking().FirstOrDefaultAsync(e =>
                    e.WorkspaceId == ws && e.EventId == item.BusinessRef && e.ProducerComponent == item.Producer, ct);
                if (fact != null && item.PayloadRef == $"conversation/{fact.ConversationId}/{fact.Sequence}")
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(fact.Payload);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("sourceSessionId", out var session) &&
                            session.ValueKind == JsonValueKind.String && session.GetString() is { Length: > 0 } id)
                            await RouteAsync(db, ledger, ws, id, fact.AgentId, item.Kind, fact.EventId, item.OccurredAtUnixMs, ct);
                    }
                    catch (JsonException) { logger.LogWarning("Invalid memory event payload {EventId}", fact.EventId); }
                }
                await Advance(ledger, key, item.Sequence, ct);
            }
        }

        var lastTask = await Position(ledger, "tasks", ct);
        var tasks = await db.TaskEvents.AsNoTracking().Where(t => t.EventType == TaskEventType.TaskCompleted &&
            t.SessionId != null && t.Id > lastTask).OrderBy(t => t.Id).Take(32).ToListAsync(ct);
        foreach (var task in tasks)
        {
            var time = task.CreatedAtUtc.ToUnixTimeMilliseconds();
            if (time >= since) await RouteAsync(db, ledger, task.WorkspaceId, task.SessionId!, task.AgentId,
                "TaskCompleted", task.EventId, time, ct);
            await Advance(ledger, "tasks", task.Id, ct);
        }
        // One short local transaction per poll, independent of model availability.
        if (DateTimeOffset.UtcNow >= _nextCatalogCheck)
        {
            var count = await MemoryCatalog.OrganizeAsync(memory, ct);
            if (count == 0) _nextCatalogCheck = DateTimeOffset.UtcNow.AddHours(1);
            else logger.LogInformation("[AutoDream] Catalogued {Count} legacy records", count);
        }
        if (idle) await ScheduleDeepAsync(ledger, ct);
    }

    private async Task RouteAsync(PlatformDbContext db, MemoryLibraryDbContext ledger, string ws, string session,
        string? owner, string trigger, string eventId, long until, CancellationToken ct)
    {
        var messages = db.ChatMessages.AsNoTracking().Where(x => x.WorkspaceId == ws && x.SessionId == session &&
            x.Role == "user" && x.CreatedAt <= until && x.AgentInstanceId != "");
        var owners = await messages.Select(x => x.AgentInstanceId).Distinct().Take(2).ToListAsync(ct);
        if (owners.Count != 1 || (!string.IsNullOrEmpty(owner) && owner != owners[0])) return;
        var agent = owners[0];
        var position = Key("messages", ws, agent, session);
        var after = await Position(ledger, position, ct);
        while (true)
        {
            var ids = await messages.Where(x => x.Id > after && x.AgentInstanceId == agent)
                .OrderBy(x => x.Id).Take(Window).Select(x => x.Id).ToListAsync(ct);
            if (ids.Count == 0) break;
            var job = MakeJob(ws, agent, session, trigger, "session", ids[0], ids[^1]);
            await SubmitAsync(job, Key(ws, agent, session, ids[0], ids[^1], "session"), eventId, ct);
            after = ids[^1];
            await Advance(ledger, position, after, ct);
            if (ids.Count < Window) break;
        }
    }

    private async Task ScheduleDeepAsync(MemoryLibraryDbContext ledger, CancellationToken ct)
    {
        var windows = await ledger.DreamPlans.AsNoTracking().Where(p => p.Mode == "session")
            .GroupBy(p => new { p.WorkspaceId, p.AgentId })
            .Select(g => new { g.Key.WorkspaceId, g.Key.AgentId, Count = g.Count() }).ToListAsync(ct);
        foreach (var group in windows.Where(g => g.Count >= 3))
        {
            var key = Key("deep", group.WorkspaceId, group.AgentId);
            if (group.Count < await Position(ledger, key, ct) + 3) continue;
            await SubmitAsync(MakeJob(group.WorkspaceId, group.AgentId, "idle", "idle", "deep"),
                Key(key, group.Count), null, ct);
            await Advance(ledger, key, group.Count, ct);
        }
    }

    public static ConsolidationJob MakeJob(string ws, string agent, string session, string trigger, string mode,
        long first = 0, long last = 0) => new()
    {
        WorkspaceId = ws, AgentId = agent, AgentTemplateId = agent, SessionId = session,
        Metadata = new Dictionary<string, string> { ["mode"] = mode, ["trigger"] = trigger,
            ["first"] = first.ToString(), ["last"] = last.ToString() }
    };

    public async Task SubmitAsync(ConsolidationJob job, string key, string? eventId, CancellationToken ct)
    {
        if (await queue.FindLatestAsync(new SubconsciousJobLookupQuery { IdempotencyKey = key }, ct) != null) return;
        await queue.EnqueueAsync(new SubconsciousJobEnqueueRequest
        {
            Job = job, JobType = SubconsciousJobTypes.AutoDream, IdempotencyKey = key,
            SourceHookName = "memory.dream", SourceEventId = eventId
        }, ct);
    }

    [GeneratedRegex(@"(?i)(?:api[ _-]?key|password|secret|token|密码|密钥|令牌)\s*[:=：]|\b(?:sk-|ghp_|bearer\s+)\S+")]
    private static partial Regex Sensitive();

    public async Task<IReadOnlyList<DreamEvidence>> ReadAsync(ConsolidationJob job, CancellationToken ct)
    {
        if (!long.TryParse(job.Metadata?.GetValueOrDefault("first"), out var first) ||
            !long.TryParse(job.Metadata?.GetValueOrDefault("last"), out var last) || first <= 0 || last < first) return [];
        await using var db = await platform.CreateDbContextAsync(ct);
        var rows = await db.ChatMessages.AsNoTracking().Where(x => x.WorkspaceId == job.WorkspaceId &&
            x.SessionId == job.SessionId && x.AgentInstanceId == job.AgentId && x.Role == "user" &&
            x.Id >= first && x.Id <= last).OrderBy(x => x.Id).Take(Window)
            .Select(x => new DreamEvidence(x.MessageId, x.TurnId, x.Content)).ToListAsync(ct);
        return rows.Where(x => !string.IsNullOrWhiteSpace(x.Text) && x.Text.Length <= 2000 &&
            !string.IsNullOrWhiteSpace(x.MessageId) && !Sensitive().IsMatch(x.Text)).ToArray();
    }
}
