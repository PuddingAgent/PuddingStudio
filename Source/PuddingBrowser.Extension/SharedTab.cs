using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingBrowser.Extension;

/// <summary>One reader and at most one in-flight command. Never replay a write after an uncertain result.</summary>
internal sealed class SharedTab(WebSocket socket, bool canWrite)
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly Lock _gate = new();
    private bool _ready;
    private bool _stopped;
    private Pending? _pending;
    private sealed record Pending(string Id, TaskCompletionSource<TabReply> Result);

    public bool CanWrite => canWrite;

    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _pending?.Result.TrySetResult(new(Error: "共享已中断，操作结果未知。请检查页面，切勿自动重试。"));
        }
        socket.Abort();
    }

    public async Task<TabReply> ExecuteAsync(TabCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = new Pending(Guid.NewGuid().ToString("N"), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            if (!_ready || _stopped) return new(Error: "标签页尚未就绪，请检查扩展连接。");
            if (_pending != null) return new(Error: "上一项操作仍在执行，请稍后再观察页面。");
            _pending = request;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await SendAsync(new { id = request.Id, command }, timeout.Token);
            return await request.Result.Task.WaitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException
            or InvalidOperationException or IOException)
        {
            Stop();
            ct.ThrowIfCancellationRequested();
            return new(Error: "连接超时或中断。操作可能已执行，请检查页面后重新共享，切勿自动重试。");
        }
        finally
        {
            lock (_gate) _pending = null;
        }
    }

    public async Task RunAsync(string proof, CancellationToken ct)
    {
        await SendAsync(new { proof }, ct);
        lock (_gate) _ready = true;
        var buffer = new byte[128 * 1024];
        while (!ct.IsCancellationRequested)
        {
            var reply = await ReadAsync(socket, buffer, ct);
            if (reply.TryGetProperty("ping", out var ping) && ping.ValueKind == JsonValueKind.True) continue;

            Pending? pending;
            lock (_gate) pending = _pending;
            if (pending == null || !reply.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String || id.GetString() != pending.Id) return;
            TabReply result;
            if (reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                && error.GetString() is { Length: > 0 and <= 256 } reason)
                result = new(Error: reason);
            else if (reply.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object)
                result = new(value);
            else return;
            if (!pending.Result.TrySetResult(result)) return;
        }
    }

    private ValueTask SendAsync(object message, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, WireJson).AsMemory(),
            WebSocketMessageType.Text, true, ct);

    internal static async Task<JsonElement> ReadAsync(WebSocket socket, byte[] bytes, CancellationToken ct)
    {
        int length = 0;
        while (length < bytes.Length)
        {
            var frame = await socket.ReceiveAsync(bytes.AsMemory(length), ct);
            if (frame.MessageType != WebSocketMessageType.Text) break;
            length += frame.Count;
            if (!frame.EndOfMessage) continue;
            var message = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, length));
            if (message.ValueKind == JsonValueKind.Object) return message;
            break;
        }
        throw new InvalidDataException("Expected a bounded text message.");
    }
}
