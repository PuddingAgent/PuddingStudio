using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingNode.Control;

namespace PuddingNode.Agent.Tests;

public sealed partial class CliSessionTests
{
    [Fact]
    public async Task RealLoopbackRestartsCoreDuringToolRequestWithNoDuplicateEventsOrApproval()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        using var endpoint = new NodeEndpoint("127.0.0.1", ((IPEndPoint)probe.LocalEndpoint).Port, "plain", true);
        probe.Stop();
        var config = new NodeConfig { Endpoint = new(endpoint.Url), TransportMode = endpoint.Mode };
        await using var node = new NodeEngine(_dir, _executor);
        var events = new List<string>();
        int approvals = 0;
        async Task RunCore(bool restart)
        {
            using var core = new NodeControl(Path.Combine(_dir, "core.sqlite"), TimeProvider.System,
                NullLogger<NodeControl>.Instance, endpoint);
            await using var listener = new NodeListener(core);
            await listener.StartAsync(Ct);
            if (!restart)
            {
                using var join = new ControlClient(config);
                await join.EnrollAsync(core.Invite("w").Token, "fixture", Ct);
            }
            using var link = new ControlClient(config);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = link.RunAsync(node, [new() { Key = "os", Value = "windows" }], message =>
            {
                if (message == "Connected") connected.TrySetResult();
            }, stop.Token);
            try
            {
                await connected.Task.WaitAsync(Ct);
                if (!restart) core.BindNew("w", "a", new(Guid.Parse(Assert.Single(core.List("w")).NodeId)));
                using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                var launch = new CliLaunch("unused", "unused", "codex", null, _dir, "unused", false, TimeSpan.FromSeconds(15))
                    { Remote = core.Resolve("w", "a")!, HostStopping = shutdown.Token };
                var sessions = new CliSessionRunner(Path.Combine(_dir, "core-sessions"));
                Task<CliSessionReply> Turn(string id) => sessions.ExecuteAsync(new(new(new("w", "u", "a"), "chat", id, 1,
                    HubMode.Standalone, "助手", _dir, HubPermissions.Discover, [], DateTimeOffset.MaxValue, 1, 1),
                    id, "hello-" + id, new("codex", "v1")), launch, [],
                    (_, name, args, _) =>
                    {
                        Assert.Equal("studio_native_tool", name);
                        Assert.Equal("git status", args.GetProperty("command").GetString());
                        if (!restart)
                        {
                            shutdown.Cancel();
                            shutdown.Token.ThrowIfCancellationRequested();
                        }
                        approvals++;
                        return Task.FromResult(new CliToolResult(true, "allow_once"));
                    }, (window, _) => Task.FromResult(new CliHistory(window, [])), shutdown.Token,
                    onEvent: (item, _) => { events.Add(item.Type); return ValueTask.CompletedTask; });

                if (!restart)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Turn("one"));
                    Assert.Equal([BridgeEventTypes.ThinkingDelta, BridgeEventTypes.ToolCallStarted], events);
                    return;
                }
                var first = await Turn("one");
                Assert.Equal([BridgeEventTypes.ThinkingDelta, BridgeEventTypes.ToolCallStarted,
                    BridgeEventTypes.ToolCallFinished, BridgeEventTypes.TextDelta], events);
                Assert.Equal(1, approvals);
                Assert.Contains("hello-one", first.Answer.Text);
                Assert.Equal(first, await Turn("one"));
                Assert.Equal(4, events.Count);
                var second = await Turn("two");
                Assert.Equal("resume", second.Reason);
                Assert.Equal(first.Answer.Handle, second.Answer.Handle);
                Assert.Equal(first.Answer.Text.Split('/')[0], second.Answer.Text.Split('/')[0]);
                Assert.Contains("hello-two", second.Answer.Text);
                Assert.Equal(2, approvals);

                var hung = await (launch with { Timeout = TimeSpan.FromMilliseconds(700) }).Executor().RunAsync("hang", "hang", [],
                    (_, _, _, _) => throw new InvalidOperationException(), Ct);
                Assert.Equal("cli.timeout", hung.Reason);
            }
            finally
            {
                await stop.CancelAsync();
                try { await running; } catch (OperationCanceledException) { }
                await listener.StopAsync(Ct);
            }
        }
        await RunCore(false);
        await RunCore(true);
    }
}
