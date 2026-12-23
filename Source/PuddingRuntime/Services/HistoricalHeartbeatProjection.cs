using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Models;
using PuddingCode.Platform;

namespace PuddingRuntime.Services;

/// <summary>Only compact verified scheduler envelopes when rebuilding a cold prefix.</summary>
internal static class HistoricalHeartbeatProjection
{
    internal static bool Candidate(ChatMessage m) =>
        m is { Role: ChatRole.User, IsContextSummary: false, SourceMessageId.Length: > 0,
            ContentParts: not { Count: > 0 }, ToolCalls: not { Count: > 0 },
            AudioArtifactIds: not { Count: > 0 }, VisualArtifactIds: not { Count: > 0 } }
        && m.Content?.Contains("── 系统心跳 ──", StringComparison.Ordinal) == true;

    internal static int Apply(List<ChatMessage> history, IReadOnlyList<ChatMessageRow> rows,
        string sessionId, Action<ChatMessage, ChatMessage>? register = null)
    {
        var index = rows.Where(r => r.SessionId == sessionId && !string.IsNullOrEmpty(r.MessageId))
            .GroupBy(r => r.MessageId).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        string? previous = null;
        var count = 0;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var m = history[i];
            if (!Candidate(m)) continue;
            if (!index.TryGetValue(m.SourceMessageId!, out var row)
                || row.Role != "user" || row.ContentPartsJson != null || row.Content != m.Content
                || !TryRead(row, out var signature, out var brief))
            {
                previous = null;
                continue;
            }
            // Preserve the last instance of each run of equivalent instructions, including A→B→A.
            if (signature == previous && brief.Length < row.Content.Length)
            {
                var replacement = m with { Content = brief };
                register?.Invoke(m, replacement);
                history[i] = replacement;
                count++;
            }
            previous = signature;
        }
        return count;
    }

    private static bool TryRead(ChatMessageRow row, out string signature, out string brief)
    {
        signature = brief = "";
        if (string.IsNullOrWhiteSpace(row.MetadataJson)) return false;
        try
        {
            if (JsonNode.Parse(row.MetadataJson) is not JsonObject origin
                || origin["source"]?.GetValue<string>() != "heartbeat"
                || origin["message_fabric_from_kind"]?.GetValue<string>() != "system"
                || JsonNode.Parse(row.Content) is not JsonObject body
                || body["schema"]?.GetValue<string>() != "pudding-message"
                || body["message_type"]?.GetValue<string>() != "heartbeat"
                || body["from"]?["kind"]?.GetValue<string>() != "system"
                || body["context"]?["text"]?.GetValue<string>().StartsWith("── 系统心跳 ──", StringComparison.Ordinal) != true
                || body["metadata"] is not JsonObject meta || meta["source"]?.GetValue<string>() != "heartbeat")
                return false;

            var delta = new JsonObject { ["event"] = "历史自动心跳，规则同后续心跳" };
            foreach (var key in new[] { "message_id", "created_at", "created_at_iso" })
                if (body.Remove(key, out var value)) delta[key] = value;
            foreach (var key in new[]
            {
                "idle_duration_seconds", "queue_wait_seconds", "min_idle_seconds", "max_idle_seconds",
                "heartbeat_seq", "local_time_iso", "availability_state", "pending_count",
                "active_task_id", "active_goal_id", "active_sub_agent_id",
            })
                if (meta.Remove(key, out var value)) delta[key] = value;
            signature = body.ToJsonString();
            brief = delta.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }
}
