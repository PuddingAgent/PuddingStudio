using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace PuddingPlatform.Services.Mobile;

public sealed record ClientPresenceHeartbeat(string? DeviceId, string ClientKind, string FocusState, string? ActiveWorkspaceId,
    string? ActiveSessionId, string? ActiveTaskId);

public sealed class UserPresenceTracker
{
    private readonly ConcurrentDictionary<(string User, string Device), (ClientPresenceHeartbeat Focus, DateTimeOffset Time)> _beats = new();

    public void Beat(string user, ClientPresenceHeartbeat focus, DateTimeOffset now) =>
        _beats[(user, focus.DeviceId ?? focus.ClientKind)] = (focus, now);

    public bool ShouldEscalate(string user, string workspace, DateTimeOffset now, int offlineSeconds, int desktopSeconds)
    {
        foreach (var (key, beat) in _beats)
        {
            if (key.User != user) continue;
            var age = (now - beat.Time).TotalSeconds;
            if (beat.Focus.ClientKind == "mobile_app" && age <= offlineSeconds) return false;
            if (beat.Focus.ClientKind != "mobile_app" && beat.Focus.FocusState == "focused" &&
                beat.Focus.ActiveWorkspaceId == workspace && age <= desktopSeconds) return false;
        }
        return true;
    }

    internal void Prune(DateTimeOffset before)
    {
        foreach (var pair in _beats)
            if (pair.Value.Time < before) _beats.TryRemove(pair);
    }
}

public sealed class MobileConnections
{
    private sealed record MobileSubscription(string User, string Device, WebSocket Socket, Channel<byte[]> Frames,
        (long Chat, long Task) Start);
    private readonly ConcurrentDictionary<Guid, MobileSubscription> _sockets = new();
    public bool Online(string device) => _sockets.Values.Any(c => c.Device == device);
    public bool Connected(string user) => _sockets.Values.Any(c => c.User == user);

    internal (long Chat, long Task)? StartFor(string user) =>
        _sockets.Values.Where(s => s.User == user).MinBy(s => s.Start)?.Start;

    public void Disconnect(string? device)
    {
        foreach (var socket in _sockets.Values)
            if (device == null || socket.Device == device) socket.Socket.Abort();
    }

    public void Publish(string user, string workspaceId, string eventType, object payload)
    {
        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = Guid.NewGuid().ToString("N"), eventType, workspaceId, occurredAtUtc = DateTimeOffset.UtcNow, payload
        }, JsonSerializerOptions.Web);
        foreach (var client in _sockets.Values)
            if (client.User == user && !client.Frames.Writer.TryWrite(frame))
                client.Socket.Abort(); // force a slow consumer to reconnect and reconcile from the inbox
    }

    public async Task RunAsync(VerifiedDevice device, WebSocket socket, (long Chat, long Task) start, CancellationToken ct)
    {
        var key = Guid.NewGuid();
        var frames = Channel.CreateBounded<byte[]>(64);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sockets[key] = new(device.UserId, device.DeviceId, socket, frames, start);
        var writer = WriteAsync();
        var reader = ReadAsync();
        try
        {
            await Task.WhenAny(reader, writer);
        }
        finally
        {
            _sockets.TryRemove(key, out _);
            await stop.CancelAsync();
            try { await Task.WhenAll(reader, writer); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        async Task WriteAsync()
        {
            await foreach (var frame in frames.Reader.ReadAllAsync(stop.Token))
                await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Text, true, stop.Token);
        }

        async Task ReadAsync()
        {
            var buffer = new byte[1024];
            while (socket.State == WebSocketState.Open)
            {
                var message = await socket.ReceiveAsync(buffer.AsMemory(), stop.Token);
                if (message.MessageType == WebSocketMessageType.Close) break;
            }
        }
    }
}
