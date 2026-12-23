using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PuddingRuntime.Services;

/// <summary>
/// Deterministic, prefix-cache-safe outbound projection for canonical <c>pudding-message</c>
/// JSON envelopes before sending history to the LLM.
/// <para>
/// Canonical JSON stays intact in durable history / DB for UI, audit, and <c>TryParse</c>;
/// outbound requests strip repetitive JSON framing and collapse recurring identical system
/// heartbeats while preserving the first occurrence in the active window.
/// </para>
/// </summary>
internal static class OutboundEnvelopeProjector
{
    internal const string CompactHeartbeatPlaceholder = "(系统心跳：指令同前序完整心跳，按既定规则继续推进)";

    /// <summary>
    /// Projects a user message for outbound LLM requests. Non-envelope messages are returned as-is.
    /// When <paramref name="seenHeartbeatSignatures"/> is supplied, the first occurrence of each
    /// identical system heartbeat body in the outbound sequence keeps its full body, and subsequent
    /// identical heartbeats collapse to a compact delta so earlier cached prefix bytes never shift.
    /// </summary>
    internal static string ProjectForLlm(string content, ISet<string>? seenHeartbeatSignatures = null)
    {
        if (string.IsNullOrEmpty(content)
            || content[0] != '{'
            || !content.Contains("\"pudding-message\"", StringComparison.Ordinal))
        {
            return content;
        }

        try
        {
            if (JsonNode.Parse(content) is not JsonObject root
                || root["schema"]?.GetValue<string>() != "pudding-message")
            {
                return content;
            }

            var text = root["context"]?["text"]?.GetValue<string>();
            if (string.IsNullOrEmpty(text))
                return content;

            var messageType = root["message_type"]?.GetValue<string>() ?? "message";
            var messageId = root["message_id"]?.GetValue<string>();
            var fromKind = root["from"]?["kind"]?.GetValue<string>();
            var fromId = root["from"]?["id"]?.GetValue<string>();
            var fromDisplay = root["from"]?["display_name"]?.GetValue<string>();
            var createdIso = root["created_at_iso"]?.GetValue<string>();
            var replyTo = root["reply_to_message_id"]?.GetValue<string>();
            var meta = root["metadata"] as JsonObject;

            var body = text;
            var isSystemHeartbeat = string.Equals(messageType, "heartbeat", StringComparison.OrdinalIgnoreCase)
                && string.Equals(fromKind, "system", StringComparison.OrdinalIgnoreCase);

            if (isSystemHeartbeat && seenHeartbeatSignatures is not null)
            {
                var sig = ComputeBodySignature(text);
                if (!seenHeartbeatSignatures.Add(sig))
                    body = CompactHeartbeatPlaceholder;
            }

            var header = new StringBuilder(128);
            header.Append("[pudding-message type=").Append(messageType);
            if (!string.IsNullOrWhiteSpace(messageId))
                header.Append(" id=").Append(messageId);

            if (!string.IsNullOrWhiteSpace(fromKind) || !string.IsNullOrWhiteSpace(fromId))
            {
                header.Append(" from=").Append(fromKind ?? "unknown").Append(':').Append(fromId ?? "unknown");
                if (!string.IsNullOrWhiteSpace(fromDisplay))
                    header.Append('(').Append(fromDisplay).Append(')');
            }

            var localIso = meta?["local_time_iso"]?.GetValue<string>();
            var displayIso = isSystemHeartbeat && !string.IsNullOrWhiteSpace(localIso) ? localIso : createdIso;
            if (!string.IsNullOrWhiteSpace(displayIso))
                header.Append(" at=").Append(TrimFractionalSeconds(displayIso));

            if (!string.IsNullOrWhiteSpace(replyTo))
                header.Append(" reply_to=").Append(replyTo);

            if (meta is not null)
            {
                if (isSystemHeartbeat)
                {
                    var seq = meta["heartbeat_seq"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(seq))
                        header.Append(" seq=").Append(seq);
                }

                var idle = meta["idle_duration_seconds"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(idle))
                    header.Append(" idle=").Append(idle).Append('s');

                if (isSystemHeartbeat)
                {
                    var minIdle = meta["min_idle_seconds"]?.GetValue<string>();
                    var maxIdle = meta["max_idle_seconds"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(minIdle) && !string.IsNullOrWhiteSpace(maxIdle))
                        header.Append(" interval=").Append(minIdle).Append('-').Append(maxIdle).Append('s');

                    var queueWait = meta["queue_wait_seconds"]?.GetValue<string>();
                    if (int.TryParse(queueWait, out var q) && q > 0)
                        header.Append(" q=").Append(q).Append('s');

                    var state = meta["availability_state"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(state))
                        header.Append(" state=").Append(state);

                    var pending = meta["pending_count"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(pending))
                        header.Append(" pending=").Append(pending);

                    var activeTask = meta["active_task_id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(activeTask))
                        header.Append(" task=").Append(activeTask);

                    var activeGoal = meta["active_goal_id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(activeGoal))
                        header.Append(" goal=").Append(activeGoal);

                    var activeSub = meta["active_sub_agent_id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(activeSub))
                        header.Append(" sub=").Append(activeSub);
                }

                var subAgentId = meta["sub_agent_id"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(subAgentId))
                    header.Append(" sub_agent=").Append(subAgentId);

                if (string.Equals(meta["requires_response"]?.GetValue<string>(), "false", StringComparison.OrdinalIgnoreCase))
                    header.Append(" no_reply=true");
            }

            if (isSystemHeartbeat && !header.ToString().Contains("no_reply=true", StringComparison.Ordinal))
                header.Append(" no_reply=true");

            header.Append("]\n").Append(body);
            var projected = header.ToString();
            return projected.Length < content.Length ? projected : content;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return content;
        }
    }

    private static string ComputeBodySignature(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())));

    private static string TrimFractionalSeconds(string iso)
    {
        var dot = iso.IndexOf('.');
        if (dot < 0) return iso;
        var tz = iso.IndexOfAny(['+', '-', 'Z', 'z'], dot);
        return tz < 0 ? iso[..dot] : string.Concat(iso.AsSpan(0, dot), iso.AsSpan(tz));
    }
}
