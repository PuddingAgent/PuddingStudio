using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingExecution.Contracts;

namespace PuddingCliRuntime;

/// <summary>The native process is remote. Session selection, prompts, approval and stream validation stay in Core.</summary>
internal sealed class RemoteNodeCliTurnExecutor(CliLaunch launch, ICliSessionPort remote, bool resumeOnly) : ICliTurnExecutor
{
    public async Task<CliReceipt> RunAsync(string operation, string text, IReadOnlyList<string> tools,
        Func<string, string, JsonElement, CancellationToken, Task<CliToolResult>> reverse, CancellationToken ct,
        Func<string, CancellationToken, ValueTask>? onText = null,
        Func<CliStreamEvent, CancellationToken, ValueTask>? onEvent = null,
        IReadOnlyList<CliImageInput>? images = null)
    {
        if (images is { Count: > 0 }) return new(false, null, "cli.images_unsupported");
        if (launch.Driver is not ("codex" or "antigravity" or "agy")) return new(false, null, "cli.remote_unavailable");
        if (launch.Session is { TaskAssignment: true } or { TaskDiscussion: true })
            return new(false, null, "cli.remote_hub_unsupported");

        var started = Stopwatch.StartNew();
        var deadline = DateTimeOffset.UtcNow.Add(launch.Timeout);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(launch.Timeout);
        var token = timeout.Token;
        var handle = launch.Session?.Handle;
        var key = ExternalToolRuntimeBridge.Key(JsonSerializer.Serialize(new
        {
            remote.Lease, operation, launch.Driver, generation = launch.Session?.StateDirectory ?? launch.Journal
        }));
        OperationId Id(string phase) => new(ExternalToolRuntimeBridge.Key(key + "/" + phase));
        IExecutionStream Start(string phase, string action, object args)
        {
            var id = Id(phase);
            if (remote.FindCli(id) is { } known) return known;
            if (resumeOnly && phase is "open" or "send") throw new CliSessionFailure("cli.interrupted");
            return remote.StartCli(new(id, deadline), action, args, token);
        }

        IExecutionStream? sending = null;
        IExecutionStream? opening = null;
        try
        {
            if (handle == null)
            {
                var open = opening = Start("open", "open", new { driver = launch.Driver, cwd = ".", env = new { } });
                using var bytes = new MemoryStream();
                await foreach (var chunk in open.ReadAsync(0, token))
                {
                    if (chunk.Kind != OutputKind.CliEvent || bytes.Length + chunk.Data.Length > 4096) throw new InvalidDataException();
                    bytes.Write(chunk.Data.Span);
                }
                await RequireAsync(open, token);
                handle = JsonSerializer.Deserialize<JsonElement>(bytes.ToArray()).GetProperty("handle").GetString();
            }
            if (!Guid.TryParseExact(handle, "N", out _)) throw new InvalidDataException();
            sending = Start("send", "send", new { handle,
                turnFrames = new[] { new { type = "start", turnId = operation, text, model = launch.Session?.Model } } });
            var reader = new CliStreamReader(operation, launch.Driver, remote: true);
            var calls = new HashSet<string>(StringComparer.Ordinal);
            var output = new StringBuilder();
            long? first = null;
            bool done = false;
            int position = 0;
            await foreach (var (kind, frame) in FramesAsync(sending, token))
            {
                if (done || frame.GetProperty("turnId").GetString() != operation) throw new InvalidDataException();
                var type = frame.GetProperty("type").GetString();
                if (kind == OutputKind.HubRequest || type == "hub") throw new CliSessionFailure("cli.remote_hub_unsupported");
                if (kind == OutputKind.ApprovalRequest)
                {
                    if (type != "tool" || frame.GetProperty("name").GetString() != "studio_native_tool")
                        throw new CliSessionFailure("cli.remote_hub_unsupported");
                    var callId = frame.GetProperty("callId").GetString();
                    if (string.IsNullOrWhiteSpace(callId) || callId.Length > 160 || calls.Count >= 256 || !calls.Add(callId))
                        throw new InvalidDataException();
                    var phase = "answer/" + callId;
                    var answer = remote.FindCli(Id(phase));
                    if (answer == null)
                    {
                        var decision = await reverse(callId, "studio_native_tool", frame.GetProperty("args"), token);
                        answer = await remote.ReplyCliAsync(sending.OperationId, new(Id(phase), deadline),
                            new { handle, turnFrames = new[] { new
                                { type = "tool_result", turnId = operation, callId, allowed = decision.Allowed } } }, token);
                    }
                    await RequireAsync(answer, token);
                    continue;
                }
                if (kind != OutputKind.CliEvent) throw new InvalidDataException();
                if (type == "done") { done = true; continue; }
                var item = reader.Read(frame);
                // Replay to rebuild the validator and final text. Only forward the unconsumed suffix.
                var deliver = ++position > (launch.Session?.Delivered ?? 0);
                if (deliver && onEvent != null) await onEvent(item, token);
                if (item.Type == BridgeEventTypes.TextDelta)
                {
                    first ??= started.ElapsedMilliseconds;
                    var delta = item.Payload.GetProperty("delta").GetString()!;
                    output.Append(delta);
                    if (deliver && onText != null) await onText(delta, token);
                }
                if (deliver) launch.Session?.MarkDelivered?.Invoke(position);
            }
            if (!done) throw new InvalidDataException();
            if (output.Length == 0) return new(false, null, "cli.empty_reply");
            var native = new CliNativeAnswer(handle, output.ToString(),
                new(null, null, null, null, first, started.ElapsedMilliseconds), launch.Session?.Model);
            return new(true, launch.Session == null ? native.Text : JsonSerializer.Serialize(native, JsonSerializerOptions.Web), null);
        }
        catch (OperationCanceledException)
        {
            if (!launch.HostStopping.IsCancellationRequested && (sending ?? opening) is { } active)
                await active.CancelAsync(default);
            ct.ThrowIfCancellationRequested();
            return new(false, null, "cli.timeout");
        }
        catch (CliSessionFailure error) { return new(false, null, error.Message); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidDataException or InvalidOperationException)
        {
            if (!launch.HostStopping.IsCancellationRequested && (sending ?? opening) is { } active)
                await active.CancelAsync(default);
            return new(false, null, error is InvalidOperationException ? "cli.remote_unavailable" : "cli.invalid_reply");
        }
        finally
        {
            if (!launch.HostStopping.IsCancellationRequested && handle != null &&
                (launch.Session == null || launch.PeerReply))
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    var ending = remote.StartCli(new(OperationId.New(), DateTimeOffset.UtcNow.AddSeconds(5)),
                        "close", new { handle }, close.Token);
                    await ending.WaitAsync(close.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
                { /* Offline handles are bounded by the node lease. */ }
            }
        }
    }

    private static async Task<OperationReceipt> RequireAsync(IExecutionStream stream, CancellationToken ct)
    {
        var receipt = await stream.WaitAsync(ct);
        if (receipt.State == OperationState.Completed && receipt.ExitCode is null or 0) return receipt;
        throw new CliSessionFailure(receipt.ErrorCode switch
        {
            "node.deadline" or "node.timeout" or "node.cancelled" => "cli.timeout",
            "cli.remote_hub_unsupported" or "cli.handle_invalid" or "cli.busy" or "cli.invalid_reply" or
            "cli.model_http_unsupported" or "cli.model_forbidden" or "cli.turn_rejected" or
            "cli.rate_limited" or "cli.auth_required" or "cli.execution_failed" => receipt.ErrorCode,
            _ => "cli.remote_unavailable"
        });
    }

    // Wire chunks may split a UTF-8 character, or coalesce lines. Parse only complete frames.
    private static async IAsyncEnumerable<(OutputKind, JsonElement)> FramesAsync(IExecutionStream stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var line = new MemoryStream();
        OutputKind? kind = null;
        ulong sequence = 0;
        await foreach (var chunk in stream.ReadAsync(0, ct))
        {
            if (chunk.Sequence != ++sequence || kind != null && kind != chunk.Kind) throw new InvalidDataException();
            var data = chunk.Data;
            while (!data.IsEmpty)
            {
                kind = chunk.Kind;
                int newline = data.Span.IndexOf((byte)'\n');
                int length = newline < 0 ? data.Length : newline;
                if (line.Length + length > 1024 * 1024) throw new InvalidDataException();
                line.Write(data.Span[..length]);
                if (newline < 0) break;
                yield return (chunk.Kind, JsonSerializer.Deserialize<JsonElement>(line.GetBuffer().AsSpan(0, (int)line.Length)));
                line.SetLength(0);
                kind = null;
                data = data[(length + 1)..];
            }
        }
        if ((await RequireAsync(stream, ct)).LastSequence != sequence || line.Length != 0) throw new InvalidDataException();
    }
}
