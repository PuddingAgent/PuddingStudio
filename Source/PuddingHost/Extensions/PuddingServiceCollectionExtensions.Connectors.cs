using Microsoft.AspNetCore.Builder;
using PuddingAgent.Connectors;
using PuddingAgent.P2P;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingHost.Hosting;
using PuddingPlatform;
using PuddingPlatform.Services.AgentChat;
using PuddingRuntime;
using PuddingRuntime.Services;
using PuddingStudio.Api;
using System.Threading.Channels;

namespace PuddingAgent.Services;

public static partial class PuddingServiceCollectionExtensions
{
    private static void AddConnectorServices(WebApplicationBuilder builder)
    {
        // 历史直连 API 使用原有的单例执行入口，不经过新节点调度。
        builder.Services.AddLegacyPeerDiscovery(sp => sp.GetRequiredService<AgentExecutionService>().ExecuteAsync);

        builder.Services.AddTransportConnectors();

        builder.Services.AddChannelConnectors();

        // ── 网关鉴权（SM2 + 白名单）────────────────────────
        builder.Services.AddSingleton<GatewayAuthService>();

        // ── ConnectorHost（统一管理所有连接器）────────────
        builder.Services.AddSingleton<ConnectorHost>(sp =>
        {
            var host = new ConnectorHost(
                onEventReceived: async (envelope, ct) =>
                {
                    if (string.Equals(
                            envelope.ChannelType,
                            "feishu",
                            StringComparison.OrdinalIgnoreCase)
                        || string.Equals(envelope.ChannelType, "slack", StringComparison.OrdinalIgnoreCase))
                    {
                        var gateway = sp.GetRequiredService<IMessageGatewayIngress>();
                        await gateway.AcceptAsync(envelope, ct);
                        return;
                    }

                    // 将连接器事件推入 IInternalEventBus → EventIngressBridge → AgentEventHandler
                    var bus = sp.GetRequiredService<PuddingCode.Abstractions.IInternalEventBus>();
                    var sessionId = envelope.CorrelationId ?? $"connector-session-{Guid.NewGuid():N}"[..26];
                    var messageType = string.IsNullOrWhiteSpace(envelope.MessageType) ? "message" : envelope.MessageType;
                    var eventType = ConnectorGatewayContracts.BuildEventType(envelope.ChannelType, messageType);
                    var payload = new ConnectorInboundPayload
                    {
                        ChannelId = envelope.ChannelId,
                        ChannelType = envelope.ChannelType,
                        UserExternalId = envelope.UserExternalId,
                        MessageText = envelope.MessageText,
                        MessageType = envelope.MessageType,
                        CorrelationId = sessionId,
                        Metadata = envelope.Metadata,
                    };

                    var traceId = envelope.Metadata.TryGetValue("trace_id", out var t) && !string.IsNullOrWhiteSpace(t)
                        ? t
                        : envelope.EnvelopeId;

                    var ie = new PuddingCode.Models.InternalEvent
                    {
                        EventId = envelope.EnvelopeId,
                        Type = eventType,
                        Source = new PuddingCode.Models.EventSource { SourceType = envelope.ChannelType, SourceId = envelope.ChannelId },
                        SessionId = sessionId,
                        WorkspaceId = envelope.WorkspaceId ?? "default",
                        Payload = System.Text.Json.JsonSerializer.SerializeToElement(payload),
                        TimestampUtc = DateTime.UtcNow,
                        Priority = PuddingCode.Models.EventPriorityLevel.Normal,
                        TraceId = traceId,
                        CorrelationId = sessionId,
                        CausationId = envelope.ExternalMessageId,
                    };

                    var spLogger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("ConnectorHost");
                    spLogger.LogInformation(
                        "[Program:ConnectorIngress] eventId={EventId} traceId={TraceId} eventType={EventType} channelType={ChannelType} channelId={ChannelId} sessionId={SessionId} envelopeId={EnvelopeId}",
                        ie.EventId,
                        traceId,
                        eventType,
                        envelope.ChannelType,
                        envelope.ChannelId,
                        sessionId,
                        envelope.EnvelopeId);

                    await bus.PublishAsync(ie, ct);

                    // 仅 websocket 通道启用 SSM→WS 转发；其他协议仅通过会话层观察。
                    if (!string.Equals(envelope.ChannelType, "websocket", StringComparison.OrdinalIgnoreCase))
                        return;

                    // 将 WebSocket 连接 ID 的 session 订阅到 SSM，后续 SSE 帧转发到 WebSocket
                    var ssm2 = sp.GetService<PuddingCode.Abstractions.ISessionStateManager>();
                    if (ssm2 is not null)
                    {
                        var wsConnector = sp.GetRequiredService<WebSocketConnector>();
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                // 等待 Agent 创建 session 并开始推流
                                await Task.Delay(2000, ct);
                                spLogger.LogWarning("[Program:SSM→WS] Subscribing session={Sid} conn={Conn} eventType={EventType}", sessionId, envelope.ChannelId, eventType);
                                var reader = ssm2.Subscribe(sessionId);
                                if (reader is null) { spLogger.LogWarning("[Program:SSM→WS] Subscribe returned null"); return; }
                                try
                                {
                                    spLogger.LogWarning("[Program:SSM→WS] Forward start conn={Conn} session={Sid}", envelope.ChannelId, sessionId);
                                    await foreach (var frame in reader.ReadAllAsync(CancellationToken.None))
                                    {
                                        var wsMsg = new PuddingCode.Platform.ConnectorMessage
                                        {
                                            Target = envelope.ChannelId,
                                            Content = System.Text.Json.JsonSerializer.Serialize(new { type = "sse", @event = frame.Event, data = frame.Data }),
                                        };
                                        try { await wsConnector.SendAsync(wsMsg, CancellationToken.None); }
                                        catch { break; }
                                    }
                                    spLogger.LogWarning("[Program:SSM→WS] Forward end conn={Conn} session={Sid}", envelope.ChannelId, sessionId);
                                }
                                finally
                                {
                                    ssm2.Unsubscribe(sessionId, reader);
                                }
                            }
                            catch (Exception fex) { spLogger.LogWarning(fex, "[Program:SSM→WS] Forward error"); }
                        });
                    }
                },
                sp.GetRequiredService<ILogger<ConnectorHost>>());
            return host;
        });
        builder.Services.AddConnectorDelivery();

        builder.Services.AddOutboundTransport(builder.Configuration, ModelOutboundRuntime.Create);
        builder.Services.AddVoiceProviders();
        builder.Services.AddVoiceServices();
        builder.Services.AddAudioTranscoder();

    }
}
