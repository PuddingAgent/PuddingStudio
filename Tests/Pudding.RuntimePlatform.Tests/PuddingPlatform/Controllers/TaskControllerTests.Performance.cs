using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    // Count both EF reads and direct SqliteCommand reads. Never retain or log statement text.
    private sealed class ReadCounter : DbConnectionInterceptor
    {
        public int Reads;

        public override DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection result)
        {
            result.StateChange += (_, change) =>
            {
                if (change.CurrentState != ConnectionState.Open) return;
                SQLitePCL.raw.sqlite3_trace(((SqliteConnection)result).Handle, (object _, string sql) =>
                {
                    if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref Reads);
                }, this);
            };
            return result;
        }
    }

    private sealed class FrameBuffer(int expectedFrames, CancellationTokenSource stop) : MemoryStream
    {
        public int Frames { get; private set; }
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            if (++Frames == expectedFrames) stop.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
    }

    [TestMethod]
    public async Task Watch_SharedReadsRespectCursorWorkspaceExpiryAndLastDisconnect()
    {
        var clock = new ManualClock();
        var feed = new TaskWatchFeed(_dbFactory, clock);
        var task = await CreateTaskAsync();
        using var first = feed.Subscribe(WorkspaceId);
        using var second = feed.Subscribe(WorkspaceId);
        using var other = feed.Subscribe("another");
        var page = await first.ReadAsync(0, default);
        Assert.HasCount(1, page);
        Assert.AreSame(page, await second.ReadAsync(0, default));
        Assert.IsEmpty(await other.ReadAsync(0, default));
        var tail = await first.ReadAsync(page[0].Id, default);
        Assert.IsEmpty(tail);
        first.Dispose();
        Assert.AreSame(tail, await second.ReadAsync(page[0].Id, default));
        await PatchToVersion2Async(task.TaskId);
        clock.Now += clock.TimestampFrequency;
        var fresh = await second.ReadAsync(page[0].Id, default);
        Assert.HasCount(1, fresh);
        Assert.AreEqual(2L, fresh[0].Sequence);
        second.Dispose();
        using var reopened = feed.Subscribe(WorkspaceId);
        Assert.AreNotSame(fresh, await reopened.ReadAsync(page[0].Id, default));
    }

    [TestMethod]
    public async Task Watch_EventsOnly_ReplaysMultiplePagesAfterHeaderWithoutGaps()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        const int count = TaskWatchFeed.PageSize + 2;
        for (var i = 1; i <= count; i++)
            db.TaskEvents.Add(new TaskEventEntity
            {
                WorkspaceId = WorkspaceId, TaskId = "removed", EventId = $"e{i}",
                EventType = TaskEventType.TaskUpdated, Sequence = i, CreatedAtUtc = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();
        var ids = await db.TaskEvents.OrderBy(e => e.Id).Select(e => e.Id).ToListAsync();
        var api = CreateController();
        api.Request.Headers["Last-Event-ID"] = ids[0].ToString();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var body = new FrameBuffer(count, stop);
        api.Response.Body = body;
        await api.Watch(WorkspaceId, null, stop.Token, eventsOnly: true);
        var stream = System.Text.Encoding.UTF8.GetString(body.ToArray());
        CollectionAssert.AreEqual(ids.Skip(1).Select(id => $"id: {id}").ToArray(),
            stream.Split('\n').Where(l => l.StartsWith("id: ")).ToArray());
    }

    [TestMethod]
    public async Task TaskReadBudget_WatchAndUpdate()
    {
        const int count = 32;
        var counter = new ReadCounter();
        _dbFactory = new PlatformDbContextFactory(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_testRoot, "platform.db")};Pooling=False")
            .AddInterceptors(counter).Options);
        _store = new SqliteWorkspaceTaskStore(_dbFactory);
        _service = new TaskCommandService(_store, _dbFactory);
        var api = CreateController(userId: "owner");
        var ids = new List<string>();
        for (var i = 0; i < count; i++) ids.Add((await CreateTaskAsync($"item {i}")).TaskId);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var body = new FrameBuffer(count + 1, stop);
        api.Response.Body = body;
        counter.Reads = 0;
        var timer = Stopwatch.StartNew();
        await api.Watch(WorkspaceId, 0, stop.Token);
        Console.WriteLine($"watch {count}: {counter.Reads} SELECT, {timer.ElapsedMilliseconds} ms, {body.Length} bytes");
        Assert.AreEqual(count + 1, body.Frames);
        Assert.IsGreaterThan(0, counter.Reads);
        Assert.IsLessThanOrEqualTo(12, counter.Reads);
        var full = System.Text.Encoding.UTF8.GetString(body.ToArray());
        StringAssert.Contains(full, "event: task.snapshot");
        StringAssert.Contains(full, "\"Task\":{");

        using var leanStop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var lean = new FrameBuffer(count + 1, leanStop);
        api.Response.Body = lean;
        counter.Reads = 0;
        timer.Restart();
        await api.Watch(WorkspaceId, 0, leanStop.Token, eventsOnly: true);
        Console.WriteLine($"events {count}: {counter.Reads} SELECT, {timer.ElapsedMilliseconds} ms, {lean.Length} bytes");
        Assert.AreEqual(1, counter.Reads);
        var stream = System.Text.Encoding.UTF8.GetString(lean.ToArray());
        Assert.DoesNotContain("task.snapshot", stream);
        Assert.DoesNotContain("item 0", stream);
        CollectionAssert.AreEqual(full.Split('\n').Where(l => l.StartsWith("id: ")).ToArray(),
            stream.Split('\n').Where(l => l.StartsWith("id: ")).ToArray());

        counter.Reads = 0;
        timer.Restart();
        var status = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto
        {
            TaskIds = ids, Status = "Ready", ExpectedVersions = ids.ToDictionary(id => id, _ => 1)
        });
        Console.WriteLine($"status {count}: {counter.Reads} SELECT, {timer.ElapsedMilliseconds} ms");
        var statusOk = Assert.IsInstanceOfType<OkObjectResult>(status.Result);
        Assert.AreEqual(count, Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(statusOk.Value).SucceededCount);
        // One read of current data, then transactional CAS, assignment and sequence checks,
        // then the committed task. No extra pre-read or full DTO projection per request.
        Assert.IsLessThanOrEqualTo(count * 5, counter.Reads);

        counter.Reads = 0;
        timer.Restart();
        var response = await api.BatchUpdate(WorkspaceId, new BatchTaskUpdateDto { TaskIds = ids, Priority = "p1" });
        Console.WriteLine($"batch {count}: {counter.Reads} SELECT, {timer.ElapsedMilliseconds} ms");
        Assert.IsLessThanOrEqualTo(count * 3 + 1, counter.Reads);
        var ok = Assert.IsInstanceOfType<OkObjectResult>(response.Result);
        Assert.AreEqual(count, Assert.IsInstanceOfType<BatchTaskUpdateResultDto>(ok.Value).SucceededCount);
    }
}
