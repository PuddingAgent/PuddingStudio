using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using PuddingBrowser.Extension;

namespace Pudding.CapabilityAndDesktopCore.Tests;

[Trait("Component", "PuddingBrowser.Extension")]
public sealed class ExtensionBridgeTests
{
    private static readonly ShareOwner Owner = new("ws", "agent", "session", "chat", "user");
    private readonly ExtensionBridge _bridge = new(() => 8123);
    private static CancellationToken Deadline => new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token;

    [Fact]
    public void ComponentAndTestProcessStayIsolated()
    {
        CapabilitySuiteBoundary.AssertReferences("PuddingBrowser.Extension");
        var names = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingBrowser.Extension", GetType().Assembly);
        Assert.All(names, name => Assert.StartsWith("System.", name));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("replace")]
    [InlineData("expire")]
    public async Task InvalidatedCodeNeverConnects(string reason)
    {
        var clock = new TestTimeProvider();
        var bridge = new ExtensionBridge(() => 8123, clock);
        var code = Code(bridge);
        switch (reason)
        {
            case "stop": bridge.Stop(Owner); break;
            case "replace": Code(bridge); break;
            case "expire": clock.Advance(TimeSpan.FromMinutes(2)); break;
        }
        using var link = await Link.Open(bridge, code, true);
        await link.Server.WaitAsync(Deadline);
        Assert.NotNull((await bridge.ExecuteAsync(Owner, new("snapshot"), Deadline)).Error);
    }

    [Fact]
    public async Task OneTimeCodeBindsOnlyOneOwnerAndReadOnlyIsEnforced()
    {
        var code = Code(_bridge);
        using var link = await Link.Open(_bridge, code, false);
        await link.Verify(code);
        using var replay = await Link.Open(_bridge, code, true);
        await replay.Server.WaitAsync(Deadline);
        Assert.NotNull(_bridge.Pair(Owner).Error);
        foreach (var other in new[] { Owner with { Workspace = "other" }, Owner with { Session = "other" },
            Owner with { Agent = "other" }, Owner with { Conversation = "other" }, Owner with { User = "other" } })
        {
            Assert.NotNull((await _bridge.ExecuteAsync(other, new("snapshot"), Deadline)).Error);
            _bridge.Stop(other);
        }
        foreach (var command in new TabCommand[] { new("click", "e1", "v"), new("fill", "e1", "v", "x"),
            new("scroll", ExpectedPageVersion: "v", DeltaY: 100) })
            Assert.Contains("仅允许阅读", (await _bridge.ExecuteAsync(Owner, command, Deadline)).Error);
        await link.Send(new { ping = true });
        var snapshot = _bridge.ExecuteAsync(Owner, new("snapshot"), Deadline);
        var sent = await link.Read();
        Assert.Equal("snapshot", sent.GetProperty("command").GetProperty("action").GetString());
        await link.Send(new { id = sent.GetProperty("id"), value = new { pageVersion = "v" } }, fragment: true);
        Assert.Equal("v", (await snapshot).Value!.Value.GetProperty("pageVersion").GetString());
        _bridge.Stop(Owner);
        await link.Server.WaitAsync(Deadline);
    }

    [Fact]
    public async Task InvalidActionsAreRejectedAndStopInterruptsPendingWrite()
    {
        var code = Code(_bridge);
        using var link = await Link.Open(_bridge, code, true);
        await link.Verify(code);
        foreach (var command in new TabCommand[] { new("evaluate"), new("click", "e1"), new("fill", "e1", "v"),
            new("click", null, "v"), new("scroll", ExpectedPageVersion: "v", DeltaY: 2001) })
            Assert.NotNull((await _bridge.ExecuteAsync(Owner, command, Deadline)).Error);

        var pending = _bridge.ExecuteAsync(Owner, new("fill", "e1", "v", "hello"), Deadline);
        var sent = (await link.Read()).GetProperty("command");
        Assert.Equal("hello", sent.GetProperty("text").GetString());
        Assert.Equal("v", sent.GetProperty("expectedPageVersion").GetString());
        Assert.Contains("仍在执行", (await _bridge.ExecuteAsync(Owner, new("snapshot"), Deadline)).Error);
        _bridge.Stop(Owner);
        Assert.Contains("未知", (await pending).Error);
        await link.Server.WaitAsync(Deadline);
        Assert.NotNull((await _bridge.ExecuteAsync(Owner, new("snapshot"), Deadline)).Error);
    }

    [Fact]
    public async Task UnexpectedReplyIdFailsClosed()
    {
        var code = Code(_bridge);
        using var link = await Link.Open(_bridge, code, true);
        await link.Verify(code);
        var pending = _bridge.ExecuteAsync(Owner, new("click", "e2", "v"), Deadline);
        await link.Read();
        await link.Send(new { id = "unrelated", value = new { ok = true } });
        await link.Server.WaitAsync(Deadline);
        Assert.NotNull((await pending).Error);
    }

    [Fact]
    public async Task CancellationAfterDispatchEndsTheShare()
    {
        var code = Code(_bridge);
        using var link = await Link.Open(_bridge, code, true);
        await link.Verify(code);
        using var cancel = new CancellationTokenSource();
        var pending = _bridge.ExecuteAsync(Owner, new("click", "e1", "v"), cancel.Token);
        await link.Read();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await link.Server.WaitAsync(Deadline);
        Assert.NotNull((await _bridge.ExecuteAsync(Owner, new("snapshot"), Deadline)).Error);
    }

    private static string[] Code(ExtensionBridge bridge)
    {
        var parts = bridge.Pair(Owner).Value!.Value.GetProperty("code").GetString()!.Split('.');
        Assert.Equal("8123", parts[0]);
        return parts;
    }

    // Use real framed sockets without starting an HTTP host.
    private sealed class Link(WebSocket peer, WebSocket accepted, Task server) : IDisposable
    {
        public Task Server => server;

        public static async Task<Link> Open(ExtensionBridge bridge, string[] code, bool write)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, Deadline);
            var remote = await listener.AcceptTcpClientAsync(Deadline);
            var peer = WebSocket.CreateFromStream(client.GetStream(), false, null, Timeout.InfiniteTimeSpan);
            var accepted = WebSocket.CreateFromStream(remote.GetStream(), true, null, Timeout.InfiniteTimeSpan);
            var link = new Link(peer, accepted, bridge.ServeAsync(accepted, Deadline));
            await link.Send(new { ticket = code[1], write });
            return link;
        }

        public async Task Verify(string[] code) =>
            Assert.Equal(code[2], (await Read()).GetProperty("proof").GetString());

        public async Task Send(object value, bool fragment = false)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value).AsMemory();
            if (fragment)
            {
                await peer.SendAsync(bytes[..4], WebSocketMessageType.Text, false, Deadline);
                bytes = bytes[4..];
            }
            await peer.SendAsync(bytes, WebSocketMessageType.Text, true, Deadline);
        }

        public async Task<JsonElement> Read()
        {
            var buffer = new byte[4096];
            var frame = await peer.ReceiveAsync(buffer.AsMemory(), Deadline);
            Assert.True(frame.EndOfMessage);
            return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, frame.Count));
        }

        public void Dispose()
        {
            peer.Dispose();
            accepted.Dispose();
        }
    }
}
