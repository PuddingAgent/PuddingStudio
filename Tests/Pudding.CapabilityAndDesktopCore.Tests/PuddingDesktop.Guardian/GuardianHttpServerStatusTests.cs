using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using PuddingDesktop.Guardian;

namespace PuddingDesktop.GuardianTests;

/// <summary>
/// Locks both the authenticated desktop-adoption status contract (including desktopPid/corePid
/// and installation paths) and the loopback-only unauthenticated read-only deployment progress
/// contract (requestId, stage, outcome, corePid, without leaking sensitive paths or tokens).
/// </summary>
[Trait("Component", "PuddingDesktop.Guardian")]
public sealed class GuardianHttpServerStatusTests
{
    [Fact]
    public async Task Status_ExposesSupervisedDesktopAndCorePid()
    {
        using var f = new GuardianTests.Fixture();
        using var server = new GuardianHttpServer(f.Settings, f.Controller);
        using var lifetime = new CancellationTokenSource();
        server.Start();
        var loop = server.RunAsync(lifetime.Token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}"),
        };
        client.DefaultRequestHeaders.Add("X-Control-Token", "test-secret");

        var status = await client.GetStringAsync("/guardian/status");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/guardian/status")).StatusCode);
        // Presence matters, not the value: a guardian that has not published its identity
        // snapshot yet must still answer with the field present and null rather than omit it.
        Assert.Contains("\"desktopPid\"", status);
        Assert.Contains("\"corePid\"", status);
        Assert.Contains("\"authenticated\": true", status);
        Assert.Contains("\"desktopExecutablePath\"", status);
        Assert.Contains("\"dataRoot\"", status);

        lifetime.Cancel();
        await loop;
    }

    [Fact]
    public async Task Status_LoopbackReadOnly_AllowsWithoutTokenAndRedactsSensitiveConfig()
    {
        using var f = new GuardianTests.Fixture();
        f.Runtime.Desktop = new ProcessIdentity(4100, DateTime.UtcNow, f.Settings.DesktopExecutablePath);
        f.Runtime.Core = new ProcessIdentity(4200, DateTime.UtcNow, f.Settings.CoreExecutablePath);
        await f.Execute(new GuardianCommand { Action = "build" });

        using var server = new GuardianHttpServer(f.Settings, f.Controller);
        using var lifetime = new CancellationTokenSource();
        server.Start();
        var loop = server.RunAsync(lifetime.Token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}"),
        };

        // Read-only loopback GET /guardian/status succeeds without token and redacts paths/secrets.
        using var response = await client.GetAsync("/guardian/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        Assert.Equal("pudding.guardian/1", root.GetProperty("protocol").GetString());
        Assert.False(root.GetProperty("authenticated").GetBoolean());
        Assert.Equal("built", root.GetProperty("phase").GetString());
        Assert.Equal("build", root.GetProperty("stage").GetString());
        Assert.Equal("succeeded", root.GetProperty("outcome").GetString());
        Assert.Equal(4100, root.GetProperty("desktopPid").GetInt32());
        Assert.Equal(4200, root.GetProperty("corePid").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("requestId").GetString()));

        // Sensitive config / filesystem paths / control-plane internals must not leak.
        Assert.False(root.TryGetProperty("desktopExecutablePath", out _));
        Assert.False(root.TryGetProperty("dataRoot", out _));
        Assert.False(root.TryGetProperty("desktopHome", out _));
        Assert.False(root.TryGetProperty("preparedDirectory", out _));
        Assert.False(root.TryGetProperty("processId", out _));
        Assert.DoesNotContain("test-secret", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Settings.DataRoot, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Settings.DesktopHome, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Settings.DesktopExecutablePath, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Candidate, raw, StringComparison.OrdinalIgnoreCase);

        // Browser Origin must still be rejected even on unauthenticated status.
        using var originReq = new HttpRequestMessage(HttpMethod.Get, "/guardian/status");
        originReq.Headers.Add("Origin", "https://evil.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(originReq)).StatusCode);

        // Explicit wrong or empty X-Control-Token must still return 401 (never silent downgrade).
        using var wrongReq = new HttpRequestMessage(HttpMethod.Get, "/guardian/status");
        wrongReq.Headers.Add("X-Control-Token", "wrong-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrongReq)).StatusCode);

        using var emptyReq = new HttpRequestMessage(HttpMethod.Get, "/guardian/status");
        emptyReq.Headers.TryAddWithoutValidation("X-Control-Token", "");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(emptyReq)).StatusCode);

        // Commands and unknown routes still require token.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/guardian/commands", new GuardianCommand())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/guardian/unknown")).StatusCode);

        lifetime.Cancel();
        await loop;
    }

    [Fact]
    public async Task Status_LoopbackReadOnly_TracksBuildDeployRestartSuccessAndCorePid()
    {
        using var f = new GuardianTests.Fixture();
        f.Runtime.Desktop = new ProcessIdentity(5100, DateTime.UtcNow, f.Settings.DesktopExecutablePath);
        f.Runtime.Core = new ProcessIdentity(5200, DateTime.UtcNow, f.Settings.CoreExecutablePath);
        await f.Controller.TickAsync(default);

        f.Runtime.BuildGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Runtime.StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var coreReplacementPid = 5300;
        f.Runtime.OnStart = _ => f.Runtime.Core = new ProcessIdentity(coreReplacementPid, DateTime.UtcNow, f.Settings.CoreExecutablePath);

        using var server = new GuardianHttpServer(f.Settings, f.Controller);
        using var lifetime = new CancellationTokenSource();
        server.Start();
        var loop = server.RunAsync(lifetime.Token);

        using var authed = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}") };
        authed.DefaultRequestHeaders.Add("X-Control-Token", "test-secret");
        using var readOnly = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}") };

        var command = new GuardianCommand { Action = "build-restart", Target = "core" };
        using var receipt = await authed.PostAsJsonAsync("/guardian/commands", command);
        Assert.Equal(HttpStatusCode.Accepted, receipt.StatusCode);

        // Wait for phase=building, verify read-only status reflects build stage and original corePid.
        var building = await WaitForPhaseAsync(readOnly, "building");
        Assert.Equal(command.RequestId, building.GetProperty("requestId").GetString());
        Assert.Equal("build", building.GetProperty("stage").GetString());
        Assert.Equal("in_progress", building.GetProperty("outcome").GetString());
        Assert.True(building.GetProperty("busy").GetBoolean());
        Assert.Equal(5200, building.GetProperty("corePid").GetInt32());

        // Release build, pause at start, verify read-only status reflects restart stage.
        f.Runtime.BuildGate.SetResult();
        var starting = await WaitForPhaseAsync(readOnly, "starting");
        Assert.Equal(command.RequestId, starting.GetProperty("requestId").GetString());
        Assert.Equal("restart", starting.GetProperty("stage").GetString());
        Assert.Equal("in_progress", starting.GetProperty("outcome").GetString());
        Assert.True(starting.GetProperty("busy").GetBoolean());

        // Release start and wait for completion, verify succeeded outcome and new corePid.
        f.Runtime.StartGate.SetResult();
        await f.Controller.RunningOperation!;

        using var finalDoc = JsonDocument.Parse(await readOnly.GetStringAsync("/guardian/status"));
        var finalRoot = finalDoc.RootElement;
        Assert.Equal(command.RequestId, finalRoot.GetProperty("requestId").GetString());
        Assert.Equal("healthy", finalRoot.GetProperty("phase").GetString());
        Assert.Equal("idle", finalRoot.GetProperty("stage").GetString());
        Assert.Equal("succeeded", finalRoot.GetProperty("outcome").GetString());
        Assert.False(finalRoot.GetProperty("busy").GetBoolean());
        Assert.Equal(coreReplacementPid, finalRoot.GetProperty("corePid").GetInt32());

        lifetime.Cancel();
        await loop;
    }

    [Fact]
    public async Task Status_LoopbackReadOnly_ReportsFailedAndRolledBackOutcomes()
    {
        using var f = new GuardianTests.Fixture();
        f.Runtime.Core = new ProcessIdentity(6200, DateTime.UtcNow, f.Settings.CoreExecutablePath);
        using var server = new GuardianHttpServer(f.Settings, f.Controller);
        using var lifetime = new CancellationTokenSource();
        server.Start();
        var loop = server.RunAsync(lifetime.Token);
        using var readOnly = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}") };

        // 1) Build failure -> outcome=failed
        f.Runtime.BuildFailure = true;
        var failedCmd = new GuardianCommand { Action = "build-restart", Target = "core" };
        await f.Execute(failedCmd);
        using (var failedDoc = JsonDocument.Parse(await readOnly.GetStringAsync("/guardian/status")))
        {
            var root = failedDoc.RootElement;
            Assert.Equal(failedCmd.RequestId, root.GetProperty("requestId").GetString());
            Assert.Equal("failed", root.GetProperty("phase").GetString());
            Assert.Equal("failed", root.GetProperty("outcome").GetString());
            Assert.False(root.GetProperty("busy").GetBoolean());
            Assert.Equal("InvalidOperationException", root.GetProperty("error").GetString());
        }

        // 2) Health failure -> automatic rollback -> outcome=rolled_back
        f.Runtime.BuildFailure = false;
        File.WriteAllText(Path.Combine(f.Candidate, "PuddingAgent.exe"), "bad");
        var rollbackCmd = new GuardianCommand { Action = "build-restart", Target = "core" };
        await f.Execute(rollbackCmd);
        using (var rolledDoc = JsonDocument.Parse(await readOnly.GetStringAsync("/guardian/status")))
        {
            var root = rolledDoc.RootElement;
            Assert.Equal(rollbackCmd.RequestId, root.GetProperty("requestId").GetString());
            Assert.Equal("rolled-back", root.GetProperty("phase").GetString());
            Assert.Equal("rollback", root.GetProperty("stage").GetString());
            Assert.Equal("rolled_back", root.GetProperty("outcome").GetString());
            Assert.False(root.GetProperty("busy").GetBoolean());
            Assert.Equal(6200, root.GetProperty("corePid").GetInt32());
        }

        lifetime.Cancel();
        await loop;
    }

    [Fact]
    public async Task Status_LoopbackReadOnly_RefreshesCorePidDuringRestartHealthWindow()
    {
        using var f = new GuardianTests.Fixture();
        f.Runtime.Desktop = new ProcessIdentity(7100, DateTime.UtcNow, f.Settings.DesktopExecutablePath);
        f.Runtime.Core = new ProcessIdentity(7200, DateTime.UtcNow, f.Settings.CoreExecutablePath);
        await f.Controller.TickAsync(default);

        var secondProbeReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeHealthWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probesAfterStart = 0;
        f.Runtime.OnProbeAsync = async ct =>
        {
            if (f.Controller.State.Phase != "starting") return;
            var n = Interlocked.Increment(ref probesAfterStart);
            if (n == 1)
            {
                // First probe in WaitHealthyAsync discovers the newly spawned Core PID.
                f.Runtime.Core = new ProcessIdentity(7300, DateTime.UtcNow, f.Settings.CoreExecutablePath);
            }
            else if (n == 2)
            {
                // By the second probe, Controller has persisted the refreshed corePid while still in phase=starting.
                secondProbeReached.TrySetResult();
                await resumeHealthWindow.Task.WaitAsync(ct);
            }
        };

        using var server = new GuardianHttpServer(f.Settings, f.Controller);
        using var lifetime = new CancellationTokenSource();
        server.Start();
        var loop = server.RunAsync(lifetime.Token);
        using var readOnly = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}") };

        var command = new GuardianCommand { Action = "restart", Target = "core" };
        Assert.Equal("accepted", f.Controller.Submit(command, default));

        await secondProbeReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var doc = JsonDocument.Parse(await readOnly.GetStringAsync("/guardian/status")))
        {
            var root = doc.RootElement;
            Assert.Equal(command.RequestId, root.GetProperty("requestId").GetString());
            Assert.Equal("starting", root.GetProperty("phase").GetString());
            Assert.Equal("restart", root.GetProperty("stage").GetString());
            Assert.Equal("in_progress", root.GetProperty("outcome").GetString());
            Assert.True(root.GetProperty("busy").GetBoolean());
            Assert.Equal(7300, root.GetProperty("corePid").GetInt32());
        }

        resumeHealthWindow.SetResult();
        await f.Controller.RunningOperation!;
        Assert.Equal("healthy", f.Controller.State.Phase);

        lifetime.Cancel();
        await loop;
    }

    [Fact]
    public async Task Status_LoopbackReadOnly_WorksWhenControlTokenReferenceIsUnreadable()
    {
        using var f = new GuardianTests.Fixture();
        File.WriteAllText(Path.Combine(f.Settings.DataRoot, "config", "system.json"), """{"desktop":{"core":{"controlToken":"{{vault:missing.secret}}"}}}""");
        using var server = new GuardianHttpServer(f.Settings, f.Controller);
        using var lifetime = new CancellationTokenSource();
        server.Start();
        var loop = server.RunAsync(lifetime.Token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{f.Settings.HttpPort}") };

        // Read-only status does not require decrypting the control token.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/guardian/status")).StatusCode);
        // Command endpoint still fails closed.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/guardian/commands", new GuardianCommand())).StatusCode);

        lifetime.Cancel();
        await loop;
    }

    [Theory]
    [InlineData("accepted", "queued", "in_progress")]
    [InlineData("building", "build", "in_progress")]
    [InlineData("built", "build", "succeeded")]
    [InlineData("deploying", "deploy", "in_progress")]
    [InlineData("starting", "restart", "in_progress")]
    [InlineData("stopping", "restart", "in_progress")]
    [InlineData("recovering", "restart", "in_progress")]
    [InlineData("rolling-back", "rollback", "rolling_back")]
    [InlineData("rolled-back", "rollback", "rolled_back")]
    [InlineData("healthy", "idle", "succeeded")]
    [InlineData("stopped", "idle", "succeeded")]
    [InlineData("failed", "idle", "failed")]
    [InlineData("faulted", "idle", "failed")]
    [InlineData("interrupted", "idle", "failed")]
    [InlineData("exiting", "exit", "in_progress")]
    [InlineData("exited", "exit", "succeeded")]
    [InlineData("unexpected-phase", "unknown", "unknown")]
    public void StatusProjection_MapsPhasesToStageAndOutcome(string phase, string expectedStage, string expectedOutcome)
    {
        Assert.Equal(expectedStage, GuardianStatusProjection.MapStage(phase));
        Assert.Equal(expectedOutcome, GuardianStatusProjection.MapOutcome(phase));
    }

    private static async Task<JsonElement> WaitForPhaseAsync(HttpClient client, string expectedPhase)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            using var doc = JsonDocument.Parse(await client.GetStringAsync("/guardian/status"));
            if (doc.RootElement.GetProperty("phase").GetString() == expectedPhase)
                return doc.RootElement.Clone();
            await Task.Delay(20);
        }
        throw new TimeoutException($"Timed out waiting for phase={expectedPhase}");
    }
}
