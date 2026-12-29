using System.Collections.Concurrent;
using System.Text.Json;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

internal sealed class CliProcessException(string code) : IOException(code);

internal sealed partial class NodeExecutor
{
    private readonly ConcurrentDictionary<string, CliProcess> _sessions = new();
    private readonly SemaphoreSlim _capacity = new(8);

    public void CloseSessions()
    {
        foreach (var key in _sessions.Keys) Close(key);
    }

    private void Close(string key)
    {
        if (!_sessions.TryRemove(key, out var cli)) return;
        try { cli.Dispose(); }
        finally { _capacity.Release(); }
    }

    private async Task SessionAsync(ToolCall call, JsonElement args, string cwd, Emit emit, CancellationToken ct)
    {
        if (call.Tool == "cli.session.open")
        {
            var driver = args.GetProperty("driver").GetString();
            var command = driver switch
            {
                "codex" => Locate("codex", ["app-server", "--listen", "stdio://"]),
                "agy" or "antigravity" => Locate("agy", ["acp", "--stdio", "--sandbox"]),
                _ => throw new CliProcessException("cli.unsupported_driver")
            };
            var env = args.TryGetProperty("env", out var variables)
                ? variables.Deserialize<Dictionary<string, string>>() ?? throw new InvalidDataException() : [];
            var handle = Guid.NewGuid().ToString("N");
            if (!_capacity.Wait(0))
            {
                // Retire only an idle handle. Core rebuilds the brief on the next explicit turn.
                foreach (var entry in _sessions.OrderBy(pair => pair.Value.LastUse))
                {
                    if (!entry.Value.Reader.Wait(0)) continue;
                    Close(entry.Key);
                    break;
                }
                if (!_capacity.Wait(0)) throw new CliProcessException("cli.capacity");
            }
            bool registered = false;
            try
            {
                var process = new ProcessGroup(cwd, command.Path, command.Args, guard, env);
                var opened = new CliProcess(process, call.Lease, driver == "codex");
                _sessions[handle] = opened;
                registered = true;
                ct.ThrowIfCancellationRequested();
                await opened.OpenAsync(cwd, ct);
                ct.ThrowIfCancellationRequested();
                opened.Reader.Release();
                emit(OutputKind.CliEvent, JsonSerializer.SerializeToUtf8Bytes(new { handle, driver }));
                _ = OnExitAsync();
                async Task OnExitAsync()
                {
                    try { await process.WaitAsync(default); }
                    catch (InvalidOperationException) { } // Concurrent close.
                    finally { Close(handle); }
                }
            }
            catch
            {
                if (registered) Close(handle);
                else _capacity.Release();
                throw;
            }
            return;
        }

        var key = args.GetProperty("handle").GetString() ?? throw new InvalidDataException();
        if (!_sessions.TryGetValue(key, out var active) || !active.Lease.Equals(call.Lease))
            throw new CliProcessException("cli.handle_invalid");
        if (call.Tool is "cli.session.close" or "cli.session.cancel")
        {
            // A cancelled RPC can leave unread provider frames. Retire the whole handle.
            Close(key);
            return;
        }
        var frames = args.GetProperty("turnFrames");
        if (frames.GetArrayLength() != 1) throw new InvalidDataException();
        var frame = frames[0];
        var turn = frame.GetProperty("turnId").GetString() ?? throw new InvalidDataException();
        switch (frame.GetProperty("type").GetString())
        {
            case "tool_result":
                active.Reply(turn, frame.GetProperty("callId").GetString()!, frame.GetProperty("allowed").GetBoolean());
                break;
            case "start":
                if (!active.Reader.Wait(0)) throw new CliProcessException("cli.busy");
                try { await active.TurnAsync(turn, frame, emit, ct); }
                catch { Close(key); throw; }
                finally { active.LastUse = Environment.TickCount64; active.Reader.Release(); }
                break;
            default: throw new InvalidDataException();
        }
    }
}

/// <summary>Only live RPC state. No transcript, prompt cache, recovery or policy decisions.</summary>
internal sealed partial class CliProcess(ProcessGroup process, Lease lease, bool codex) : IDisposable
{
    private readonly CancellationTokenSource _closed = new();
    private readonly Task _drain = DrainAsync(process.Error);
    public long LastUse { get; set; } = Environment.TickCount64;

    private static async Task DrainAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
    private readonly byte[] _buffer = new byte[8192];
    private int _start, _end, _id;
    private string _thread = "";
    private sealed record Pending(string Turn, string Call, TaskCompletionSource<bool> Answer);
    private volatile Pending? _pending;
    public Lease Lease => lease;
    public SemaphoreSlim Reader { get; } = new(0, 1);

    public void Dispose()
    {
        _closed.Cancel();
        process.Dispose();
        _drain.GetAwaiter().GetResult();
    }

    public void Reply(string turn, string call, bool allowed)
    {
        if (_pending is not { } pending || pending.Turn != turn || pending.Call != call ||
            !pending.Answer.TrySetResult(allowed)) throw new CliProcessException("cli.approval_invalid");
    }

    private async Task WriteAsync(object message, CancellationToken ct)
    {
        await process.Input.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(message), ct);
        await process.Input.WriteAsync("\n"u8.ToArray(), ct);
        await process.Input.FlushAsync(ct);
    }

    private async Task<JsonElement> ReadAsync(CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await process.Output.ReadAsync(_buffer, ct);
                if (_end == 0) throw new CliProcessException("cli.worker_failed");
            }
            int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            int stop = newline < 0 ? _end : newline;
            if (line.Length + stop - _start > 1024 * 1024) throw new LimitException();
            line.Write(_buffer, _start, stop - _start);
            _start = stop;
            if (newline < 0) continue;
            _start++;
            if (line.Length != 0) return JsonSerializer.Deserialize<JsonElement>(line.GetBuffer().AsSpan(0, (int)line.Length));
        }
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct)
    {
        int id = ++_id;
        await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
        while (true)
        {
            var msg = await ReadAsync(ct);
            if (!msg.TryGetProperty("id", out var response)) continue;
            if (msg.TryGetProperty("method", out _) || response.ToString() != id.ToString() ||
                !msg.TryGetProperty("result", out var result)) throw new CliProcessException("cli.launch_failed");
            return result;
        }
    }

    public async Task OpenAsync(string cwd, CancellationToken token)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token, _closed.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = startup.Token;
        if (codex)
        {
            await CallAsync("initialize", new { clientInfo = new { name = "pudding_node", version = "1.0" },
                capabilities = new { experimentalApi = true } }, ct);
            await WriteAsync(new { method = "initialized" }, ct);
            var opened = await CallAsync("thread/start", new { cwd, ephemeral = true, sandbox = "read-only",
                approvalPolicy = "untrusted", config = new Dictionary<string, object>
                {
                    ["features.apps"] = false, ["features.plugins"] = false, ["mcp_servers"] = new { }
                } }, ct);
            _thread = opened.GetProperty("thread").GetProperty("id").GetString()!;
        }
        else
        {
            await CallAsync("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, ct);
            var opened = await CallAsync("session/new", new { cwd, mcpServers = Array.Empty<object>() }, ct);
            _thread = opened.GetProperty("sessionId").GetString()!;
        }
        if (string.IsNullOrWhiteSpace(_thread)) throw new CliProcessException("cli.launch_failed");
    }
}
