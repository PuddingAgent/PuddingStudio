using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Observability;
using PuddingPlatform.Data;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class TelemetryMetricSinkTests
{
    [TestMethod]
    public async Task RecordAsync_WritesMetricEvent()
    {
        await using var scope = await CreateScopeAsync();
        await using var writer = new ObservationBatchWriter(
            scope.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ObservationBatchWriter>.Instance);
        var sink = new TelemetryMetricSink(writer);

        await sink.RecordAsync(new TelemetryMetric
        {
            Trace = RuntimeTraceContext.CreateNew(sessionId: "s1", workspaceId: "w1"),
            Source = "backend",
            Category = TelemetryMetricCategories.Tool,
            Name = "tool.call",
            Status = TelemetryMetricStatuses.Succeeded,
            DurationMs = 123,
            CountValue = 1,
            Unit = "call",
            Summary = "Tool completed.",
            Dimensions = new Dictionary<string, string>
            {
                ["tool_name"] = "example",
            },
        });

        await writer.FlushAsync();
        var row = await scope.Db.TelemetryMetricEvents.SingleAsync();
        Assert.AreEqual("w1", row.WorkspaceId);
        Assert.AreEqual("s1", row.SessionId);
        Assert.AreEqual("tool", row.Category);
        Assert.AreEqual("tool.call", row.Name);
        Assert.AreEqual("succeeded", row.Status);
        Assert.AreEqual(123, row.DurationMs);
        StringAssert.Contains(row.DimensionsJson, "tool_name");
        StringAssert.Contains(row.DimensionsJson, "stage");
        StringAssert.Contains(row.DimensionsJson, "tool");
        StringAssert.Contains(row.DimensionsJson, "stage_order");
    }

    [TestMethod]
    public async Task RecordAsync_Throws_When_CustomStage_Is_Unclassified()
    {
        await using var scope = await CreateScopeAsync();
        await using var writer = new ObservationBatchWriter(
            scope.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ObservationBatchWriter>.Instance);
        var sink = new TelemetryMetricSink(writer);

        var metric = new TelemetryMetric
        {
            Trace = RuntimeTraceContext.CreateNew(sessionId: "s1", workspaceId: "w1"),
            Source = "backend",
            Category = TelemetryMetricCategories.Tool,
            Name = "tool.call",
            Status = TelemetryMetricStatuses.Succeeded,
            Dimensions = new Dictionary<string, string>
            {
                ["stage"] = "custom.phase",
            },
        };

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => sink.RecordAsync(metric));

        StringAssert.Contains(ex.Message, "custom.phase");
        Assert.AreEqual(0, await scope.Db.TelemetryMetricEvents.CountAsync());
    }

    [TestMethod]
    public async Task MixedBurst_UsesOneCommitPerHundredAndDrainsTail()
    {
        await using var scope = await CreateScopeAsync();
        var factory = scope.Services.GetRequiredService<IServiceScopeFactory>();
        await using var writer = new ObservationBatchWriter(factory, NullLogger<ObservationBatchWriter>.Instance);
        var metrics = new TelemetryMetricSink(writer);
        var activities = new RuntimeActivitySink(factory, writer);
        var trace = RuntimeTraceContext.CreateNew(sessionId: "batch", workspaceId: "w1");
        var commits = 0;
        var connection = (SqliteConnection)scope.Db.Database.GetDbConnection();
        SQLitePCL.raw.sqlite3_commit_hook(connection.Handle, _ => { Interlocked.Increment(ref commits); return 0; }, null);
        for (var i = 0; i < 105; i++)
        {
            await metrics.RecordAsync(new TelemetryMetric
            {
                Trace = trace, Source = "backend", Category = TelemetryMetricCategories.Tool, Name = "tool.call",
                Status = TelemetryMetricStatuses.Succeeded,
            });
            await activities.RecordAsync(new RuntimeActivity
            {
                Trace = trace, Component = RuntimeActivityComponents.LlmGateway, Operation = "chat_stream",
                Status = RuntimeActivityStatuses.Succeeded,
            });
        }
        await writer.StopAsync(default);
        Assert.AreEqual(3, commits);
        Assert.AreEqual(0L, writer.Dropped);
        Assert.AreEqual(105, await scope.Db.TelemetryMetricEvents.CountAsync());
        Assert.AreEqual(105, await scope.Db.RuntimeActivities.CountAsync());
    }

    [TestMethod]
    public async Task DuplicateMetric_DoesNotLoseAdjacentActivity_QueryFlushes()
    {
        await using var scope = await CreateScopeAsync();
        var factory = scope.Services.GetRequiredService<IServiceScopeFactory>();
        await using var writer = new ObservationBatchWriter(factory, NullLogger<ObservationBatchWriter>.Instance);
        var metrics = new TelemetryMetricSink(writer);
        var activities = new RuntimeActivitySink(factory, writer);
        var trace = RuntimeTraceContext.CreateNew(sessionId: "duplicate", workspaceId: "w1");
        var metric = new TelemetryMetric
        {
            Trace = trace, Source = "backend", Category = TelemetryMetricCategories.Tool, Name = "tool.call",
            Status = TelemetryMetricStatuses.Succeeded,
        };
        await metrics.RecordAsync(metric);
        await metrics.RecordAsync(metric);
        await activities.RecordAsync(new RuntimeActivity
        {
            Trace = trace, Component = RuntimeActivityComponents.LlmGateway, Operation = "chat_stream",
            Status = RuntimeActivityStatuses.Succeeded,
        });

        var result = await activities.QueryAsync(new RuntimeActivityQuery { SessionId = "duplicate" });
        Assert.HasCount(1, result);
        Assert.AreEqual(1L, writer.Dropped);
        Assert.AreEqual(1, await scope.Db.TelemetryMetricEvents.CountAsync());
    }

    private static async Task<TestScope> CreateScopeAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<PlatformDbContext>(options => options.UseSqlite(connection));
        var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync();
        return new TestScope(connection, provider, db);
    }

    private sealed class TestScope(
        SqliteConnection connection,
        ServiceProvider services,
        PlatformDbContext db) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;
        public PlatformDbContext Db { get; } = db;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
