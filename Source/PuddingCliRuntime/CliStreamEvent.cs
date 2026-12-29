using System.Text.Json;
using PuddingAgentRuntimeBridge;

namespace PuddingCliRuntime;

public sealed record CliStreamEvent(string Type, JsonElement Payload)
{
    internal static CliStreamEvent Text(string delta) =>
        new(BridgeEventTypes.TextDelta, JsonSerializer.SerializeToElement(new { delta }));
}

// One validator per operation, including any attempt to reconcile a lost receipt.
internal sealed class CliStreamReader(string operation, string driver, bool remote = false)
{
    private readonly Dictionary<string, (string Name, string Category)> active = new(StringComparer.Ordinal);
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private int messages;
    private int characters;
    private int textLength;
    private int checkpoints;

    private static InvalidDataException Invalid() => new("Invalid CLI stream event.");

    private static string Field(JsonElement frame, string name, int max, bool allowEmpty = false)
    {
        if (!frame.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } s || s.Length > max || (!allowEmpty && s.Length == 0))
            throw Invalid();
        return s;
    }

    private static int Integer(JsonElement frame, string name)
    {
        if (!frame.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number)) throw Invalid();
        return number;
    }

    public CliStreamEvent Read(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object || Field(frame, "turnId", 1024) != operation) throw Invalid();
        var kind = Field(frame, "type", 16);
        if (kind == "delta")
        {
            var delta = Field(frame, "delta", 16000 - textLength);
            textLength += delta.Length;
            return CliStreamEvent.Text(delta);
        }
        if (kind is "thinking" or "progress")
        {
            var delta = Field(frame, "delta", 512);
            if (++messages > 130 || (characters += delta.Length) > 17000) throw Invalid();
            return new(BridgeEventTypes.ThinkingDelta, JsonSerializer.SerializeToElement(new { delta, kind, cliDriver = driver }));
        }

        if (kind == "tool_checkpoint")
        {
            var fingerprint = Field(frame, "fingerprint", 64);
            // At most one per minute from the worker, bounded even for a malformed stream.
            if (seen.Count < 256 || fingerprint.Length != 64 || !fingerprint.All(char.IsAsciiHexDigitLower)
                || ++checkpoints > 1440) throw Invalid();
            return new(BridgeEventTypes.ToolCheckpoint, JsonSerializer.SerializeToElement(new { fingerprint }));
        }

        var toolCallId = Field(frame, "callId", 160);
        if (string.IsNullOrWhiteSpace(toolCallId)) throw Invalid();
        if (kind == "tool_start")
        {
            var name = Field(frame, "name", 128);
            var category = Field(frame, "category", 8);
            var arguments = Field(frame, "arguments", 1024);
            if (string.IsNullOrWhiteSpace(name) || category is not ("read" or "write" or "shell" or "mcp" or "other")
                || seen.Count >= 256 || !seen.Add(toolCallId)) throw Invalid();
            using var json = JsonDocument.Parse(arguments);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            active.Add(toolCallId, (name, category));
            return new(BridgeEventTypes.ToolCallStarted, JsonSerializer.SerializeToElement(new
                { toolCallId, name, arguments, category, cliDriver = driver }));
        }
        if (kind != "tool_end" && !(remote && kind == "tool_result") || !active.TryGetValue(toolCallId, out var tool)) throw Invalid();
        var output = Field(frame, "output", 512, allowEmpty: true);
        var exitCode = Integer(frame, "exitCode");
        var durationMs = Integer(frame, "durationMs");
        if (durationMs < 0) throw Invalid();
        active.Remove(toolCallId);
        return new(BridgeEventTypes.ToolCallFinished, JsonSerializer.SerializeToElement(new
        {
            toolCallId, name = tool.Name, category = tool.Category, cliDriver = driver,
            exitCode, durationMs, output, error = exitCode == 0 ? null : output.Length > 0 ? output : $"退出码 {exitCode}"
        }));
    }
}
