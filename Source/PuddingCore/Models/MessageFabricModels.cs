namespace PuddingCode.Models;

/// <summary>Endpoint kinds supported by the message fabric.</summary>
public static class MessageEndpointKinds
{
    public const string User = "user";
    public const string Agent = "agent";
    public const string ExternalAgent = "external_agent";
    public const string Room = "room";
    public const string Connector = "connector";
    public const string System = "system";
}

/// <summary>
/// 消息驱动工作的**规范授权主体身份**（single source）。
/// 为什么必须唯一：一个 Turn 的授权主体由「消息发送者端点」派生，而人工授权命令
/// （/authorize）写入的也是同一个主体。历史上两条路径各自派生（命令侧
/// gateway:H(channelType,externalUserId)，执行侧 fabric:H(kind,id)），派生输入与
/// 前缀均不同，永不可能匹配 —— Feishu 通道的人工兜底因此永久无效（发现 W，控制反转）。
/// 任何新增通道都必须调用本函数，不得自行派生通道专属前缀。
/// </summary>
public static class MessagePrincipalIdentity
{
    /// <summary>由发送者端点（kind + id）派生稳定主体标识。</summary>
    public static string FromSender(string senderKind, string senderId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(senderKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(senderId);

        var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes($"{senderKind}\n{senderId}")))
            .ToLowerInvariant();
        return $"fabric:{hash[..32]}";
    }
}


/// <summary>Message audience modes.</summary>
public static class MessageAudiences
{
    public const string Direct = "direct";
    public const string Room = "room";
    public const string Broadcast = "broadcast";
}

/// <summary>Content type constants for message envelopes.</summary>
public static class MessageContentTypes
{
    public const string Text = "text";
    public const string Audio = "audio";
    public const string Image = "image";
    /// <summary>本地文件（PDF/文档/压缩包）出站消息；载荷细则由 connector 元数据描述。</summary>
    public const string File = "file";
    /// <summary>System heartbeat / proactive check-in messages.</summary>
    public const string Heartbeat = "heartbeat";
}

/// <summary>Visibility modes for room transcripts and deliveries.</summary>
public static class MessageVisibilities
{
    public const string Public = "public";
    public const string Private = "private";
    public const string System = "system";
}

/// <summary>Durable delivery states for endpoint inboxes.</summary>
public static class MessageDeliveryStatuses
{
    public const string Queued = "queued";
    public const string Delivering = "delivering";
    public const string Retrying = "retrying";
    public const string Delivered = "delivered";
    public const string DeadLetter = "dead_letter";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";
}

/// <summary>
/// How an Agent-targeted delivery is consumed. Execute deliveries may start a
/// canonical Turn; notify deliveries are appended to the Agent conversation
/// without waking the model.
/// </summary>
public static class MessageDeliveryHandlingModes
{
    public const string Execute = "execute";
    public const string Notify = "notify";
}

/// <summary>Stable Agent-to-Agent message intents understood by Message Fabric.</summary>
public static class MessageIntents
{
    public const string Inform = "inform";
    public const string Ask = "ask";
    public const string RequestReview = "request_review";
    public const string Delegate = "delegate";
    public const string ReportResult = "report_result";
    public const string AgentReply = "agent_reply";
    public const string SubAgentResult = "subagent_result";

    public static readonly IReadOnlySet<string> AgentToolAllowed =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Inform,
            Ask,
            RequestReview,
            Delegate,
            ReportResult,
        };
}

/// <summary>
/// Central intent policy. Unknown/legacy intents remain executable, but no
/// message receives an automatic reply unless the protocol explicitly asks for
/// one. This fail-closed response rule prevents accidental A-to-B-to-A loops.
/// </summary>
public static class MessageDeliveryPolicy
{
    public const string IntentMetadataKey = "intent";
    public const string RequiresResponseMetadataKey = "requires_response";
    // The requester's continuation is a turn in its own right, never another request.
    public const string ReplyFollowUpMetadataKey = "reply_follow_up";

    public static bool IsReplyFollowUp(IReadOnlyDictionary<string, string>? metadata)
        => string.Equals(Get(metadata, IntentMetadataKey), MessageIntents.AgentReply, StringComparison.OrdinalIgnoreCase)
           && Get(metadata, "source") == "conversation_reply_projection"
           && Get(metadata, "reply_to_message_id") != null
           && Get(metadata, ReplyFollowUpMetadataKey) == "true";

    /// <summary>
    /// Process-internal ingress hint: execute this delivery through the durable
    /// ADR-059 Conversation Turn pipeline instead of the legacy direct Runtime
    /// path. HTTP clients must not be allowed to set this metadata themselves.
    /// </summary>
    public const string CanonicalTurnMetadataKey = "canonical_turn";

    public static string ResolveHandlingMode(
        IReadOnlyDictionary<string, string>? metadata)
    {
        var intent = Get(metadata, IntentMetadataKey);
        var explicitlyRequiresResponse = TryReadBoolean(
            Get(metadata, RequiresResponseMetadataKey));

        if (explicitlyRequiresResponse == true || IsReplyFollowUp(metadata))
            return MessageDeliveryHandlingModes.Execute;

        return intent?.ToLowerInvariant() switch
        {
            MessageIntents.Inform
                or MessageIntents.ReportResult
                or MessageIntents.AgentReply
                => MessageDeliveryHandlingModes.Notify,
            _ => MessageDeliveryHandlingModes.Execute,
        };
    }

    public static bool RequiresResponse(
        IReadOnlyDictionary<string, string>? metadata)
    {
        if (IsReplyFollowUp(metadata))
            return false;

        var explicitValue = TryReadBoolean(
            Get(metadata, RequiresResponseMetadataKey));
        if (explicitValue.HasValue)
            return explicitValue.Value;

        var intent = Get(metadata, IntentMetadataKey);
        return string.Equals(intent, MessageIntents.Ask, StringComparison.OrdinalIgnoreCase)
               || string.Equals(intent, MessageIntents.RequestReview, StringComparison.OrdinalIgnoreCase)
               || string.Equals(intent, MessageIntents.Delegate, StringComparison.OrdinalIgnoreCase);
    }

    public static bool RequiresCanonicalTurn(
        IReadOnlyDictionary<string, string>? metadata)
        => TryReadBoolean(Get(metadata, CanonicalTurnMetadataKey)) == true;

    public static string NormalizeHandlingMode(
        string? value,
        IReadOnlyDictionary<string, string>? metadata = null)
        => string.Equals(value, MessageDeliveryHandlingModes.Notify, StringComparison.OrdinalIgnoreCase)
            ? MessageDeliveryHandlingModes.Notify
            : string.Equals(value, MessageDeliveryHandlingModes.Execute, StringComparison.OrdinalIgnoreCase)
                ? MessageDeliveryHandlingModes.Execute
                : ResolveHandlingMode(metadata);

    private static string? Get(
        IReadOnlyDictionary<string, string>? metadata,
        string key)
    {
        if (metadata is null)
            return null;

        foreach (var pair in metadata)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
                return pair.Value;
        }

        return null;
    }

    private static bool? TryReadBoolean(string? value)
    {
        if (bool.TryParse(value, out var parsed))
            return parsed;
        if (string.Equals(value, "1", StringComparison.Ordinal))
            return true;
        if (string.Equals(value, "0", StringComparison.Ordinal))
            return false;
        return null;
    }
}

/// <summary>Address of a message endpoint such as a user, agent, room, connector, or system actor.</summary>
public sealed record MessageAddress
{
    public required string Kind { get; init; }
    public required string Id { get; init; }
    public string? WorkspaceId { get; init; }
    public string? DisplayName { get; init; }
}

/// <summary>A first-class participant in a room; users and agents share this model.</summary>
public sealed record RoomParticipant
{
    public required string ParticipantId { get; init; }
    public required string RoomId { get; init; }
    public required string Kind { get; init; }
    public required string EndpointId { get; init; }
    public string? DisplayName { get; init; }
    public string? AvatarUrl { get; init; }
    public bool CanSend { get; init; } = true;
    public bool CanReceive { get; init; } = true;
    public string Status { get; init; } = "available";
}

/// <summary>Bidirectional message envelope submitted by any message client.</summary>
public sealed record MessageEnvelope
{
    public string MessageId { get; init; } = Guid.NewGuid().ToString("N");
    public required MessageAddress From { get; init; }
    public required IReadOnlyList<MessageAddress> To { get; init; }
    public string? RoomId { get; init; }
    public string? ConversationId { get; init; }
    public string? ReplyToMessageId { get; init; }
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public required string Audience { get; init; }
    public required string Visibility { get; init; }
    public string ContentType { get; init; } = "text";
    public required string Content { get; init; }
    public int Priority { get; init; }
    public long CreatedAt { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>Room transcript draft produced by routing a message.</summary>
public sealed record RoomMessageDraft
{
    public required string RoomId { get; init; }
    public required string MessageId { get; init; }
    public required MessageAddress From { get; init; }
    public required string Audience { get; init; }
    public required string Visibility { get; init; }
    public required string Content { get; init; }
    public required long CreatedAt { get; init; }
    public string? ConversationId { get; init; }
    public string? ReplyToMessageId { get; init; }
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();
}

/// <summary>Per-target delivery draft produced by routing a message.</summary>
public sealed record MessageDeliveryDraft
{
    public required string DeliveryId { get; init; }
    public required string MessageId { get; init; }
    public required MessageAddress Target { get; init; }
    public int Priority { get; init; }
    public string HandlingMode { get; init; } = MessageDeliveryHandlingModes.Execute;
}

/// <summary>Routing output containing one room message and zero or more endpoint deliveries.</summary>
public sealed record MessageRoutePlan
{
    public required string MessageId { get; init; }
    public required RoomMessageDraft RoomMessage { get; init; }
    public required IReadOnlyList<MessageDeliveryDraft> Deliveries { get; init; }
}

/// <summary>Result returned after a message has been accepted by the message system.</summary>
public sealed record MessageSendResult
{
    public required string MessageId { get; init; }
    public required string? RoomId { get; init; }
    public required IReadOnlyList<string> DeliveryIds { get; init; }
}

/// <summary>Pull query for an endpoint inbox.</summary>
public sealed record MessageInboxQuery
{
    public required MessageAddress Endpoint { get; init; }
    public string? WorkspaceId { get; init; }
    public string? RoomId { get; init; }
    public int Limit { get; init; } = 20;
    public bool IncludeDelivered { get; init; }
}

/// <summary>Atomic claim request for a durable endpoint delivery.</summary>
public sealed record MessageClaimRequest
{
    public required MessageAddress Endpoint { get; init; }
    public string? WorkspaceId { get; init; }
    public string? RoomId { get; init; }
    /// <summary>
    /// Optional exact delivery selected by a wake event. Recovery callers leave
    /// this null to claim the highest-priority queued delivery for the endpoint.
    /// </summary>
    public string? DeliveryId { get; init; }
    /// <summary>Optional execute/notify filter used by bounded recovery drains.</summary>
    public string? HandlingMode { get; init; }
    public required string ExecutionId { get; init; }
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Distinct endpoint scope with durable queued or retrying deliveries.
/// </summary>
public sealed record MessageDeliveryTarget
{
    public required string WorkspaceId { get; init; }
    public string? RoomId { get; init; }
    public required string TargetKind { get; init; }
    public required string TargetId { get; init; }
    public string HandlingMode { get; init; } = MessageDeliveryHandlingModes.Execute;
}

/// <summary>Inbox projection over a durable message delivery.</summary>
public sealed record MessageInboxItem
{
    public required string DeliveryId { get; init; }
    public required string MessageId { get; init; }
    public required string WorkspaceId { get; init; }
    public string? RoomId { get; init; }
    public string? ConversationId { get; init; }
    public string? ReplyToMessageId { get; init; }
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public required MessageAddress From { get; init; }
    public required MessageAddress Target { get; init; }
    public required string Content { get; init; }
    public required string Status { get; init; }
    public string HandlingMode { get; init; } = MessageDeliveryHandlingModes.Execute;
    public int Priority { get; init; }
    public int AttemptCount { get; init; }
    public long CreatedAt { get; init; }
    public long? AvailableAt { get; init; }
    public long? LeaseUntil { get; init; }
    public long? ReadAt { get; init; }
    public long? AckAt { get; init; }
    public string? ClaimedByExecutionId { get; init; }
    public string? LastError { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();
}

/// <summary>Payload carried by message.deliver events in the internal event pipeline.</summary>
public sealed record MessageDeliverEventPayload
{
    public required string MessageId { get; init; }
    public required string DeliveryId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string? RoomId { get; init; }
    public required MessageAddress From { get; init; }
    public required MessageAddress Target { get; init; }
    public required string Content { get; init; }
    /// <summary>
    /// Null for pre-V1.2 events; consumers derive the mode from metadata so an
    /// old serialized inform event cannot be misclassified as executable.
    /// </summary>
    public string? HandlingMode { get; init; }
    public string? ReplyToMessageId { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>Payload carried by agent.availability.changed events.</summary>
public sealed record AgentAvailabilityChangedEventPayload
{
    public required string WorkspaceId { get; init; }
    public required string AgentId { get; init; }
    public required string Status { get; init; }
    public string? RoomId { get; init; }
    public string? CurrentExecutionId { get; init; }
    public string? CurrentTask { get; init; }
}
