using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.MessageGateway;

/// <summary>
/// Projects committed terminal replies to durable Connector deliveries.
/// A projection retry reuses the same MessageId, while connector retry remains
/// an independent MessageDelivery and never re-executes the Agent.
/// </summary>
public sealed class ConversationReplyProjectionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ConversationReplyProjectionWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var projected = await ProjectBatchAsync(stoppingToken);
                if (projected == 0)
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[MessageGateway] Reply projection loop failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public async Task<int> ProjectBatchAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var messageSystem = scope.ServiceProvider.GetRequiredService<IMessageSystem>();
        var imageGeneration =
            scope.ServiceProvider.GetRequiredService<IImageGenerationService>();
        var visionArtifacts =
            scope.ServiceProvider.GetRequiredService<VisionArtifactStorageService>();

        var commands = await db.ChatExecutionCommands
            .Where(command =>
                (command.Status == "succeeded"
                 || command.Status == "failed"
                 || command.Status == "cancelled")
                && command.TerminalSequence != null
                && command.ReplyProjectedAt == null
                && command.MetadataJson != null
                && (command.MetadataJson.Contains(MessageGatewayMetadata.IsGatewayIngress)
                    || command.MetadataJson.Contains(MessageFabricTurnMetadata.IsIngress)))
            .OrderBy(command => command.CompletedAt)
            .Take(20)
            .ToListAsync(ct);

        var projected = 0;
        foreach (var command in commands)
        {
            var metadata = DeserializeMetadata(command.MetadataJson);
            if (IsTrue(Get(metadata, MessageFabricTurnMetadata.IsIngress)))
            {
                try
                {
                    if (await ProjectMessageFabricReplyAsync(
                            db,
                            messageSystem,
                            scope.ServiceProvider,
                            command,
                            metadata,
                            ct))
                    {
                        command.ReplyProjectedAt =
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        projected++;
                    }
                }
                catch (MessageTargetUnavailableException ex)
                {
                    // Permanent routing rejection is a terminal projection outcome,
                    // not a successful delivery. Keep the committed reply and its
                    // failure evidence; do not retry a dead child every five seconds.
                    metadata["reply_projection_status"] = "failed";
                    metadata["reply_projection_error_code"] = MessageTargetUnavailableException.ErrorCode;
                    metadata["reply_projection_target"] = ex.TargetId;
                    command.MetadataJson = JsonSerializer.Serialize(metadata, JsonOptions);
                    command.ReplyProjectedAt =
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    projected++;
                    logger.LogWarning(
                        "[MessageFabric] Reply projection rejected command={CommandId} target={TargetAgentId} code={Code}",
                        command.CommandId, ex.TargetId, MessageTargetUnavailableException.ErrorCode);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Isolate a retryable failure from the other replies in this
                    // batch. Stable reply IDs make the next attempt idempotent.
                    logger.LogError(ex,
                        "[MessageFabric] Reply projection retry pending command={CommandId}",
                        command.CommandId);
                }
                continue;
            }

            if (!IsTrue(Get(
                    metadata,
                    MessageGatewayMetadata.IsGatewayIngress)))
            {
                command.ReplyProjectedAt =
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                projected++;
                continue;
            }
            if (!string.Equals(
                    Get(metadata, MessageGatewayMetadata.ChannelType),
                    "feishu",
                    StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Get(metadata, MessageGatewayMetadata.ChannelType), "slack", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var connectorId = Get(metadata, MessageGatewayMetadata.ConnectorId);
            var externalConversationId = Get(
                metadata,
                MessageGatewayMetadata.ExternalConversationId);
            if (string.IsNullOrWhiteSpace(connectorId)
                || string.IsNullOrWhiteSpace(externalConversationId))
            {
                command.ReplyProjectedAt =
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                projected++;
                continue;
            }

            // A running connector stream owns this reply until it either creates
            // the durable final-card delivery or explicitly fails. Only a failed
            // stream falls back to the ordinary terminal text reply below.
            var streamProjection = await db.ConnectorStreamProjections
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    projection => projection.CommandId == command.CommandId
                                  && projection.ConnectorId == connectorId,
                    ct);
            if (streamProjection is not null
                && streamProjection.Status != ConnectorStreamProjectionStatuses.Failed)
            {
                continue;
            }

            var terminalEvent = await db.ConversationEvents
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    evt =>
                        evt.ConversationId == command.SessionId
                        && evt.Sequence == command.TerminalSequence,
                    ct);
            if (terminalEvent is null)
                continue;

            var presentation =
                ConversationTerminalMessageFormatter.Parse(terminalEvent.Payload);
            if (presentation is null)
            {
                command.ReplyProjectedAt =
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                projected++;
                continue;
            }

            var externalMessageId = Get(
                metadata,
                MessageGatewayMetadata.ExternalMessageId);
            if (string.Equals(Get(metadata, MessageGatewayMetadata.ChannelType), "slack", StringComparison.OrdinalIgnoreCase))
            {
                // Slack MVP is text-only. Do not run Feishu media/voice projections or consume their directives.
                var replyId = StableId("gateway-reply", command.CommandId, connectorId, externalMessageId ?? externalConversationId);
                metadata[MessageGatewayMetadata.ReplyProjectedMessageId] = replyId;
                metadata[MessageGatewayMetadata.IdempotencyKey] = replyId;
                await messageSystem.SendAsync(new MessageEnvelope
                {
                    MessageId = replyId,
                    From = new MessageAddress { Kind = MessageEndpointKinds.Agent, Id = command.AgentInstanceId, WorkspaceId = command.WorkspaceId },
                    To = [new MessageAddress { Kind = MessageEndpointKinds.Connector, Id = connectorId, WorkspaceId = command.WorkspaceId }],
                    RoomId = command.SessionId, ConversationId = command.SessionId, ReplyToMessageId = externalMessageId,
                    CorrelationId = command.SessionId, CausationId = command.TurnId, Audience = MessageAudiences.Direct,
                    Visibility = MessageVisibilities.Private, ContentType = MessageContentTypes.Text,
                    // 单一会话：渠道与 web 共用主会话，渠道不再被降级为状态提示，直接回正文。
                    Content = string.IsNullOrWhiteSpace(presentation.Content) ? $"Agent turn {command.Status}; no text reply." : presentation.Content,
                    Metadata = metadata
                }, ct);
                command.ReplyProjectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                projected++;
                continue;
            }
            var imageArtifactPlan =
                await FeishuImageArtifactProjection.CreatePlanAsync(
                    visionArtifacts,
                    logger,
                    command.WorkspaceId,
                    presentation.Content,
                    metadata,
                    ct);
            var plan = FeishuTtsProjection.CreatePlan(
                command.Status,
                imageArtifactPlan.TextContent ?? string.Empty,
                metadata);
            if (IsTrue(Get(
                    metadata,
                    MessageGatewayMetadata.VoiceToolSuppressFinalText)))
            {
                plan = new FeishuReplyProjectionPlan(
                    TextContent: null,
                    VoiceContent: null,
                    HasVoiceDirective: false);
            }

            string? replyMessageId = null;
            if (!string.IsNullOrWhiteSpace(plan.TextContent))
            {
                replyMessageId = StableId(
                    "gateway-reply",
                    command.CommandId,
                    connectorId,
                    externalMessageId ?? externalConversationId);
                metadata[MessageGatewayMetadata.ReplyProjectedMessageId] =
                    replyMessageId;
                metadata[MessageGatewayMetadata.IdempotencyKey] = replyMessageId;

                await messageSystem.SendAsync(
                    new MessageEnvelope
                    {
                        MessageId = replyMessageId,
                        From = new MessageAddress
                        {
                            Kind = MessageEndpointKinds.Agent,
                            Id = command.AgentInstanceId,
                            WorkspaceId = command.WorkspaceId,
                        },
                        To =
                        [
                            new MessageAddress
                            {
                                Kind = MessageEndpointKinds.Connector,
                                Id = connectorId,
                                WorkspaceId = command.WorkspaceId,
                            },
                        ],
                        RoomId = command.SessionId,
                        ConversationId = command.SessionId,
                        ReplyToMessageId = externalMessageId,
                        CorrelationId = command.SessionId,
                        CausationId = command.TurnId,
                        Audience = MessageAudiences.Direct,
                        Visibility = MessageVisibilities.Private,
                        ContentType = MessageContentTypes.Text,
                        Content = plan.TextContent,
                        Metadata = metadata,
                    },
                    ct);
            }

            string? ttsMessageId = null;
            if (!string.IsNullOrWhiteSpace(plan.VoiceContent))
            {
                ttsMessageId = await FeishuTtsProjection.QueueAsync(
                    messageSystem,
                    command.CommandId,
                    command.WorkspaceId,
                    command.AgentInstanceId,
                    connectorId,
                    command.SessionId,
                    command.TurnId,
                    externalMessageId,
                    externalConversationId,
                    plan.VoiceContent,
                    metadata,
                    ct);
            }
            var imageArtifactProjection =
                await FeishuImageArtifactProjection.QueueAsync(
                    imageArtifactPlan,
                    messageSystem,
                    command.CommandId,
                    command.WorkspaceId,
                    command.AgentInstanceId,
                    connectorId,
                    command.SessionId,
                    command.TurnId,
                    externalMessageId,
                    externalConversationId,
                    metadata,
                    ct);
            var imageProjection =
                await FeishuImageGenerationProjection.QueueAsync(
                    imageGeneration,
                    messageSystem,
                    logger,
                    command.Status,
                    presentation.Content,
                    command.CommandId,
                    command.WorkspaceId,
                    command.AgentInstanceId,
                    connectorId,
                    command.SessionId,
                    command.TurnId,
                    externalMessageId,
                    externalConversationId,
                    metadata,
                    ct);
            command.ReplyProjectedAt =
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            projected++;
            logger.LogInformation(
                "[MessageGateway] Reply projected command={CommandId} connector={ConnectorId} message={MessageId} voiceDirective={VoiceDirective} ttsMessage={TtsMessageId} imageArtifactDirective={ImageArtifactDirective} pureImage={PureImage} imageArtifactMessages={ImageArtifactMessageCount} imageArtifactFailures={ImageArtifactFailures} imageGenerationDirective={ImageGenerationDirective} imageGenerationMessages={ImageGenerationMessageCount} imageGenerationFailures={ImageGenerationFailures}",
                command.CommandId,
                connectorId,
                replyMessageId,
                plan.HasVoiceDirective,
                ttsMessageId,
                imageArtifactProjection.HasDirective,
                imageArtifactProjection.IsPureImage,
                imageArtifactProjection.MessageIds.Count,
                imageArtifactProjection.FailedImages,
                imageProjection.HasDirective,
                imageProjection.MessageIds.Count,
                imageProjection.FailedBlocks);
        }

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        return projected;
    }

    private async Task<bool> ProjectMessageFabricReplyAsync(
        PlatformDbContext db,
        IMessageSystem messageSystem,
        IServiceProvider services,
        PuddingPlatform.Data.Entities.ChatExecutionCommandEntity command,
        Dictionary<string, string> metadata,
        CancellationToken ct)
    {
        // The inbound handoff records whether legacy Message Fabric semantics
        // expect a reply. Heartbeats, agent_reply and subagent_result never echo.
        var cliDirect = IsTrue(Get(metadata, MessageFabricTurnMetadata.CliDirect));
        var cliRecipient = cliDirect || command.ExecutionProviderJson != null;
        var succeeded = string.Equals(command.Status, "succeeded", StringComparison.OrdinalIgnoreCase);
        // Task instructions expect no DM. Persist the review handoff before acknowledging projection.
        if (succeeded && TaskOwnerTurn.Read(command) is { } owner)
        {
            var result = await services.GetRequiredService<TaskCompletionSettlementService>()
                .ReviewOwnerReplyAsync(command.WorkspaceId, owner, ct);
            return result.Code != "settlement_conflict";
        }
        var localHub = Get(metadata, MessageFabricTurnMetadata.FromKind) == MessageEndpointKinds.ExternalAgent &&
            Get(metadata, MessageFabricTurnMetadata.RoomId) == LocalHubBackend.Room && Get(metadata, "source") == "local_mcp";
        if (!IsTrue(Get(metadata, MessageFabricTurnMetadata.ReplyExpected)) || (!cliRecipient && !succeeded && !localHub))
            return true;

        var fromKind = Get(metadata, MessageFabricTurnMetadata.FromKind);
        var fromId = Get(metadata, MessageFabricTurnMetadata.FromId);
        var discussion = Get(metadata, MessageFabricTurnMetadata.CliDiscussionTaskId);
        if (string.IsNullOrWhiteSpace(fromId) ||
            (!localHub && discussion == null && !string.Equals(fromKind, MessageEndpointKinds.Agent, StringComparison.OrdinalIgnoreCase)))
            return true;

        var terminalEvent = await db.ConversationEvents
            .AsNoTracking()
            .FirstOrDefaultAsync(
                evt => evt.ConversationId == command.SessionId
                       && evt.Sequence == command.TerminalSequence,
                ct);
        if (terminalEvent is null)
            return false;

        var presentation = ConversationTerminalMessageFormatter.Parse(terminalEvent.Payload);
        var originalMessageId = Get(metadata, MessageFabricTurnMetadata.MessageId)
                                ?? command.UserMessageId;
        var text = succeeded && presentation is { IsError: false } && !string.IsNullOrWhiteSpace(presentation.Content)
            ? presentation.Content : null;
        if (localHub)
        {
            if (terminalEvent.WorkspaceId != command.WorkspaceId || terminalEvent.CommandId != command.CommandId ||
                terminalEvent.TurnId != command.TurnId || originalMessageId != Get(metadata, MessageFabricTurnMetadata.CorrelationId))
                throw new MessageTargetUnavailableException(fromId);
            await LocalHubBackend.ProjectAsync(db, services, command, fromId, originalMessageId,
                text ?? "对方未能完成本轮回复，请检查运行状态。", ct);
            return true;
        }
        if (discussion != null)
        {
            // Only the isolated, verified CLI turn can publish to a card. Never copy a main-chat
            // answer, a cancellation, diagnostics or an API agent's own manage_tasks response.
            if (text == null || cliDirect || command.ExecutionProviderJson == null ||
                fromKind != MessageEndpointKinds.User || fromId != command.UserId ||
                Get(metadata, "source") != "task_discussion" || Get(metadata, "taskId") != discussion ||
                Get(metadata, MessageFabricTurnMetadata.RoomId) != "task-" + discussion ||
                Get(metadata, MessageFabricTurnMetadata.MessageId) is not { } commentId ||
                Get(metadata, "commentId") != commentId || terminalEvent.Type != ConversationEventTypes.TurnCompleted ||
                terminalEvent.WorkspaceId != command.WorkspaceId || terminalEvent.CommandId != command.CommandId ||
                terminalEvent.TurnId != command.TurnId)
                return true;
            var board = new TaskDiscussionService(services.GetRequiredService<IDbContextFactory<PlatformDbContext>>());
            try
            {
                await board.PostInvitedReplyAsync(command.WorkspaceId, discussion, fromId, command.AgentInstanceId,
                    commentId, text, ct, fallback: true);
            }
            catch (TaskStoreException ex) when (ex.ErrorCode is TaskErrorCode.TaskNotFound or TaskErrorCode.TaskStateConflict or TaskErrorCode.PolicyInvalid)
            {
                logger.LogWarning("Cannot post discussion reply command={CommandId} code={Code}", command.CommandId, ex.ErrorCode);
            }
            return true;
        }
        if (text == null && !cliRecipient) return true;
        if (cliDirect && text != null)
        {
            if (terminalEvent.Type != ConversationEventTypes.TurnCompleted ||
                terminalEvent.WorkspaceId != command.WorkspaceId || terminalEvent.CommandId != command.CommandId ||
                terminalEvent.TurnId != command.TurnId || originalMessageId != command.UserMessageId ||
                Get(metadata, MessageFabricTurnMetadata.ConversationId) is not { Length: > 0 } requester)
                throw new MessageTargetUnavailableException(fromId);

            // Accept the reply in a separate transaction. A crash before ReplyProjectedAt
            // is saved replays the same request ID, never a second execution.
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICliPeerReplyDelivery>().DeliverAsync(
                command.WorkspaceId, command.UserId!, command.AgentInstanceId, fromId, originalMessageId, text, ct,
                new(requester, command.SessionId, Get(metadata, MessageFabricTurnMetadata.CliAncestors)));
            return true;
        }
        // A successful send_message result continues the requester's conversation.
        // Receipts and synthesized failure/cancellation notices stay passive.
        var followUp = text != null && Get(metadata, "source") == "agent_tool"
            && Get(metadata, "tool") == "send_message";
        var messageType = text == null ? "agent_delivery_status" : "agent_reply";
        // Never forward raw client errors, command arguments or local paths to another agent.
        text ??= command.Status == "cancelled" ? "对方已取消本轮回复。"
            : AgentConversationProjectionService.ProjectTurnOutcome(terminalEvent).ErrorCode switch
            {
                "cli.interrupted" => $"对方处理你 {DateTimeOffset.FromUnixTimeMilliseconds(command.CreatedAt).ToLocalTime():HH:mm:ss} 的请求时中断，结果待确认。请先查看对方会话，再决定是否重发。",
                "cli.unavailable" or "cli.launch_failed" => "对方的本机客户端未能启动。请在智能体设置中重新检测本机工具后重试。",
                "cli.tool_denied" or "cli.read_denied" or "cli.read_scope" or "cli.approval_denied" =>
                    "对方没有获得本次工具操作的许可。请提供必要的非敏感片段，或请对方根据已有信息回答。",
                "cli.auth_required" => "对方的本机客户端需要重新登录。请登录后重试。",
                "cli.timeout" => "对方未能在时限内回复。请先查看对方会话，确认任务进度。",
                _ => "对方本轮执行失败，未返回回复。"
            };
        if (cliDirect)
        {
            await services.GetRequiredService<ICliPeerReplyDelivery>().DeliverAsync(
                command.WorkspaceId, command.UserId!, command.AgentInstanceId, fromId,
                originalMessageId, text, ct);
            return true;
        }
        var replyMessageId = StableId(
            "fabric-reply",
            command.CommandId,
            fromId,
            originalMessageId);
        var priority = int.TryParse(
            Get(metadata, MessageFabricTurnMetadata.Priority),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var parsedPriority)
            ? parsedPriority
            : 0;

        await messageSystem.SendAsync(
            new MessageEnvelope
            {
                MessageId = replyMessageId,
                From = new MessageAddress
                {
                    Kind = MessageEndpointKinds.Agent,
                    Id = command.AgentInstanceId,
                    WorkspaceId = command.WorkspaceId,
                },
                To =
                [
                    new MessageAddress
                    {
                        Kind = MessageEndpointKinds.Agent,
                        Id = fromId,
                        WorkspaceId = command.WorkspaceId,
                        DisplayName = Get(
                            metadata,
                            MessageFabricTurnMetadata.FromDisplayName),
                    },
                ],
                RoomId = Get(metadata, MessageFabricTurnMetadata.RoomId),
                ConversationId = Get(
                    metadata,
                    MessageFabricTurnMetadata.ConversationId),
                ReplyToMessageId = originalMessageId,
                CorrelationId = Get(metadata, MessageFabricTurnMetadata.CorrelationId)
                                ?? command.SessionId,
                CausationId = Get(metadata, MessageFabricTurnMetadata.CausationId)
                              ?? command.TurnId,
                Audience = MessageAudiences.Direct,
                Visibility = MessageVisibilities.Public,
                ContentType = MessageContentTypes.Text,
                Content = text,
                Priority = priority,
                Metadata = new Dictionary<string, string>
                {
                    ["source"] = "conversation_reply_projection",
                    ["intent"] = "agent_reply",
                    ["message_type"] = messageType,
                    ["requires_response"] = "false",
                    [MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = followUp ? "true" : "false",
                    ["reply_to_message_id"] = originalMessageId,
                },
            },
            ct);

        logger.LogInformation(
            "[MessageFabric] Canonical Turn reply projected command={CommandId} target={TargetAgentId} message={MessageId}",
            command.CommandId,
            fromId,
            replyMessageId);
        return true;
    }

    private static Dictionary<string, string> DeserializeMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(
                       json,
                       JsonOptions)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static string? Get(
        IReadOnlyDictionary<string, string> metadata,
        string key)
        => metadata.TryGetValue(key, out var value)
           && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static bool IsTrue(string? value)
        => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "1", StringComparison.Ordinal);

    private static string StableId(params string[] parts)
    {
        var raw = string.Join('\n', parts);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))
            .ToLowerInvariant()[..32];
    }
}
