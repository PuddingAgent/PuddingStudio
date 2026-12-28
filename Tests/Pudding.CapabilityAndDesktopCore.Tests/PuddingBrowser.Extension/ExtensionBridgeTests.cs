using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using PuddingBrowser.Extension;

namespace Pudding.CapabilityAndDesktopCore.Tests;

[Trait("Component", "PuddingBrowser.Extension")]
public sealed class ExtensionBridgeTests : IDisposable
{
    private static readonly ShareOwner Owner = new("ws", "agent", "session", "chat", "user");
    private readonly ExtensionBridge _bridge = new(() => 8123);
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
    private CancellationToken Deadline => _timeout.Token;
    public void Dispose() => _timeout.Dispose();

    [Fact]
    public void ComponentAndTestProcessStayIsolated()
    {
        CapabilitySuiteBoundary.AssertReferences("PuddingBrowser.Extension");
        var names = ProductionBoundaryVerifier.ReadComponentDependencies("PuddingBrowser.Extension", GetType().Assembly);
        // Some test builds reference the framework's netstandard facade as well.
        Assert.All(names, name => Assert.True(name == "netstandard"
            || name.StartsWith("System.", StringComparison.Ordinal), $"Unexpected dependency: {name}"));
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
        using var link = await ExtensionSocketPair.Open(bridge, code, true, Deadline);
        await link.Server.WaitAsync(Deadline);
        Assert.NotNull((await bridge.ExecuteAsync(Owner, new("snapshot"), Deadline)).Error);
    }

    [Fact]
    public async Task OneTimeCodeBindsOnlyOneOwnerAndReadOnlyIsEnforced()
    {
        var code = Code(_bridge);
        using var link = await ExtensionSocketPair.Open(_bridge, code, false, Deadline);
        await link.Verify(code);
        using var replay = await ExtensionSocketPair.Open(_bridge, code, true, Deadline);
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
    public async Task ReadAndScrollSendOnlyRelevantViewOptions()
    {
        var code = Code(_bridge);
        using var link = await ExtensionSocketPair.Open(_bridge, code, true, Deadline);
        await link.Verify(code);
        var snapshot = _bridge.ExecuteAsync(Owner,
            new("snapshot", Text: "omit", Mode: "controls", Offset: 25), Deadline);
        var frame = await link.Read();
        var read = frame.GetProperty("command");
        Assert.Equal(3, read.EnumerateObject().Count());
        Assert.Equal(25, read.GetProperty("offset").GetInt32());
        Assert.Equal("controls", read.GetProperty("mode").GetString());
        await link.Send(new { id = frame.GetProperty("id"), value = new { pageVersion = "v" } });
        Assert.Null((await snapshot).Error);

        var scroll = _bridge.ExecuteAsync(Owner,
            new("scroll", ExpectedPageVersion: "v", DeltaY: 600, Mode: "text", Offset: 50), Deadline);
        frame = await link.Read();
        var move = frame.GetProperty("command");
        Assert.False(move.TryGetProperty("offset", out _));
        Assert.Equal("text", move.GetProperty("mode").GetString());
        Assert.Equal("v", move.GetProperty("expectedPageVersion").GetString());
        await link.Send(new { id = frame.GetProperty("id"), value = new { dispatched = false, reason = "stale_snapshot" } });
        Assert.False((await scroll).Value!.Value.GetProperty("dispatched").GetBoolean());
    }

    [Fact]
    public async Task InvalidActionsAreRejectedAndStopInterruptsPendingWrite()
    {
        var code = Code(_bridge);
        using var link = await ExtensionSocketPair.Open(_bridge, code, true, Deadline);
        await link.Verify(code);
        foreach (var command in new TabCommand[] { new("evaluate"), new("click", "e1"), new("fill", "e1", "v"),
            new("click", null, "v"), new("scroll", ExpectedPageVersion: "v", DeltaY: 2001),
            new("snapshot", Mode: "invalid"), new("snapshot", Offset: 1), new("snapshot", Mode: "text", Offset: -1),
            new("snapshot", Mode: "controls", Offset: 1_000_001),
            new("scroll", ExpectedPageVersion: "v", DeltaY: 30, Mode: "invalid") })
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
        using var link = await ExtensionSocketPair.Open(_bridge, code, true, Deadline);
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
        using var link = await ExtensionSocketPair.Open(_bridge, code, true, Deadline);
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
    private sealed class ExtensionSocketPair(WebSocket peer, WebSocket accepted, Task server, CancellationToken deadline) : IDisposable
    {
        public Task Server => server;

        public static async Task<ExtensionSocketPair> Open(ExtensionBridge bridge, string[] code, bool write, CancellationToken ct)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            var remote = await listener.AcceptTcpClientAsync(ct);
            var peer = WebSocket.CreateFromStream(client.GetStream(), false, null, Timeout.InfiniteTimeSpan);
            var accepted = WebSocket.CreateFromStream(remote.GetStream(), true, null, Timeout.InfiniteTimeSpan);
            var link = new ExtensionSocketPair(peer, accepted, bridge.ServeAsync(accepted, CancellationToken.None), ct);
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
                await peer.SendAsync(bytes[..4], WebSocketMessageType.Text, false, deadline);
                bytes = bytes[4..];
            }
            await peer.SendAsync(bytes, WebSocketMessageType.Text, true, deadline);
        }

        public async Task<JsonElement> Read()
        {
            var buffer = new byte[4096];
            int length = 0;
            while (length < buffer.Length)
            {
                var frame = await peer.ReceiveAsync(buffer.AsMemory(length), deadline);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                length += frame.Count;
                if (frame.EndOfMessage)
                    return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, length));
            }
            throw new InvalidDataException("Test command exceeded 4 KiB.");
        }

        public void Dispose()
        {
            peer.Dispose();
            accepted.Dispose();
        }
    }
}
