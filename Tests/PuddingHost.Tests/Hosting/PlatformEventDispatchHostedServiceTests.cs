using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingAgent.Services;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingHost.Hosting;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.Tasks;
using Xunit.Abstractions;

namespace PuddingHost.Tests.Hosting;

[Collection("Pudding application host composition")]
public sealed class PlatformEventDispatchHostedServiceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 19, 16)]
    public void DispatchCanBeDisabledAndDepthIsClamped(bool enabled, int depth, int expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Pudding:EventDispatch:Enabled"] = enabled.ToString();
        builder.Configuration["Pudding:EventDispatch:MaxTriggerDepth"] = depth.ToString();
        PuddingServiceCollectionExtensions.AddPluginWorkspaceEvents(builder);
        Assert.Equal(enabled, builder.Services.Any(d => d.ImplementationType == typeof(PlatformEventDispatchHostedService)));
        Assert.Equal(enabled, builder.Services.Any(d => d.ImplementationType == typeof(TaskOwnerWakeupWorker)));
        Assert.Equal(expected, Assert.IsType<EventDispatchOptions>(
            builder.Services.Single(d => d.ServiceType == typeof(EventDispatchOptions)).ImplementationInstance).MaxTriggerDepth);
    }

    private sealed class FailedInventory : IActivePluginSubscriptionSource
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<ImmutableArray<PluginSubscriptionCandidate>> ListAsync(CancellationToken ct = default)
        {
            Called.TrySetResult();
            throw new IOException("plugin inventory offline");
        }
    }

    private sealed class ClockedSignal : IOutboxCommitSignal
    {
        private readonly OutboxCommitSignal _inner = new();
        public long LastCommit;
        public void Notify()
        {
            Interlocked.Exchange(ref LastCommit, Stopwatch.GetTimestamp());
            _inner.Notify();
        }
        public ValueTask WaitAsync(CancellationToken ct, bool plugin = false) => _inner.WaitAsync(ct, plugin);
    }

    [Fact]
    public async Task DefaultHost_WakesOnLiveTaskCommitDespitePluginFailure()
    {
        var root = Directory.CreateTempSubdirectory("ev1-host-");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild(
                ["--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(), "--data-root", root.FullName]);
            var builder = PuddingApplicationHost.CreateBuilder(["--Pudding:EventDispatch:PollIntervalMs=60000"], options);
            var inventory = new FailedInventory();
            var signal = new ClockedSignal();
            builder.Services.AddSingleton<IActivePluginSubscriptionSource>(inventory);
            builder.Services.AddSingleton<IOutboxCommitSignal>(signal);
            await using var app = PuddingApplicationHost.Build(builder);
            var services = app.Services;
            var worker = Assert.Single(services.GetServices<IHostedService>().OfType<PlatformEventDispatchHostedService>());
            var factory = services.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
            await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
            await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(db, null);
            var pipeline = services.GetRequiredService<ITaskPipelineService>();
            await pipeline.SaveDefinitionFromDslAsync(new()
            {
                WorkspaceId = "ws", Language = "json", Source = """
                    {"graphId":"ev1","title":"Ready","triggers":[{"triggerId":"on-ready","sourceKind":"internalDomain",
                        "sourceAdapter":"event_hub","eventType":"task.ready","filter":{"status":"Ready","taskType":"bugfix"}}],
                     "nodes":[{"nodeId":"n","title":"n","kind":"transform","config":{"template":"ok"}}]}
                    """
            });
            long matchedAt = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "PuddingPlatform.PipelineTriggers",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = _ => Interlocked.Exchange(ref matchedAt, Stopwatch.GetTimestamp())
            };
            ActivitySource.AddActivityListener(listener);
            await worker.StartAsync(default);
            try
            {
                await inventory.Called.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using var scope = services.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<ITaskStore>();
                var commands = scope.ServiceProvider.GetRequiredService<TaskCommandService>();
                await db.Database.OpenConnectionAsync();
                await using var count = db.Database.GetDbConnection().CreateCommand();
                count.CommandText = "SELECT count(*) FROM pipeline_runs WHERE workspace_id='ws' AND graph_id='ev1'";
                // Include the cold match. First-run ownership and policy queries are timed separately.
                for (int i = 1; i <= 3; i++)
                {
                    var task = await store.CreateTaskAsync(new() { WorkspaceId = "ws", Title = "bug", TaskType = "bugfix" });
                    var previous = Interlocked.Read(ref signal.LastCommit);
                    await commands.PatchAsync("ws", task.TaskId, 1, null, null, null, null, null, null, null, null,
                        null, WorkspaceTaskStatus.Ready, "operator");
                    var start = Interlocked.Read(ref signal.LastCommit);
                    Assert.True(start > previous);
                    while (Convert.ToInt64(await count.ExecuteScalarAsync()) < i)
                    {
                        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5), "Missing immediate dispatch");
                        await Task.Delay(1);
                    }
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    var matched = Stopwatch.GetElapsedTime(start, Interlocked.Read(ref matchedAt));
                    output.WriteLine($"task.ready #{i} match {matched.TotalMilliseconds:F2} ms, visible run {elapsed.TotalMilliseconds:F2} ms");
                    Assert.InRange(matched.TotalMilliseconds, 0, 99.999);
                    if (i > 1) Assert.True(elapsed.TotalMilliseconds < 100, elapsed.ToString());
                }
            }
            finally { await worker.StopAsync(default); }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { root.Delete(true); } catch (IOException) { }
        }
    }
}
