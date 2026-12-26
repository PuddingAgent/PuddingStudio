using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Data;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingHost.Hosting;
using PuddingHost.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingPlatform.Services.Tasks;

namespace PuddingHost.Tests;

[Collection("Pudding application host composition")]
public sealed class StudioStageExecutorTests
{
    private sealed class Route : ILlmResolver
    {
        public Task<ResolvedLlmRoute> ResolveRouteAsync(string? modelRoute = null,
            IReadOnlyCollection<string>? requiredCapabilityTags = null, CancellationToken ct = default)
        {
            Assert.Equal("fixture/api-model", modelRoute);
            return Task.FromResult(new ResolvedLlmRoute { ProviderId = "fixture", ModelId = "api-model",
                Config = new() { ModelId = "api-model", MaxContextTokens = 65536, MaxOutputTokens = 4096 } });
        }
    }

    private sealed class Errors : IAgentLoopHook
    {
        public Exception? Error { get; private set; }
        public Task OnLoopErrorAsync(AgentLoopContext context, Exception exception, CancellationToken ct = default)
        {
            Error = exception;
            return Task.CompletedTask;
        }
    }

    private sealed class Calls : ILlmInvocationService
    {
        public List<LlmInvocationRequest> Requests { get; } = [];
        public LlmInvocationResult Response = new() { Success = true, ReplyText = """{"summary":"ok","items":[]}""" };
        public Task<LlmInvocationResult> InvokeAsync(LlmInvocationRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(Response);
        }
        public IAsyncEnumerable<StreamDelta> InvokeStreamAsync(LlmInvocationRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task CompositionRunsIsolatedAgentLoopWithPinnedModelAndToolSurface()
    {
        var root = Directory.CreateTempSubdirectory("stage-api-");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild([
                "--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", root.FullName, "--urls", "http://0.0.0.0:18098"]);
            var builder = PuddingApplicationHost.CreateBuilder([], options);
            var errors = new Errors();
            builder.Services.AddSingleton<IAgentLoopHook>(errors);
            var calls = new Calls();
            builder.Services.AddSingleton<ILlmResolver>(new Route());
            builder.Services.AddSingleton<ILlmInvocationService>(calls);
            await using var app = PuddingApplicationHost.Build(builder);
            await using (var db = await app.Services.GetRequiredService<IDbContextFactory<PlatformDbContext>>().CreateDbContextAsync())
                await db.Database.EnsureCreatedAsync();
            var executors = app.Services.GetServices<IStageExecutor>().ToDictionary(x => x.SourceKind);
            Assert.IsType<StudioStageCli>(executors["cli"]);
            var api = Assert.IsType<StudioStageApiExecutor>(executors["api"]);
            Assert.NotNull(app.Services.GetRequiredService<IStageExecution>());
            Assert.NotNull(app.Services.GetRequiredService<TaskStageService>());

            var stage = new TaskStage("s", "t", "policy", new("research", "test", true, false, "auto_gate",
                ["pool"], [], [], "", []), "running", AgentId: "fixture-agent", RunId: Guid.NewGuid().ToString("N"),
                StartedAtUtc: DateTimeOffset.UtcNow, SourceKind: "api", ProviderId: "fixture", ModelId: "api-model",
                ModelParameters: new() { Temperature = 0.25, ReasoningEffort = "low", MaxOutputTokens = 1024 });
            var turn = new StageTurn("default", "user", stage, root.CreateSubdirectory("worktree").FullName, "test", [], false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { Assert.Equal(calls.Response.ReplyText, await api.RunAsync(turn, cts.Token)); }
            catch (StageException) when (errors.Error != null) { throw new InvalidOperationException("AgentLoop failed", errors.Error); }
            var request = Assert.Single(calls.Requests);
            Assert.Equal(0.25, request.ConfigOverride!.Temperature);
            Assert.Equal("low", request.ConfigOverride.ReasoningEffort);
            Assert.Equal(1024, request.ConfigOverride.MaxOutputTokens);
            Assert.Equal("fixture", request.Profile.ProviderId);
            Assert.Contains(request.Tools, t => t.Name == "file_read");
            Assert.DoesNotContain(request.Tools, t => t.Name is "file_write" or "terminal_start" or "stage_dotnet");

            calls.Response = new() { Success = false, ErrorCode = "rate_limited", Error = "test" };
            var implement = stage with { RunId = Guid.NewGuid().ToString("N"), Config = stage.Config with { StageKey = "implement" } };
            var error = await Assert.ThrowsAsync<StageInfrastructureException>(() =>
                api.RunAsync(turn with { Stage = implement, WriteScopes = ["src"], AllowCodeWrite = true }, cts.Token));
            Assert.Equal("rate_limited", error.ReasonCode);
            Assert.Contains(calls.Requests.Last().Tools, t => t.Name == "file_write");
            Assert.Contains(calls.Requests.Last().Tools, t => t.Name == "stage_dotnet");

            calls.Response = new() { Success = true,
                ToolCalls = [new ToolCall("write", "file_write", """{"path":"outside.txt","content":"blocked"}""")] };
            var forbidden = await Assert.ThrowsAsync<StageException>(() => api.RunAsync(turn with
            {
                Stage = implement with { RunId = Guid.NewGuid().ToString("N") },
                WriteScopes = ["src"], AllowCodeWrite = true
            }, cts.Token));
            Assert.Equal("stage.write_scope_conflict", forbidden.Code);
            Assert.False(File.Exists(Path.Combine(turn.Directory, "outside.txt")));
        }
        finally
        {
            // Post-turn telemetry may still hold SQLite or log handles on Windows.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(150);
                Serilog.Log.CloseAndFlush();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { if (root.Exists) root.Delete(true); break; }
                catch (IOException) { }
            }
        }
    }
}
