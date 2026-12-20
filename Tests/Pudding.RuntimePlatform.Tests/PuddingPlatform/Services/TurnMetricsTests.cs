using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using static PuddingCode.Platform.ConversationEventTypes;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class TurnMetricsTests
{
    [TestMethod]
    public async Task Metrics_UseExactInvocationKeysAndOnlyFullyPricedTurns()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var sequence = 0;
        void Add(string turn, string type, string payload = "{}", string session = "s") =>
            db.ConversationEvents.Add(new ConversationEventEntity
            {
                ConversationId = session, Sequence = ++sequence, EventId = $"event{sequence}", TurnId = turn,
                Type = type, TraceId = "trace", RunId = turn, Payload = payload,
                OccurredAt = type == TurnStarted ? "2026-01-01T12:00:00Z" : "2026-01-01T12:00:04Z"
            });
        void Bill(string id, decimal amount) => db.TokenUsageEvents.Add(new TokenUsageEventEntity
        {
            SessionId = "s", SourceId = id, SourceType = "agent_llm", ProviderId = "p", ModelId = "m",
            PromptTokens = 100, CacheMissTokens = 100, CompletionTokens = 20, TotalTokens = 120,
            InputCost = amount / 2, OutputCost = amount / 2, TotalCost = amount
        });
        const string first = """{"usage":{"promptTokens":100,"completionTokens":20},"providerId":"p","modelId":"m","invocationIndex":1}""";
        const string second = """{"usage":{"promptTokens":100,"completionTokens":20,"totalTokens":120},"providerId":"p","modelId":"m","invocationIndex":2}""";
        Add("a", TurnStarted, """{"providerId":"p","modelId":"m","modelName":"DeepSeek V4.1 Flash"}""");
        Add("a", UsageRecorded, first);
        Add("a", ToolCallRequested);
        Add("a", ToolCallCompleted);
        Add("a", UsageRecorded, second);
        Bill($"event{sequence}", 0.002m);
        Bill("s:trace:a:1", 0.001m);
        Bill("s:trace:other:1", 99m);
        Add("a", TurnCompleted, """{"timings":{"modelCalls":2,"providerTtftMs":287,"completedMs":3960}}""");
        Add("b", TurnStarted);
        Add("b", UsageRecorded, first);
        Add("b", UsageRecorded, second);
        Add("b", TurnCompleted);
        Bill("s:trace:b:1", 1m);
        Bill("s:trace:b:2", 0m);
        Add("c", UsageRecorded, first);
        Add("c", TurnCompleted, """{"timings":{"modelCalls":2}}""");
        Bill("s:trace:c:1", 1m);
        Add("d", TurnCompleted, session: "other");
        Add("active", TurnStarted);
        Add("excluded", TurnCompleted);
        Add("cli", TurnStarted, """{"executionProvider":"cli:antigravity"}""");
        Add("cli", UsageRecorded, """{"usage":{"inputTokens":45},"providerId":"cli:antigravity","modelId":"gemini","modelName":"Gemini 4"}""");
        Add("cli", UsageRecorded, """{"providerId":"other","modelId":"child","aggregateOfSubAgent":true}""");
        Add("cli", TurnCompleted);
        Add("old", TurnStarted, """{"executionProvider":"cli:codex"}""");
        Add("old", TurnCompleted);
        Add("no-usage", TurnStarted, """{"providerId":"api1","modelId":"vendor/model"}""");
        Add("no-usage", TurnCompleted);
        await db.SaveChangesAsync();

        var rows = await new TokenCostService(db).GetTurnMetricsAsync("s", ["a", "b", "c", "d", "active", "cli", "old", "no-usage"], default);
        Assert.HasCount(6, rows);
        var cli = rows.Single(x => x.TurnId == "cli");
        Assert.AreEqual(("cli:antigravity", "gemini", "Gemini 4"), (cli.ProviderId, cli.ModelId, cli.ModelName));
        Assert.IsNull(cli.Price);
        var old = rows.Single(x => x.TurnId == "old");
        Assert.AreEqual("cli:codex", old.ProviderId);
        Assert.IsNull(old.ModelId);
        Assert.AreEqual("vendor/model", rows.Single(x => x.TurnId == "no-usage").ModelId);
        var a = rows.Single(x => x.TurnId == "a");
        Assert.AreEqual(("p", "m", "DeepSeek V4.1 Flash"), (a.ProviderId, a.ModelId, a.ModelName));
        Assert.AreEqual(287L, a.ProviderTtftMs);
        Assert.AreEqual(3960L, a.TotalDurationMs);
        Assert.AreEqual(1, a.ToolCount);
        Assert.AreEqual(240L, a.TotalTokens);
        Assert.AreEqual(200L, a.PromptTokens);
        Assert.AreEqual(40L, a.CompletionTokens);
        Assert.AreEqual("CNY", a.Price?.Currency);
        Assert.AreEqual(0.003m, a.Price?.Total);
        var b = rows.Single(x => x.TurnId == "b");
        Assert.IsNull(b.ProviderTtftMs);
        Assert.AreEqual(4000L, b.TotalDurationMs);
        Assert.AreEqual(0, b.ToolCount);
        Assert.AreEqual(240L, b.TotalTokens);
        Assert.AreEqual(1, b.PricedCalls);
        Assert.IsNull(b.Price);
        var c = rows.Single(x => x.TurnId == "c");
        Assert.IsNull(c.TotalTokens);
        Assert.IsNull(c.Price);
        Assert.IsNull(c.TotalDurationMs);
    }
}
