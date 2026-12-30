using System.Diagnostics;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using PuddingExecution.Contracts;
using PuddingNode.Broker;
using PuddingNode.Control;
using Xunit.Abstractions;

namespace PuddingNode.IntegrationTests;

[Trait("Component", "PuddingNode.Control")]
public sealed class NodeLoopbackTests(ITestOutputHelper output)
{
    // Observe the gRPC request itself. A clean end-of-stream produces no client error log.
    private static ActivityListener ObserveRpc(string method, Action<long, string?> completed)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("grpc.method") as string == "/pudding.node.v1.NodeChannel/" + method)
                    completed(Stopwatch.GetTimestamp(), activity.GetTagItem("grpc.status_code")?.ToString());
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    [Fact]
    public async Task PatchPreviewAndFilePortAgreeAndGrepReadsTheCommittedText()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var loop = new NodeLoopback();
        await loop.StartAsync(ct);
        var file = new { path = "sample.txt" };
        const string patch = "--- a/sample.txt\n+++ b/sample.txt\n@@ -1 +1 @@\n-old\n+new";
        await loop.ToolAsync("write_file", new { file.path, content = "old" }, ct);
        var preview = await loop.ToolAsync("apply_patch", new { patch_text = patch, dry_run = true }, ct);
        Assert.Equal("new", preview);
        Assert.Equal("old", await loop.ToolAsync("read_file", file, ct));

        ExecutionCall Call() => new(OperationId.New(), DateTimeOffset.UtcNow.AddSeconds(15));
        await loop.Remote.Files.ApplyPatchAsync(Call(), patch, ct);
        Assert.Equal(preview, await loop.ToolAsync("read_file", file, ct));
        var grep = await loop.Remote.InvokeAsync(Call(), "file.grep", new { pattern = "^new$" }, ct);
        Assert.True(grep.Success);
        var hit = Assert.Single(JsonSerializer.Deserialize<JsonElement[]>(grep.Text)!);
        Assert.Equal(file.path, hit.GetProperty("path").GetString());
        Assert.Equal(preview, hit.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("tls")]
    [InlineData("mtls")]
    [InlineData("plain")]
    public async Task JoinIsSingleUseAndRoutesWorkspaceTools(string transport)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var loop = new NodeLoopback(transport: transport);
        var online = await loop.StartAsync(ct);
        var rejected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ObserveRpc("Join", (_, status) => rejected.TrySetResult(status));
        var replay = await loop.ReplayInviteAsync(ct);
        await replay.WaitForExitAsync(ct);
        Assert.Equal(1, replay.ExitCode);
        Assert.Equal(((int)StatusCode.Unauthenticated).ToString(), await rejected.Task.WaitAsync(TimeSpan.FromSeconds(3), ct));
        Assert.Equal(online.NodeId, loop.Current.NodeId);

        var file = new { path = "sample.txt" };
        await loop.ToolAsync("write_file", new { file.path, content = "before" }, ct);
        Assert.Equal("before", await loop.ToolAsync("read_file", file, ct));
        await loop.ToolAsync("edit_file", new
        {
            file.path, operations = new[] { new { old_text = "before", new_text = "after" } }
        }, ct);
        Assert.Equal("after", await loop.ToolAsync("read_file", file, ct));
        var grep = await loop.Remote.InvokeAsync(new(OperationId.New(), DateTimeOffset.UtcNow.AddSeconds(15)),
            "file.grep", new { pattern = "^after$" }, ct);
        Assert.True(grep.Success);
        Assert.Equal("sample.txt", Assert.Single(JsonSerializer.Deserialize<JsonElement[]>(grep.Text)!)
            .GetProperty("path").GetString());
        var init = await loop.ToolAsync("run_command", new { command = "git init -q && echo ready" }, ct);
        Assert.Equal("ready", init.Trim());
        Assert.Equal("?? sample.txt", (await loop.ToolAsync("git_status", new { }, ct)).TrimEnd());
    }

    [Fact]
    public async Task IdleAgentReportsRttMetricsAndAnswersAdminProbesWithoutRestart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = timeout.Token;
        await using var loop = new NodeLoopback();
        var online = await loop.StartAsync(ct);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        await loop.WaitUntilAsync(() => loop.Current is { RttMs: >= 0, Metrics: not null }, idle.Token);
        var detail = await loop.DetailsAsync("", ct);
        Assert.Equal(online.Generation, detail.GetProperty("generation").GetUInt64());
        Assert.True(Version.TryParse(detail.GetProperty("daemonVersion").GetString(), out _));
        Assert.True(detail.GetProperty("rttMs").GetInt32() >= 0);
        var metrics = detail.GetProperty("metrics");
        Assert.True(metrics.GetProperty("diskTotalBytes").GetInt64() > 0);
        Assert.True(metrics.GetProperty("rootDiskTotalBytes").GetInt64() > 0);
        Assert.True(metrics.GetProperty("memAvailableBytes").GetInt64() > 0);
        Assert.InRange(metrics.GetProperty("cpuPercent").GetDouble(), 0, 100);
        Assert.InRange(detail.GetProperty("heartbeatHistory").GetArrayLength(), 1, 60);
        var history = await loop.DetailsAsync("/telemetry", ct);
        Assert.True(history.GetProperty("heartbeatHistory")[0].GetProperty("rttMs").GetInt32() >= 0);
        using var ping = await loop.ProbeAsync("ping", ct);
        ping.EnsureSuccessStatusCode();
        Assert.True((await ping.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rttMs").GetInt32() >= 0);
        using var probe = await loop.ProbeAsync("reprobe", ct);
        probe.EnsureSuccessStatusCode();
        var facts = (await probe.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("capabilities");
        Assert.Equal(online.DaemonVersion, facts.GetProperty("daemon.version").GetString());
        var shell = OperatingSystem.IsWindows() ? "shell.cmd" : "shell.sh";
        Assert.Equal("true", online.Capabilities[shell]);
        Assert.Equal("true", facts.GetProperty(shell).GetString());
        using var again = await loop.ProbeAsync("reprobe", ct);
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, again.StatusCode);
        Assert.Equal(online.Generation, loop.Current.Generation);
    }

    [Fact]
    public async Task AdminCanCancelRunningCommandAndReadSanitizedHistoryAndAudit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var loop = new NodeLoopback();
        var online = await loop.StartAsync(ct);
        var call = new ExecutionCall(OperationId.New(), DateTimeOffset.UtcNow.AddMinutes(2));
        var command = "echo private-output && " + (OperatingSystem.IsWindows()
            ? "powershell.exe -NoProfile -NonInteractive -Command Start-Sleep -Seconds 45" : "sleep 45");
        var stream = await loop.Remote.Shell.RunAsync(call, command, ".", ct);
        await using var chunks = stream.ReadAsync(0, ct).GetAsyncEnumerator();
        Assert.True(await chunks.MoveNextAsync());
        var page = await loop.DetailsAsync("/operations", ct);
        var active = Assert.Single(page.GetProperty("active").EnumerateArray());
        Assert.Equal(call.OperationId.Value, active.GetProperty("opId").GetString());
        Assert.Equal("run_command", active.GetProperty("tool").GetString());
        Assert.DoesNotContain("private-output", page.ToString());
        var path = $"operations/{call.OperationId.Value}/cancel";
        using var accepted = await loop.ProbeAsync(path, ct);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, accepted.StatusCode);
        var receipt = await stream.WaitAsync(ct);
        Assert.Equal(OperationState.Cancelled, receipt.State);
        var done = await loop.DetailsAsync("/operations", ct);
        Assert.Empty(done.GetProperty("active").EnumerateArray());
        Assert.Equal("Cancelled", Assert.Single(done.GetProperty("recent").EnumerateArray()).GetProperty("status").GetString());
        Assert.DoesNotContain("private-output", done.ToString());
        var audit = await loop.AuditAsync(ct);
        Assert.DoesNotContain("private-output", audit.ToString());
        var entry = Assert.Single(audit.GetProperty("items").EnumerateArray());
        Assert.Equal(online.NodeId, entry.GetProperty("nodeId").GetString());
        Assert.Equal("worker", entry.GetProperty("agentId").GetString());
        Assert.Equal(202, entry.GetProperty("status").GetInt32());
        using var conflict = await loop.ProbeAsync(path, ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);
    }

    private sealed class HeartbeatClock : TimeProvider
    {
        private long _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddSeconds(Interlocked.Read(ref _offset));
        public void Advance(long seconds) => Interlocked.Add(ref _offset, seconds);
    }

    [Fact]
    public async Task MtlsNodeRenewsAndReconnectsWithTheSameIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        const long fiveDays = 5 * 86400;
        var clock = new HeartbeatClock();
        clock.Advance(-fiveDays);
        // Issue a five-day-old certificate, then restore real time before the first Connect.
        using var joined = ObserveRpc("Join", (_, status) =>
        {
            if (status == "0") clock.Advance(fiveDays);
        });
        var rotations = 0;
        using var rotated = ObserveRpc("Rotate", (_, status) =>
        {
            if (status == "0") Interlocked.Increment(ref rotations);
        });
        await using var loop = new NodeLoopback(clock, "mtls");
        var online = await loop.StartAsync(ct, minimumGeneration: 2);
        Assert.True(loop.Logged("Certificate rotated"));
        Assert.Equal(1, Volatile.Read(ref rotations));
        // Force a heartbeat timeout and a fresh TLS handshake beyond the old certificate's grace period.
        clock.Advance(3601);
        await loop.WaitUntilAsync(() => loop.Current.State == "Online" &&
            loop.Current.Generation > online.Generation, ct);
        Assert.Equal(online.NodeId, loop.Current.NodeId);
        await loop.ToolAsync("write_file", new { path = "rotation.txt", content = "ok" }, ct);
        Assert.Equal("ok", await loop.ToolAsync("read_file", new { path = "rotation.txt" }, ct));
    }

    [Fact]
    public async Task HeartbeatTimeoutReconnectsAndResumesAnInFlightOperationExactlyOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timeout.Token;
        var clock = new HeartbeatClock();
        await using var loop = new NodeLoopback(clock);
        var online = await loop.StartAsync(ct);
        // Observe a real heartbeat first, then cross both thresholds before the next tick.
        await loop.WaitUntilAsync(() => loop.Current.LastHeartbeat > online.LastHeartbeat, ct);
        Assert.Equal(online.Generation, loop.Current.Generation);

        // Keep the command in flight until the new connection writes the release file.
        const string begin = "echo once>>effects.txt && echo started && ";
        var command = begin + (OperatingSystem.IsWindows()
            ? """powershell.exe -NoProfile -NonInteractive -Command "while (!(Test-Path release.txt)) { Start-Sleep -Milliseconds 100 }" """
            : "while [ ! -f release.txt ]; do sleep 0.1; done") + " && echo finished";
        var call = new ExecutionCall(OperationId.New(), clock.GetUtcNow().AddMinutes(10));
        var stream = await loop.Remote.Shell.RunAsync(call, command, ".", ct);
        await using var chunks = stream.ReadAsync(0, ct).GetAsyncEnumerator();
        // A single shell line can span multiple transport chunks.
        async Task<string> NextLineAsync()
        {
            var line = new StringBuilder();
            do
            {
                Assert.True(await chunks.MoveNextAsync());
                Assert.Equal(OutputKind.Stdout, chunks.Current.Kind);
                line.Append(Encoding.UTF8.GetString(chunks.Current.Data.Span));
            } while (line.Length == 0 || line[^1] != '\n');
            return line.ToString().Trim();
        }
        Assert.Equal("started", await NextLineAsync());

        var limits = new BrokerLimits();
        clock.Advance(limits.SuspectSeconds);
        Assert.Equal("Suspect", loop.Current.State);
        clock.Advance(limits.FenceSeconds - limits.SuspectSeconds);
        Assert.Equal("Fenced", loop.Current.State);
        await loop.WaitUntilAsync(() => loop.Current is { State: "Online" } next && next.Generation > online.Generation, ct);
        Assert.Equal(online.NodeId, loop.Current.NodeId);

        await loop.ToolAsync("write_file", new { path = "release.txt", content = "go" }, ct);
        var receipt = await stream.WaitAsync(ct);
        Assert.Equal(OperationState.Completed, receipt.State);
        Assert.Equal(call.OperationId, receipt.OperationId);
        Assert.Equal(0, receipt.ExitCode);
        Assert.Equal("finished", await NextLineAsync());
        Assert.False(await chunks.MoveNextAsync());

        var retry = await loop.Remote.Shell.RunAsync(call, command, ".", ct);
        Assert.Equal(receipt, await retry.WaitAsync(ct));
        var effects = await loop.ToolAsync("read_file", new { path = "effects.txt" }, ct);
        Assert.Equal("once", effects.Trim());
    }

    [Fact]
    public async Task RevokeDeniesTheActiveStreamWithinOneSecond()
    {
        var closed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var denied = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ObserveRpc("Connect", (timestamp, status) =>
        {
            closed.TrySetResult(timestamp);
            denied.TrySetResult(status);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var loop = new NodeLoopback();
        var online = await loop.StartAsync(ct);
        Assert.False(closed.Task.IsCompleted);
        long start = Stopwatch.GetTimestamp();
        await loop.RevokeAsync(online.NodeId, ct);
        var elapsed = Stopwatch.GetElapsedTime(start, await closed.Task.WaitAsync(TimeSpan.FromSeconds(3), ct));
        output.WriteLine($"Revoke to Kestrel stream close: {elapsed.TotalMilliseconds:F1} ms");
        Assert.InRange(elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.Equal("Revoked", loop.Current.State);
        Assert.Throws<NodeUnavailableException>(() => loop.Remote);
        await loop.Node.WaitForExitAsync(ct);
        Assert.Equal(1, loop.Node.ExitCode);
        Assert.Equal(((int)StatusCode.Unauthenticated).ToString(), await denied.Task.WaitAsync(ct));
        Assert.True(loop.Logged("Node authentication denied"));
        Assert.Equal(online.Generation, loop.Current.Generation);
    }
}
