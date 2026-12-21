using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatformTests.Services;

[TestClass, TestCategory("Component.PuddingPlatform")]
public sealed class SessionBootstrapQueryServiceTests
{
    private readonly Mock<ISessionProjectionStore> _projection = new();
    private readonly Mock<IConversationEventStore> _events = new();
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private PlatformDbContext _db = null!;
    private SessionBootstrapQueryService _query = null!;
    private readonly ProjectionWaitClock _clock = new();

    [TestInitialize]
    public async Task Setup()
    {
        await _connection.OpenAsync();
        _db = new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _query = new(_projection.Object, _events.Object, _db, Mock.Of<IContextCompactionService>(),
            _clock, NullLogger<SessionBootstrapQueryService>.Instance);
        _events.Setup(s => s.GetBoundsAsync("chat", default)).ReturnsAsync(new EventBounds(1, 3));
        _events.Setup(s => s.ReadBackwardAsync("chat", long.MaxValue, 500, default))
            .ReturnsAsync(new EventPage([Fact(3, ConversationEventTypes.TurnFailed), Fact(2, "subagent.run.started"),
                Fact(1, ConversationEventTypes.ContextCompactionStarted)], null, false));
        _events.Setup(s => s.ReadByTypePrefixBackwardAsync("chat", "subagent.", long.MaxValue, 500, default))
            .ReturnsAsync(new EventPage([Fact(2, "subagent.run.started")], null, false));
    }

    [TestCleanup]
    public void Cleanup()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static ConversationEvent Fact(int seq, string type) => new()
    {
        EventId = $"event{seq}", ConversationId = "chat", WorkspaceId = "ws", Type = type,
        TurnId = "turn", MessageId = "msg", CommandId = "cmd", RunId = "run", Sequence = seq,
        SchemaVersion = 2, OccurredAt = DateTimeOffset.UnixEpoch, CommittedAt = DateTimeOffset.UnixEpoch,
        Payload = JsonSerializer.SerializeToElement(new { errorCode = "failed", data = seq }),
    };

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    [TestMethod]
    public async Task BothBootstrapListsAndPageAndSse_IdenticalPublicFields()
    {
        _projection.Setup(s => s.GetProjectedCursorAsync("chat", default)).ReturnsAsync(4);
        var first = Fact(1, ConversationEventTypes.ContextCompactionStarted);
        var second = Fact(2, "subagent.run.started");
        _events.Setup(s => s.ReadForwardAsync("chat", 0, null, 50, default))
            .ReturnsAsync(new EventPage([first, second], null, false));
        var controller = new SessionEventsController(null!, null!, _projection.Object, null!, null!, null!, null!,
            _db, null!, null!, null!, _events.Object, null!, null!, NullLogger<SessionEventsController>.Instance, _query);
        var page = Json(((OkObjectResult)await controller.GetEvents("chat", null)).Value).GetProperty("events");
        var snapshot = Json(((OkObjectResult)await controller.GetConversationBootstrap("chat")).Value);
        Assert.AreEqual(3, snapshot.GetProperty("snapshotCursor").GetInt64());
        Assert.AreEqual("failed", snapshot.GetProperty("turns")[0].GetProperty("status").GetString());
        foreach (var (index, fact, list) in new[] { (0, first, "lifecycleEvents"), (1, second, "subAgentEvents") })
        {
            var expected = Json(new
            {
                fact.EventId, fact.ConversationId, fact.Sequence, fact.Type, fact.SchemaVersion,
                fact.CommandId, fact.TurnId, fact.RunId, fact.MessageId, fact.OccurredAt, fact.Payload,
            });
            Assert.IsTrue(JsonElement.DeepEquals(expected, page[index]));
            Assert.IsTrue(JsonElement.DeepEquals(expected, snapshot.GetProperty(list)[0]));
            foreach (var replay in new[] { true, false })
            {
                var response = new DefaultHttpContext().Response;
                using var memory = new MemoryStream();
                response.Body = memory;
                var envelope = SessionEventStreamService.ToEnvelope(fact) with { ConversationId = null, IsReplay = replay };
                await SessionEventsController.WriteEnvelopeAsSseAsync(response, envelope, "chat", NullLogger.Instance, default);
                var lines = System.Text.Encoding.UTF8.GetString(memory.ToArray()).Split('\n');
                Assert.AreEqual($"id: {fact.Sequence}", lines[0]);
                Assert.AreEqual($"event: {fact.Type}", lines[1]);
                var data = JsonSerializer.Deserialize<JsonElement>(lines[2][6..]);
                Assert.AreEqual(replay, data.GetProperty("replay").GetBoolean());
                Assert.HasCount(12, data.EnumerateObject().ToArray());
                foreach (var field in expected.EnumerateObject())
                    Assert.IsTrue(JsonElement.DeepEquals(field.Value, data.GetProperty(field.Name)), field.Name);
            }
        }
    }

    [TestMethod]
    public async Task ClockControlsBoundedWait_UsesCheckpointAndPreservesZeroHeadFallback()
    {
        _projection.SetupSequence(s => s.GetProjectedCursorAsync("chat", default))
            .ReturnsAsync(1L).ReturnsAsync(2L).ReturnsAsync(2L);
        var snapshot = Json(await _query.QueryAsync("chat", 10, 50, default));
        Assert.AreEqual(2, snapshot.GetProperty("snapshotCursor").GetInt64());
        Assert.AreEqual(1, _clock.Delays);
        _events.Setup(s => s.GetBoundsAsync("chat", default)).ThrowsAsync(new IOException());
        Assert.AreEqual(0, Json(await _query.QueryAsync("chat", 10, 50, default)).GetProperty("snapshotCursor").GetInt64());
        _events.Setup(s => s.GetBoundsAsync("chat", default)).ThrowsAsync(new OperationCanceledException());
        _projection.Setup(s => s.GetProjectedCursorAsync("chat", default)).ReturnsAsync(1);
        await Assert.ThrowsAsync<OperationCanceledException>(() => _query.QueryAsync("chat", 10, 50, default));
    }

    private sealed class ProjectionWaitClock : TimeProvider
    {
        public int Delays { get; private set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(50 * Delays);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays++;
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }
}
