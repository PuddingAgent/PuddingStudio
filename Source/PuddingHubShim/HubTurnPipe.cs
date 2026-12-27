using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingAgentHub.Contracts;

namespace PuddingHubShim;

/// <summary>A current-user-only endpoint for one accepted turn. One bounded request per connection.</summary>
public sealed class HubTurnPipe : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly Task serving;
    public string Name { get; } = "pudding-hub-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));

    private readonly Func<CancellationToken, Task<InterjectionBatch?>>? takePending;

    public HubTurnPipe(Func<string, JsonElement, CancellationToken, Task<JsonElement>> invoke, Func<int, bool> allowClient, CancellationToken ct,
        Func<CancellationToken, Task<InterjectionBatch?>>? takePending = null)
    {
        this.takePending = takePending;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        serving = ServeAsync(invoke, allowClient, lifetime.Token);
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    private async Task ServeAsync(Func<string, JsonElement, CancellationToken, Task<JsonElement>> invoke, Func<int, bool> allowClient, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                if (!OperatingSystem.IsWindows() || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || !allowClient(pid)) continue;
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct);
                exchange.CancelAfter(TimeSpan.FromSeconds(30));
                var token = exchange.Token;
                byte[] size = new byte[4];
                await pipe.ReadExactlyAsync(size, token);
                var count = BinaryPrimitives.ReadInt32LittleEndian(size);
                if (count is < 1 or > 128_000) continue;
                var bytes = new byte[count];
                await pipe.ReadExactlyAsync(bytes, token);
                byte[] response;
                InterjectionBatch? pending = null;
                try
                {
                    var req = JsonSerializer.Deserialize<HubPipeRequest>(bytes, HubWire.Json);
                    if (req?.Arguments.ValueKind != JsonValueKind.Object) throw new HubException(HubError.InvalidRequest);
                    var result = await invoke(req.Command, req.Arguments, token);
                    if (takePending != null && await takePending(token) is { } batch)
                    {
                        var fields = result.ValueKind == JsonValueKind.Object
                            ? result.EnumerateObject().ToDictionary(p => p.Name, p => p.Value)
                            : new Dictionary<string, JsonElement> { ["result"] = result };
                        fields["pending_interjections"] = JsonSerializer.Deserialize<JsonElement>(batch.ToJson());
                        result = JsonSerializer.SerializeToElement(fields);
                        pending = batch;
                    }
                    response = JsonSerializer.SerializeToUtf8Bytes(new { result }, HubWire.Json);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    pending = null;
                    var error = e switch { HubException h => h.Code.ToString(), JsonException => "InvalidRequest",
                        UnauthorizedAccessException => "Forbidden", _ => "DeliveryUnavailable" };
                    var peerIds = e is HubException { Code: HubError.Forbidden } denied ? denied.TurnPeerIds : null;
                    var budget = e is HubException { Code: HubError.MessageBudgetExceeded or HubError.HopBudgetExceeded } b ? b : null;
                    var candidates = e is HubException { Code: HubError.InvalidTaskId or HubError.AmbiguousTaskId
                        or HubError.TaskNotFoundOrNotYours } lookup ? lookup.DisplayKeyCandidates : null;
                    response = JsonSerializer.SerializeToUtf8Bytes(
                        new HubPipeError(error, peerIds, budget?.RemainingMessageBudget, budget?.RemainingHopBudget, candidates), HubWire.Json);
                }
                BinaryPrimitives.WriteInt32LittleEndian(size, response.Length);
                await pipe.WriteAsync(size, token);
                await pipe.WriteAsync(response, token);
                await pipe.FlushAsync(token);
                if (pending != null) await pending.ConfirmAsync();
            }
            catch (IOException) { /* Client disconnected. The next call has its own connection. */ }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* Exchange deadline. */ }
        }
    }

    private sealed record HubPipeRequest(string Command, JsonElement Arguments);
    private sealed record HubPipeError(string Error,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? TurnPeerIds,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RemainingMessageBudget = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RemainingHopBudget = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DisplayKeyCandidates = null);

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { await serving; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { lifetime.Dispose(); }
    }
}
