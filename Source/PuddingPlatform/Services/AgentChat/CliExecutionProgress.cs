using System.Security.Cryptography;
using System.Text.Json;
using PuddingAgentRuntimeBridge;
using PuddingCode.Runtime;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>Per-attempt observer for validated CLI events, before journal batching.</summary>
internal sealed class CliExecutionProgress(
    RuntimeExecutionIdentity identity, IExecutionProgressRegistry registry, ILogger logger)
{
    // The CLI stream bounds the number of visible calls. Pair by ID so parallel
    // tools may finish out of order, but never use IDs or timings as progress.
    private readonly Dictionary<string, string> _arguments = new(StringComparer.Ordinal);

    public void Observe(TurnExecutionEvent evt)
    {
        var payload = evt.Payload;
        if (evt.IsTerminal || payload.ValueKind != JsonValueKind.Object) return;
        try
        {
            switch (evt.Type)
            {
                case BridgeEventTypes.ThinkingDelta:
                    Report("cli.activity");
                    break;
                case BridgeEventTypes.ToolCheckpoint when Read(payload, "fingerprint") is { Length: 64 } digest:
                    Report("cli.tool.completed", digest);
                    break;
                case BridgeEventTypes.TextDelta:
                    var text = Read(payload, "delta");
                    if (!string.IsNullOrWhiteSpace(text)) Report("cli.text", Fingerprint(text));
                    break;
                case BridgeEventTypes.ToolCallStarted when Read(payload, "toolCallId") is { } id:
                    _arguments.TryAdd(id, Read(payload, "arguments") ?? "");
                    Report("cli.tool.started");
                    break;
                case BridgeEventTypes.ToolCallFinished when Read(payload, "toolCallId") is { } id:
                    if (!_arguments.Remove(id, out var arguments)) break;
                    Report("cli.tool.completed", Fingerprint(new
                    {
                        name = Read(payload, "name"), arguments,
                        exitCode = payload.GetProperty("exitCode").GetInt32(),
                        output = Read(payload, "output")
                    }));
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not report CLI progress for run {RunId}", identity.RunId);
        }
    }

    private void Report(string stage, string? fingerprint = null) => registry.Report(new ExecutionProgressSignal
    {
        Identity = identity,
        Kind = fingerprint is null ? ExecutionProgressKind.Liveness : ExecutionProgressKind.Meaningful,
        Stage = stage,
        Fingerprint = fingerprint
    });

    private static string? Read(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Fingerprint<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
