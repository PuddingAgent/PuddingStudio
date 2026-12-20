using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class CliSessionUsageTests
{
    private readonly SqliteConnection connection = new("DataSource=:memory:");
    private PlatformDbContext db = null!;
    private int sequence;

    [TestInitialize]
    public async Task Setup()
    {
        await connection.OpenAsync();
        db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    private async Task Record(string payload, string session = "s")
    {
        db.ConversationEvents.Add(new ConversationEventEntity
        {
            WorkspaceId = "w", ConversationId = session, Sequence = ++sequence, EventId = $"e{sequence}", TurnId = "turn",
            Type = ConversationEventTypes.UsageRecorded, TraceId = "trace", RunId = "run", Payload = payload,
            OccurredAt = "2026-12-12T00:00:00Z"
        });
        await db.SaveChangesAsync();
    }

    private Task<CliSessionUsage?> Latest(params int[] limits) => CliSessionUsage.ReadAsync(db, "w", "s",
        () => limits.Select(n => new LlmModelInfo { ModelId = "m", MaxContextTokens = n }).ToList(), default);

    [TestMethod]
    public async Task OldReceiptPreservesCacheWithoutInventingOccupancy()
    {
        Assert.IsNull(await Latest());
        await Record("""{"profileId":"studio.cli","providerId":"cli:dsh","usage":{"inputTokens":80,"cacheReadTokens":60,"inputIncludesCache":true}}""");
        await Record("""{"aggregateOfSubAgent":true}""");
        await Record("{}", "other");
        Assert.IsNull(await CliSessionUsage.ReadAsync(db, "another", "s", () => [], default));
        var result = await Latest(9000);
        Assert.IsNotNull(result);
        Assert.AreEqual(.75, result.CacheHitRatio);
        Assert.AreEqual(80L, result.InputTokens);
        Assert.IsNull(result.ContextUsedTokens);
        Assert.IsNull(result.ContextWindowTokens);
        await Record("""{"providerId":"api","usage":{"inputTokens":123}}""");
        Assert.IsNull(await Latest());
    }

    [TestMethod]
    public async Task LatestNativeWindowWinsAndReportedZeroIsPreserved()
    {
        await Record("""{"profileId":"studio.cli","providerId":"cli:antigravity","modelId":"m","usage":{"inputTokens":10,"cacheReadTokens":0,"inputIncludesCache":true,"contextWindowTokens":8000,"contextUsedTokens":42,"contextSource":"cli"}}""");
        var result = await Latest(9000);
        Assert.IsNotNull(result);
        Assert.AreEqual(0d, result.CacheHitRatio);
        Assert.AreEqual(42L, result.ContextUsedTokens);
        Assert.AreEqual(8000L, result.ContextWindowTokens);
        Assert.IsFalse(result.WindowEstimated);
    }

    [TestMethod]
    public async Task OnlyUnambiguousModelCapacityCanSupplyAnEstimate()
    {
        await Record("""{"profileId":"studio.cli","providerId":"cli:dsh","modelId":"m","usage":{"inputTokens":300,"cacheReadTokens":200,"inputIncludesCache":false,"contextUsedTokens":72,"contextSource":"request"}}""");
        Assert.IsNull((await Latest(8000, 9000))!.ContextWindowTokens);
        var result = await Latest(8000, 8000);
        Assert.IsNotNull(result);
        Assert.IsTrue(result.WindowEstimated);
        Assert.AreEqual(8000L, result.ContextWindowTokens);
        Assert.AreEqual(72L, result.ContextUsedTokens);
        Assert.IsNull(result.CacheHitRatio);
    }

    [TestMethod]
    public async Task BadCountersAndUnrelatedOrMalformedReceiptsDoNotLeakPreviousValues()
    {
        await Record("""{"profileId":"studio.cli","providerId":"cli:codex","usage":{"inputTokens":20,"cacheReadTokens":21,"inputIncludesCache":true,"contextUsedTokens":-1,"contextSource":"text"}}""");
        Assert.IsNull((await Latest())!.CacheHitRatio);
        Assert.IsNull((await Latest())!.ContextUsedTokens);
        await Record("""{"providerId":"cli:dsh","usage":{"inputTokens":20}}""");
        Assert.IsNull(await Latest());
        await Record("{");
        Assert.IsNull(await Latest());
    }
}
