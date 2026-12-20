using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class TokenUsageRebuildServiceTests
{
    [TestMethod]
    public async Task RebuildAsync_RebuildsMonthlyStatsFromNonConversationUsageEvents()
    {
        await using var scope = await CreateScopeAsync();
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            db.TokenUsageEvents.Add(CreateLedgerEvent(
                sourceType: "subconscious_memory",
                sourceId: "m1",
                providerId: "deepseek",
                modelId: "deepseek-chat"));
            await db.SaveChangesAsync();
        }

        var result = await CreateService(scope).RebuildAsync("2026-06");

        await using var verifyDb = await scope.Factory.CreateDbContextAsync();
        var stats = await verifyDb.TokenUsageStats.SingleAsync();
        Assert.AreEqual(0, result.EventsDeleted);
        Assert.AreEqual("2026-06", stats.YearMonth);
        Assert.AreEqual("deepseek", stats.ProviderId);
        Assert.AreEqual("deepseek-chat", stats.ModelId);
        Assert.AreEqual(1000, stats.PromptTokens);
        Assert.AreEqual(200, stats.CompletionTokens);
        Assert.AreEqual(1, stats.RequestCount);
    }

    [TestMethod]
    public async Task RebuildAsync_ProjectsAttributedConversationUsageAndIsIdempotent()
    {
        await using var scope = await CreateScopeAsync();
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            db.ConversationEvents.Add(CreateConversationUsageEvent(
                eventId: "usage-event-1",
                payload: """
                    {
                      "usage": {
                        "promptTokens": 1000,
                        "completionTokens": 200,
                        "totalTokens": 1200,
                        "promptCacheHitTokens": 600,
                        "promptCacheMissTokens": 400
                      },
                      "providerId": "moonshot",
                      "profileId": "agent:a1:conscious",
                      "modelId": "kimi-k3",
                      "role": "conscious",
                      "invocationIndex": 1
                    }
                    """));
            await db.SaveChangesAsync();
        }

        var service = CreateService(scope);
        var first = await service.RebuildAsync("2026-06");
        var second = await service.RebuildAsync("2026-06");

        await using var verifyDb = await scope.Factory.CreateDbContextAsync();
        var usageEvent = await verifyDb.TokenUsageEvents.SingleAsync();
        var stats = await verifyDb.TokenUsageStats.SingleAsync();

        Assert.AreEqual(1, first.EventsCreated);
        Assert.AreEqual(1, second.EventsDeleted);
        Assert.AreEqual(1, second.EventsCreated);
        Assert.AreEqual("agent_llm", usageEvent.SourceType);
        Assert.AreEqual("usage-event-1", usageEvent.SourceId);
        Assert.AreEqual("moonshot", usageEvent.ProviderId);
        Assert.AreEqual("kimi-k3", usageEvent.ModelId);
        Assert.AreEqual(1000, stats.PromptTokens);
        Assert.AreEqual(600, stats.CacheHitTokens);
        Assert.AreEqual(1, stats.RequestCount);
    }

    [TestMethod]
    public async Task RebuildAsync_SkipsUnattributedLegacyUsageWithoutDeletingExistingLedgerFacts()
    {
        await using var scope = await CreateScopeAsync();
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            db.ConversationEvents.Add(CreateConversationUsageEvent(
                eventId: "legacy-usage",
                schemaVersion: 1,
                payload: """
                    {
                      "promptTokens": 1000,
                      "completionTokens": 200,
                      "totalTokens": 1200,
                      "promptCacheHitTokens": 600,
                      "promptCacheMissTokens": 400
                    }
                    """));
            db.TokenUsageEvents.Add(CreateLedgerEvent(
                sourceType: "chat_message",
                sourceId: "guessed-row",
                providerId: "default-provider",
                modelId: "default-model"));
            await db.SaveChangesAsync();
        }

        var result = await CreateService(scope).RebuildAsync("2026-06");

        await using var verifyDb = await scope.Factory.CreateDbContextAsync();
        Assert.AreEqual(0, result.EventsDeleted);
        Assert.AreEqual(1, result.UnattributedEventsSkipped);
        Assert.AreEqual(0, result.EventsCreated);
        Assert.AreEqual(1, await verifyDb.TokenUsageEvents.CountAsync());
        Assert.AreEqual(1, await verifyDb.TokenUsageStats.CountAsync());
    }

    [TestMethod]
    public async Task RebuildAsync_ReconstructsOneGatewayFactPerSuccessfulProviderRequest()
    {
        await using var scope = await CreateScopeAsync();
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            db.RuntimeActivities.AddRange(
                CreateGatewayActivity(
                    activityId: "chat-1",
                    operation: "chat",
                    modelId: "deepseek-v4-flash",
                    metadataSuffix: """
                        ,"prompt_tokens":"100","completion_tokens":"20","total_tokens":"120","prompt_cache_hit_tokens":"60","prompt_cache_miss_tokens":"40"
                        """),
                CreateGatewayActivity(
                    activityId: "stream-1",
                    operation: "chat_stream",
                    modelId: "deepseek-v4-pro"));
            db.ConversationEvents.Add(CreateConversationUsageEvent(
                eventId: "gateway-usage-1",
                payload: """
                    {
                      "usage": {
                        "promptTokens": 1000,
                        "completionTokens": 200,
                        "totalTokens": 1200,
                        "promptCacheHitTokens": 600,
                        "promptCacheMissTokens": 400
                      },
                      "providerId": "deepseek",
                      "profileId": "agent:agent-1:conscious",
                      "modelId": "deepseek-v4-pro",
                      "role": "conscious",
                      "invocationIndex": 1
                    }
                    """,
                conversationId: "session-1"));
            db.LlmGatewayUsageEvents.Add(new LlmGatewayUsageEventEntity
            {
                SourceId = "llm:direct-chat-1",
                Operation = "chat",
                WorkspaceId = "workspace-1",
                SessionId = "session-1",
                AgentTemplateId = "agent-1",
                ProviderId = "deepseek",
                ModelId = "deepseek-v4-flash",
                OccurredAtUtc = DateTimeOffset.Parse("2026-06-03T08:00:00+00:00"),
                YearMonth = "2026-06",
                PromptTokens = 100,
                CompletionTokens = 20,
                TotalTokens = 120,
                CacheHitTokens = 60,
                CacheMissTokens = 40,
                CreatedAtUtc = DateTimeOffset.Parse("2026-06-03T08:00:01+00:00"),
            });
            await db.SaveChangesAsync();
        }

        var service = CreateService(scope);
        var first = await service.RebuildAsync("2026-06");
        var second = await service.RebuildAsync("2026-06");

        await using var verifyDb = await scope.Factory.CreateDbContextAsync();
        var events = await verifyDb.LlmGatewayUsageEvents
            .OrderBy(e => e.Operation)
            .ToListAsync();

        Assert.AreEqual(2, first.GatewayActivitiesScanned);
        Assert.AreEqual(1, first.GatewayEventsCreated);
        Assert.AreEqual(0, first.GatewayFactsSkipped);
        Assert.AreEqual(1, second.GatewayEventsDeleted);
        Assert.AreEqual(1, second.GatewayEventsCreated);
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(1320, events.Sum(e => e.TotalTokens));
        Assert.AreEqual(1, events.Count(e => e.Operation == "chat"));
        Assert.AreEqual(1, events.Count(e => e.Operation == "chat_stream"));
        Assert.AreEqual(1, events.Count(e => e.SourceId == "llm:direct-chat-1"));
        Assert.AreEqual(1, events.Count(e => e.SourceId.StartsWith("runtime-activity:", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task OfficialFlash_ChatAndGatewayUsePerCallTime_AndOldReceiptsAreReadOnly()
    {
        await using var scope = await CreateScopeAsync();
        var config = TokenUsageRatesTests.Config();
        var normalizer = new TokenUsageNormalizer();
        var gateway = new LlmGatewayUsageRecorder(scope.Factory, normalizer, config,
            NullLogger<LlmGatewayUsageRecorder>.Instance);
        var services = new ServiceCollection();
        services.AddScoped(_ => scope.Factory.CreateDbContext());
        await using var provider = services.BuildServiceProvider();
        var recorder = new TokenUsageRecorder(provider.GetRequiredService<IServiceScopeFactory>(), normalizer,
            NullLogger<TokenUsageRecorder>.Instance, llmConfigService: config);
        var first = new TokenUsageDto { PromptTokens = 137415, CompletionTokens = 109, TotalTokens = 137524,
            PromptCacheHitTokens = 32256, PromptCacheMissTokens = 105159 };
        var second = new TokenUsageDto { PromptTokens = 139880, CompletionTokens = 133, TotalTokens = 140013,
            PromptCacheHitTokens = 137472, PromptCacheMissTokens = 2408 };
        const string model = "deepseek-flash";
        var weekend = DateTimeOffset.Parse("2026-12-12T08:43:59Z");
        var friday = DateTimeOffset.Parse("2026-12-11T09:59:59Z");
        var sequence = 0;
        await using var db = await scope.Factory.CreateDbContextAsync();
        async Task AddCall(string turn, int index, TokenUsageDto usage, DateTimeOffset at)
        {
            var id = $"{turn}-{index}";
            await recorder.RecordRequiredAsync(usage, "agent_llm", id, "workspace-1", "conversation-1",
                "deepseek", model, occurredAtUtc: at);
            await gateway.RecordRequiredAsync(usage, id, "chat", "workspace-1", "conversation-1",
                "agent-1", "deepseek", model, at);
            var payload = JsonSerializer.Serialize(new { providerId = "deepseek", modelId = model, usage, invocationIndex = index },
                JsonSerializerOptions.Web);
            var ev = CreateConversationUsageEvent(id, payload);
            ev.Sequence = ++sequence;
            ev.TurnId = turn;
            ev.OccurredAt = at.ToString("O");
            db.ConversationEvents.Add(ev);
            if (index == 2)
            {
                var done = CreateConversationUsageEvent(turn + "-done", "{}");
                done.Sequence = ++sequence;
                done.TurnId = turn;
                done.Type = ConversationEventTypes.TurnCompleted;
                db.ConversationEvents.Add(done);
            }
        }
        await AddCall("weekend", 1, first, weekend);
        await AddCall("weekend", 2, second, weekend.AddSeconds(3));
        await AddCall("boundary", 1, first, friday);
        await AddCall("boundary", 2, second, friday.AddSeconds(3));
        await db.SaveChangesAsync();

        var amounts = new Dictionary<string, decimal>
        {
            ["weekend-1"] = 0.10624012m, ["weekend-2"] = 0.00568944m,
            ["boundary-1"] = 0.21248024m, ["boundary-2"] = 0.00568944m
        };
        var journal = await db.TokenUsageEvents.ToListAsync();
        Assert.HasCount(4, journal);
        foreach (var row in journal) Assert.AreEqual(amounts[row.SourceId], row.TotalCost);
        var gatewayRows = await db.LlmGatewayUsageEvents.ToListAsync();
        Assert.HasCount(4, gatewayRows);
        foreach (var row in gatewayRows) Assert.AreEqual(amounts[row.SourceId], row.TotalCost);
        Assert.AreEqual(amounts.Values.Sum(), (await db.TokenUsageStats.SingleAsync()).TotalCost);

        // Simulate a pre-fix receipt next to one already discounted.
        var old = journal.Single(x => x.SourceId == "weekend-1");
        old.InputCost *= 2;
        old.CacheHitCost *= 2;
        old.OutputCost *= 2;
        old.TotalCost *= 2;
        await db.SaveChangesAsync();
        var rows = await new TokenCostService(db, config)
            .GetTurnMetricsAsync("conversation-1", ["weekend", "boundary"], default);
        var receipt = rows.Single(x => x.TurnId == "weekend");
        Assert.AreEqual(277537L, receipt.TotalTokens);
        Assert.AreEqual(new TurnPrice(0.11192956m, 0.107567m, 0.00339456m, 0.000968m), receipt.Price);
        Assert.AreEqual(0.21816968m, rows.Single(x => x.TurnId == "boundary").Price?.Total);
        Assert.AreEqual(0.21248024m, (await db.TokenUsageEvents.AsNoTracking()
            .SingleAsync(x => x.SourceId == "weekend-1")).TotalCost);
    }

    [TestMethod]
    public async Task Rebuild_UsesHistoricalTimesForGatewayAndChat()
    {
        await using var scope = await CreateScopeAsync();
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var activity = CreateGatewayActivity("weekend", "chat", "deepseek-flash", """
                ,"prompt_tokens":"100","completion_tokens":"20","total_tokens":"120","prompt_cache_hit_tokens":"60","prompt_cache_miss_tokens":"40"
                """);
            var usage = CreateConversationUsageEvent("off-peak", """
                {"providerId":"deepseek","modelId":"deepseek-flash","usage":{"promptTokens":100,"completionTokens":20,
                 "totalTokens":120,"promptCacheHitTokens":60,"promptCacheMissTokens":40},"invocationIndex":1}
                """);
            activity.StartedAtUtc = usage.OccurredAt = "2026-12-12T08:43:59Z";
            activity.EndedAtUtc = usage.CommittedAt = "2026-12-12T08:44:02Z";
            db.RuntimeActivities.Add(activity);
            db.ConversationEvents.Add(usage);
            await db.SaveChangesAsync();
        }
        var service = new TokenUsageRebuildService(scope.Factory, new TokenUsageNormalizer(),
            new TokenUsageDailyAggregateService(scope.Factory, NullLogger<TokenUsageDailyAggregateService>.Instance),
            TokenUsageRatesTests.Config(), NullLogger<TokenUsageRebuildService>.Instance);
        for (int pass = 0; pass < 2; pass++)
        {
            var result = await service.RebuildAsync("2026-12");
            Assert.AreEqual(0, result.Errors);
            await using var db = await scope.Factory.CreateDbContextAsync();
            Assert.AreEqual(0.0001212m, (await db.TokenUsageEvents.SingleAsync()).TotalCost);
            Assert.AreEqual(0.0001212m, (await db.LlmGatewayUsageEvents.SingleAsync()).TotalCost);
            Assert.AreEqual(0.0001212m, (await db.TokenUsageStats.SingleAsync()).TotalCost);
        }
    }

    private static TokenUsageRebuildService CreateService(TestScope scope)
        => new(
            scope.Factory,
            new TokenUsageNormalizer(),
            new TokenUsageDailyAggregateService(scope.Factory, NullLogger<TokenUsageDailyAggregateService>.Instance),
            null,
            NullLogger<TokenUsageRebuildService>.Instance);

    private static ConversationEventEntity CreateConversationUsageEvent(
        string eventId,
        string payload,
        int schemaVersion = 2,
        string conversationId = "conversation-1")
        => new()
        {
            ConversationId = conversationId,
            Sequence = 1,
            EventId = eventId,
            WorkspaceId = "workspace-1",
            TurnId = "turn-1",
            CommandId = "command-1",
            RunId = "run-1",
            MessageId = "message-1",
            Type = ConversationEventTypes.UsageRecorded,
            SchemaVersion = schemaVersion,
            Payload = payload,
            OccurredAt = "2026-06-03T08:00:00+00:00",
            CommittedAt = "2026-06-03T08:00:01+00:00",
        };

    private static TokenUsageEventEntity CreateLedgerEvent(
        string sourceType,
        string sourceId,
        string providerId,
        string modelId)
        => new()
        {
            SourceType = sourceType,
            SourceId = sourceId,
            WorkspaceId = "w1",
            SessionId = "s1",
            ProviderId = providerId,
            ModelId = modelId,
            OccurredAtUtc = DateTimeOffset.Parse("2026-06-03T08:00:00Z"),
            YearMonth = "2026-06",
            PromptTokens = 1000,
            CompletionTokens = 200,
            TotalTokens = 1200,
            CacheHitTokens = 600,
            CacheMissTokens = 400,
            CacheEligibleTokens = 1000,
            CacheHitRate = 0.6,
            InputCost = 0.0001m,
            OutputCost = 0.0002m,
            CacheHitCost = 0.0003m,
            TotalCost = 0.0006m,
            CreatedAtUtc = DateTimeOffset.Parse("2026-06-03T08:00:00Z"),
        };

    private static RuntimeActivityEntity CreateGatewayActivity(
        string activityId,
        string operation,
        string modelId,
        string metadataSuffix = "")
        => new()
        {
            ActivityId = activityId,
            TraceId = $"trace-{activityId}",
            CorrelationId = $"correlation-{activityId}",
            SessionId = "session-1",
            WorkspaceId = "workspace-1",
            Component = PuddingCode.Observability.RuntimeActivityComponents.LlmGateway,
            Operation = operation,
            Status = PuddingCode.Observability.RuntimeActivityStatuses.Succeeded,
            StartedAtUtc = "2026-06-03T08:00:00+00:00",
            EndedAtUtc = "2026-06-03T08:00:01+00:00",
            MetadataJson = $$"""
                {"provider_id":"deepseek","model":"{{modelId}}","agent_template_id":"agent-1"{{metadataSuffix}}}
                """,
        };

    private static async Task<TestScope> CreateScopeAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection)
            .Options;
        var factory = new TestDbContextFactory(options);

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
        }

        return new TestScope(connection, factory);
    }

    private sealed class TestDbContextFactory(DbContextOptions<PlatformDbContext> options)
        : IDbContextFactory<PlatformDbContext>
    {
        public PlatformDbContext CreateDbContext() => new(options);

        public Task<PlatformDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private sealed class TestScope(
        SqliteConnection connection,
        TestDbContextFactory factory) : IAsyncDisposable
    {
        public TestDbContextFactory Factory { get; } = factory;

        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
        }
    }
}
