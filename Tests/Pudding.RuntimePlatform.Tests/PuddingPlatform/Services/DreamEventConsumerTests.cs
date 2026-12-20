using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingPlatform.Controllers.Api;
using PuddingRuntime.Services.Background;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class DreamEventConsumerTests
{
    private sealed class Factory<T>(Func<T> create) : IDbContextFactory<T> where T : DbContext
    {
        public T CreateDbContext() => create();
    }

    [TestMethod]
    public async Task PollCataloguesLocallyAndRestrictsHistoricalSources()
    {
        await using var p = new SqliteConnection("DataSource=:memory:");
        await using var l = new SqliteConnection("DataSource=:memory:");
        await p.OpenAsync();
        await l.OpenAsync();
        var platform = new Factory<PlatformDbContext>(() => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(p).Options));
        var library = new Factory<MemoryLibraryDbContext>(() => new(new DbContextOptionsBuilder<MemoryLibraryDbContext>().UseSqlite(l).Options));
        await using var db = platform.CreateDbContext();
        await using var ledger = library.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await ledger.Database.EnsureCreatedAsync();
        var owner = await MemoryCatalog.OwnerAsync(ledger, "ws", "a", default);
        var book = new PuddingMemoryEngine.Entities.BookEntity { LibraryId = owner.LibraryId, Title = "原始笔记" };
        ledger.Books.Add(book);
        ledger.Chapters.Add(new PuddingMemoryEngine.Entities.ChapterEntity { BookId = book.BookId, Title = "fact",
            AgentInstanceId = "a", Importance = .7, Content = "长期约定：桌面界面的标题使用简体中文。已提交修复。" });
        await ledger.SaveChangesAsync();
        var consumer = new DreamEventConsumer(platform, library, null!, NullLogger<DreamEventConsumer>.Instance);
        await consumer.PollAsync(false, default);
        await consumer.PollAsync(false, default);
        Assert.AreEqual(1, await ledger.DreamRuns.CountAsync());
        var note = await ledger.Chapters.AsNoTracking().SingleAsync(c => c.Status == "active");
        Assert.IsFalse(note.Content.Contains("已提交"));
        var controller = new MemoryMaterialsController(library);
        async Task<int> Count(string ws, string agent)
        {
            var result = (OkObjectResult)await controller.Read(ws, agent, default, q: "已提交", noteId: note.ChapterId);
            return JsonSerializer.SerializeToElement(result.Value).GetProperty("total").GetInt32();
        }
        Assert.AreEqual(1, await Count("ws", "a"));
        Assert.AreEqual(0, await Count("ws", "b"));
        Assert.AreEqual(0, await Count("other", "a"));
    }

    [TestMethod]
    public async Task SwitchCompactAndRestartShareWindowAndOnlyExposeUserEvidence()
    {
        await using var p = new SqliteConnection("DataSource=:memory:");
        await using var m = new SqliteConnection("DataSource=:memory:");
        await using var l = new SqliteConnection("DataSource=:memory:");
        await p.OpenAsync();
        await m.OpenAsync();
        await l.OpenAsync();
        var platform = new Factory<PlatformDbContext>(() => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(p).Options));
        var jobs = new Factory<MemoryDbContext>(() => new(new DbContextOptionsBuilder<MemoryDbContext>().UseSqlite(m).Options));
        var library = new Factory<MemoryLibraryDbContext>(() => new(new DbContextOptionsBuilder<MemoryLibraryDbContext>().UseSqlite(l).Options));
        await using var db = platform.CreateDbContext();
        await using var queueDb = jobs.CreateDbContext();
        await using var libraryDb = library.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await queueDb.Database.EnsureCreatedAsync();
        await libraryDb.Database.EnsureCreatedAsync();
        var queue = new SubconsciousJobQueue(jobs, NullLogger<SubconsciousJobQueue>.Instance);
        DreamEventConsumer Consumer() => new(platform, library, queue, NullLogger<DreamEventConsumer>.Instance);
        await Consumer().PollAsync(false, default);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var (kind, producer, session, seq) in new[]
                 { ("SessionSwitched", "session.main", "new", 1), ("ContextCompacted", "runtime.compaction", "old", 2) })
        {
            db.EventOutbox.Add(new OutboxEventEntity { StreamId = "ws", WorkspaceId = "ws", Sequence = seq,
                Kind = kind, Producer = producer, BusinessRef = kind, EventId = kind, OccurredAtUnixMs = now,
                PayloadRef = $"conversation/{session}/{seq}" });
            db.ConversationEvents.Add(new ConversationEventEntity { ConversationId = session, Sequence = seq,
                WorkspaceId = "ws", ProducerComponent = producer, EventId = kind, AgentId = "a",
                Payload = """{"sourceSessionId":"old","newSessionId":"new"}""" });
        }
        foreach (var (role, content) in new[] { ("user", "hello"), ("assistant", "echo"), ("user", "password=example") })
            db.ChatMessages.Add(new ChatMessageEntity { WorkspaceId = "ws", AgentInstanceId = "a", SessionId = "old",
                Role = role, Content = content, CreatedAt = now, MessageId = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        await Consumer().PollAsync(false, default);
        await Consumer().PollAsync(true, default);
        var item = await queueDb.SubconsciousJobs.AsNoTracking().SingleAsync();
        Assert.IsFalse(item.PayloadJson.Contains("hello"));
        var request = await queue.FindLatestAsync(new() { IdempotencyKey = item.IdempotencyKey });
        var source = Consumer();
        Assert.AreEqual("hello", (await source.ReadAsync(request!.Job, default)).Single().Text);
        Assert.IsEmpty(await source.ReadAsync(request.Job with { AgentId = "other" }, default));

        var options = Options.Create(new SubconsciousOptions { EnableWorker = true });
        var controller = new AutoDreamApiController(new AutoDreamService(library, null!,
            NullLogger<AutoDreamService>.Instance), source, jobs, library, platform,
            new SubconsciousRuntimeControlService(queue, options), options, null!);
        var result = (OkObjectResult)await controller.Status("ws", "a", default);
        Assert.AreEqual("queued", JsonSerializer.SerializeToElement(result.Value).GetProperty("state").GetString());
        var other = (OkObjectResult)await controller.Status("ws", "b", default);
        Assert.AreEqual("idle", JsonSerializer.SerializeToElement(other.Value).GetProperty("state").GetString());

        libraryDb.DreamPlans.Add(new DreamPlan { WorkspaceId = "ws", AgentId = "a", RequestKey = "internal",
            Mode = "session", Trigger = "SessionSwitched", Changes = [new DreamChange { Kind = "create",
                Title = "title", Before = "", After = "note", Evidence = "user", Reason = "requested",
                Stamp = "internal", Decisions = [new DreamDecision { Action = "reject", Actor = "admin" }] }] });
        await libraryDb.SaveChangesAsync();
        var history = (OkObjectResult)await controller.History("ws", "a", 0, default);
        var payload = JsonSerializer.SerializeToElement(history.Value, JsonSerializerOptions.Web);
        var change = payload[0].GetProperty("changes")[0];
        Assert.IsFalse(payload[0].TryGetProperty("requestKey", out _));
        Assert.IsFalse(change.TryGetProperty("stamp", out _));
        Assert.AreEqual("reject", change.GetProperty("decisions")[0].GetProperty("action").GetString());
        var foreign = (OkObjectResult)await controller.History("ws", "b", 0, default);
        Assert.AreEqual(0, JsonSerializer.SerializeToElement(foreign.Value).GetArrayLength());

        // A second switch with a new user message only delivers the delta.
        db.ChatMessages.Add(new ChatMessageEntity { WorkspaceId = "ws", AgentInstanceId = "a", SessionId = "old",
            Role = "user", Content = "another", CreatedAt = now + 1, MessageId = "later" });
        db.EventOutbox.Add(new OutboxEventEntity { StreamId = "ws", WorkspaceId = "ws", Sequence = 3,
            Kind = "SessionSwitched", Producer = "session.main", BusinessRef = "next", EventId = "next",
            OccurredAtUnixMs = now + 2, PayloadRef = "conversation/new/3" });
        db.ConversationEvents.Add(new ConversationEventEntity { ConversationId = "new", Sequence = 3,
            WorkspaceId = "ws", ProducerComponent = "session.main", EventId = "next", AgentId = "a",
            Payload = """{"sourceSessionId":"old","newSessionId":"new"}""" });
        await db.SaveChangesAsync();
        await Consumer().PollAsync(false, default);
        var next = await queueDb.SubconsciousJobs.AsNoTracking().SingleAsync(x => x.JobId != item.JobId);
        var delta = await queue.FindLatestAsync(new() { IdempotencyKey = next.IdempotencyKey });
        Assert.AreEqual("another", (await source.ReadAsync(delta!.Job, default)).Single().Text);
    }
}
