using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Tools;

namespace PuddingNode.IntegrationTests;

public sealed class ToolAuditTests
{
    private sealed class AllowFixture : IAgentFirewall
    {
        public Task<FirewallDecision> EvaluateAsync(FirewallContext ctx, CancellationToken ct) =>
            Task.FromResult(FirewallDecision.Allow());
    }

    private static ToolExecutionContext Context(string agent, string task, string call) => new()
    {
        WorkspaceId = "loopback", SessionId = "s", AgentInstanceId = agent, ToolCallId = call,
        ActiveTask = new()
        {
            WorkspaceId = "loopback", AgentId = agent, TaskId = task, AssignmentId = "test",
            Origin = "task.manual", Priority = "p1", ExecutionWindow = "inherit"
        }
    };

    [Fact]
    public async Task ParallelCallsCorrelateOnlyConfirmedReceiptsAndActualDenials()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timeout.Token;
        await using var loop = new NodeLoopback(audit: true);
        var node = await loop.StartAsync(ct);
        await using var scope = loop.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync(ct);
        await using var writer = new ObservationBatchWriter(loop.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ObservationBatchWriter>.Instance);
        var sink = new TelemetryMetricSink(writer);
        var audit = new AuditLogger(loop.Paths);
        var registry = new PuddingToolRegistry([
            new HostShellTool(loop.Paths, audit, NullLogger<HostShellTool>.Instance), new GitPushTool()
        ]);
        var service = new PuddingToolExecutionService(registry,
            new SandboxExecutor(NullLogger<SandboxExecutor>.Instance), NullLogger<PuddingToolExecutionService>.Instance,
            firewall: new AllowFixture(), telemetrySink: sink, audit: audit,
            remoteTools: loop.Services.GetRequiredService<IRemoteToolRouter>());
        Task<ToolExecutionResult> Shell(string agent, string task, string call, string command) =>
            service.ExecuteAsync("shell", JsonSerializer.Serialize(new { command, taskId = "spoof", node_id = "spoof" }),
                Context(agent, task, call) with { WorkingDirectory = loop.Paths.LogsRoot }, null, ct);
        // Same remote task and exit code. Only the first operation actually receives a proxy 403.
        var blocked = Shell("worker", "remote-task", "curl",
            "curl -q -fsS --max-time 4 http://audit.invalid/private-marker?secret=hidden");
        var ordinary = Shell("worker", "remote-task", "ordinary", "exit 22");
        var local = Shell("unbound", "local-task", "local-call", "echo local-ok");
        var results = await Task.WhenAll(blocked, ordinary, local);
        Assert.Equal(22, results[0].ExitCode);
        Assert.Equal(22, results[1].ExitCode);
        Assert.Equal("node.nonzero_exit", results[1].Status);
        Assert.True(results[2].Success, results[2].Error);
        // Without -f curl reports success. Repeated 403s are still audited and grouped by host.
        var retries = await Shell("worker", "retry-task", "retry",
            "curl -q -s --max-time 4 http://audit.invalid/one http://audit.invalid/two");
        Assert.True(retries.Success, retries.Error);
        var pushed = await service.ExecuteAsync("git_push",
            """{"remote":"https://localhost/private-marker","branch":"main"}""",
            Context("worker", "git-task", "git-call"), null, ct);
        Assert.False(pushed.Success);
        var rejected = await service.ExecuteAsync("shell", """{"shell":"unsupported","command":"echo fail"}""",
            Context("worker", "unsupported-task", "declined"), null, ct);
        Assert.False(rejected.Success);
        Assert.Equal("node.param_unsupported", rejected.Status);
        Assert.Null(rejected.RemoteEvidence);

        await writer.FlushAsync(ct);
        const string route = "/api/diagnostics/metrics/tool-audit?workspaceId=loopback";
        using var viewer = new HttpRequestMessage(HttpMethod.Get, route);
        viewer.Headers.Add("X-Loopback-Viewer", "1");
        using var forbidden = await loop.Api.SendAsync(viewer, ct);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, forbidden.StatusCode);
        async Task<ToolAuditRow[]> Query(string filter) =>
            (await loop.Api.GetFromJsonAsync<ToolAuditRow[]>(route + filter, ct))!;
        var localRow = Assert.Single(await Query("&taskId=local-task"));
        Assert.Equal(("local", "local-call", 0), (localRow.NodeId, localRow.OpId, localRow.ExitCode));
        var remote = await Query("&taskId=remote-task");
        Assert.Equal(3, remote.Length);
        Assert.All(remote, r => Assert.Equal((node.NodeId, 22), (r.NodeId, r.ExitCode)));
        var op = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { "loopback", "worker", "s", "curl" })));
        var pair = await Query("&opId=" + op);
        Assert.Equal(2, pair.Length);
        Assert.Single(pair, r => r.Name == "tool.execution" && r.Status == "failed");
        var denial = Assert.Single(pair, r => r.Name == "tool.egress_blocked");
        Assert.Equal(("blocked", 403, "proxy_connect_required"), (denial.Status, denial.HttpStatus, denial.Rule));
        Assert.Matches("^sha256-[A-F0-9]{24}:80$", denial.Target!);
        Assert.Empty(await Query("&taskId=local-task&opId=" + op));
        Assert.Empty(await Query("&taskId=unsupported-task"));
        Assert.Empty(await Query("&taskId=spoof"));
        Assert.Empty((await loop.Api.GetFromJsonAsync<ToolAuditRow[]>(
            "/api/diagnostics/metrics/tool-audit?workspaceId=other&opId=" + op, ct))!);
        var retryRows = await Query("&taskId=retry-task");
        Assert.Equal(2, retryRows.Length);
        Assert.All(retryRows, r => Assert.Equal((node.NodeId, 0), (r.NodeId, r.ExitCode)));
        Assert.Single(retryRows, r => r.Name == "tool.execution" && r.Status == "succeeded");
        Assert.Single(retryRows, r => r.Name == "tool.egress_blocked" && r.Count == 2 && r.Target == denial.Target);
        var git = Assert.Single(await Query("&taskId=git-task&name=tool.egress_blocked"));
        Assert.Equal("loopback_blocked", git.Rule);
        Assert.Null(git.ExitCode);
        Assert.Null(git.HttpStatus);
        Assert.Equal(3, (await Query("&name=tool.egress_blocked")).Length);
        var lines = Directory.EnumerateFiles(Path.Combine(loop.Paths.LogsRoot, "audit"), "*.jsonl")
            .SelectMany(File.ReadLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(e => e.TryGetProperty("Event", out _)).ToArray();
        Assert.Equal(8, lines.Length);
        var pairLines = lines.Where(e => e.GetProperty("opId").GetString() == op).ToArray();
        Assert.Equal(2, pairLines.Length);
        Assert.All(pairLines, e =>
        {
            Assert.Equal(node.NodeId, e.GetProperty("node_id").GetString());
            Assert.Equal("remote-task", e.GetProperty("taskId").GetString());
            Assert.Equal(22, e.GetProperty("exitCode").GetInt32());
        });
        var logDenial = Assert.Single(pairLines, e => e.GetProperty("Event").GetString() == "tool.egress_blocked");
        Assert.Equal(denial.Target, logDenial.GetProperty("Target").GetString());
        Assert.Equal(denial.Rule, logDenial.GetProperty("Rule").GetString());
        Assert.Equal("blocked", logDenial.GetProperty("Result").GetString());
        var serialized = JsonSerializer.Serialize(lines) + JsonSerializer.Serialize(await db.TelemetryMetricEvents.ToListAsync(ct));
        foreach (var marker in new[] { "audit.invalid", "private-marker", "secret=hidden", "spoof" })
            Assert.DoesNotContain(marker, serialized);
    }
}
