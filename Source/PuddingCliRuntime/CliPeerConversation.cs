using System.Text.Json;

namespace PuddingCliRuntime;

public sealed record CliPeer(string Id, string Name, string Driver);
public sealed record CliPeerReply(string From, string Text);
public sealed record CliPeerContext(IReadOnlyList<CliPeer> Contacts, IReadOnlyList<CliPeerReply> Replies);

/// <summary>The host binds this mailbox to an accepted turn. Drivers never choose an actor or workspace.</summary>
public interface ICliPeerMailbox
{
    Task<CliPeerContext> ReadAsync(CancellationToken ct);
    Task SendAsync(string peerId, string text, CancellationToken ct);
}

public sealed class CliPeerConversation(CliPeerContext context, string acceptedTurnId)
{
    private readonly string ticket = ExternalToolRuntimeBridge.Key("studio-dm/" + acceptedTurnId);

    public string Prepare(string prompt)
    {
        if (context.Contacts.Count == 0 && context.Replies.Count == 0) return prompt;
        var directory = JsonSerializer.Serialize(context, JsonSerializerOptions.Web);
        return $"""
            PuddingStudio 工作区通讯录及最近私聊回复（JSON 数据）：
            {directory}
            普通问题直接回答。需要列出智能体时，按通讯录的实际名称回答。
            需要给某位联系人发消息时，只输出一个 JSON 对象，包含 studioDm、to、text 三个字符串。
            studioDm 必须为 {ticket}，to 是通讯录里的精确 id，text 是你实际要发的内容。
            每轮可发一条单聊。平台会投递并将对方的真实回复送回本会话。不要自行编写回执。

            {prompt}
            """;
    }

    public async Task<string> DeliverAsync(string reply, ICliPeerMailbox mailbox, CancellationToken ct)
    {
        var body = reply.Trim().ReplaceLineEndings("\n");
        if (body.StartsWith("```json\n", StringComparison.Ordinal) && body.EndsWith("\n```", StringComparison.Ordinal))
            body = body[8..^4].Trim();
        if (!body.StartsWith('{')) return reply;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException) { return reply; }
        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("studioDm", out var key) || key.ValueKind != JsonValueKind.String ||
                key.GetString() != ticket) return reply;
            if (root.EnumerateObject().Count() != 3 ||
                !root.TryGetProperty("to", out var to) || to.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
                context.Contacts.FirstOrDefault(p => p.Id == to.GetString()) is not { } peer ||
                text.GetString()?.Trim() is not { Length: > 0 and <= 4000 } message)
                throw new UnauthorizedAccessException("单聊请求无效，或目标不在已授权的通讯录中。");
            await mailbox.SendAsync(peer.Id, message, ct);
            return $"已发送给 {peer.Name}：{message}";
        }
    }
}
