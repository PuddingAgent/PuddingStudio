using PuddingCode.Models;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>Per-request references only. If the source leaves the window, the next result is full again.</summary>
internal sealed class ObservationProjection
{
    private readonly Dictionary<string, ToolCall> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Name, string Args), (string Id, string Content)> _visible = new();

    internal string? Observe(ChatMessage message)
    {
        if (message is { Role: ChatRole.Assistant, ToolCalls: { } calls })
            foreach (var tc in calls)
                if (tc.Name is "file_read" or "search_grep" or "list_dir" or "shell" or "goal_read")
                    _calls[tc.Id] = tc;

        if (message is not { Role: ChatRole.Tool, ToolCallId: { } id, Content: { } content }
            || !_calls.Remove(id, out var call)) return null;
        var key = (call.Name, call.ArgumentsJson);
        var hadSource = _visible.Remove(key, out var source);
        if (message.ContentParts is { Count: > 0 } || message.VisualArtifactIds is { Count: > 0 }
            || message.AudioArtifactIds is { Count: > 0 } || content.Length is < 400 or > 8192
            || !content.StartsWith($"✅ Tool '{call.Name}' succeeded (exit=0):\n", StringComparison.Ordinal)
            || content.Contains("context-handoff", StringComparison.Ordinal)
            || content.Contains("_context_handoff", StringComparison.Ordinal)
            || content.Contains("TRUNCATED", StringComparison.Ordinal)
            || content.Contains(".pudding/context-tool-results", StringComparison.Ordinal)
            || call.Name == "goal_read" && !content.Contains("\"partial\":true", StringComparison.Ordinal))
            return null;

        // A second explicit reread receives the original again, even before compaction.
        if (hadSource)
        {
            if (source.Content == content)
                return $"[复读 {call.Name} 成功，参数和结果与 {source.Id} 完全相同，再读返回原文]";
            if (call.Name == "file_read" && Delta(source.Content, content, source.Id) is { } delta)
                return delta;
        }
        _visible[key] = (id, content);
        return null;
    }

    private static string? Delta(string previous, string current, string id)
    {
        var a = previous.Split('\n');
        var b = current.Split('\n');
        int head = 0, tail = 0, min = Math.Min(a.Length, b.Length);
        while (head < min && a[head] == b[head]) head++;
        while (tail < min - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        if (head == 0 || head + tail < 5) return null;
        var replacement = string.Join('\n', b, head, b.Length - head - tail);
        var summary = $"[file_read 成功，相对 {id} 的正文（不含工具首行）自第 {head} 行起删 {a.Length - head - tail} 行，新增 {b.Length - head - tail} 行如下，再读返回原文]\n{replacement}";
        return summary.Length < current.Length / 2 ? summary : null;
    }
}
