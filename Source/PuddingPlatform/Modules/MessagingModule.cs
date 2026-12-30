using PuddingAgent.Connectors;
using PuddingAgent.Services;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Mcp;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.TaskPlanning;

namespace PuddingPlatform;

public static class MessagingModule
{
    public static IServiceCollection AddMessagingModule(this IServiceCollection services)
    {
        // ── 双向消息系统（事件系统之上的聊天室/Agent 消息抽象）──────────
        services.AddScoped<IMessageRouter, MessageRouter>();
        services.AddScoped<MessageFabricStore>();
        services.AddScoped<IMessageInbox>(sp => sp.GetRequiredService<MessageFabricStore>());
        services.AddScoped<WorkspaceRoomParticipantProvider>();
        services.AddSingleton<ExternalAgentDirectory>();
        services.AddScoped<MessageQueueProjectionService>();
        services.AddScoped<IMessageSystem, MessageSystem>();
        services.AddScoped<TaskPlanStore>();
        services.AddScoped<ITaskPlanStore>(sp => sp.GetRequiredService<TaskPlanStore>());

        services.AddSingleton<Sm2JwtSigner>();
        services.AddSingleton<PuddingPlatform.Services.Mobile.MobileConnections>();
        services.AddSingleton<PuddingPlatform.Services.Mobile.UserPresenceTracker>();
        services.AddScoped<PuddingPlatform.Services.Mobile.ApprovalGrants>();
        services.AddScoped<PuddingPlatform.Services.Mobile.AttentionInbox>();
        services.AddHostedService<PuddingPlatform.Services.Mobile.AttentionWorker>();
        services.AddHostedService<PuddingPlatform.Services.Mobile.MobileQrLoginCleanup>();
        return services;
    }

    public static IServiceCollection AddWorkspaceMcp(this IServiceCollection services)
    {
        services.AddSingleton<McpConnectionManager>();
        services.AddSingleton<IMcpConnectionManager>(sp => sp.GetRequiredService<McpConnectionManager>());
        services.AddSingleton<IWorkspacePuddingToolSource>(sp => sp.GetRequiredService<McpConnectionManager>());
        services.AddHostedService<McpWorkspaceSkillHostedService>();
        return services;
    }

    public static IServiceCollection AddChatHistory(this IServiceCollection services)
    {
        // ── 会话历史查询服务 (Repository → Service 分层) ────
        services.AddSingleton<IChatHistoryService, ChatHistoryService>();
        services.AddSingleton<MessageTopicService>();
        return services;
    }

    public static IServiceCollection AddEventQueue(this IServiceCollection services)
    {
        services.AddSingleton<PriorityEventQueue>();
        services.AddSingleton<IPriorityEventQueue>(sp => sp.GetRequiredService<PriorityEventQueue>());
        return services;
    }

    public static IServiceCollection AddTransportConnectors(this IServiceCollection services)
    {
        // ── Webhook 连接器 ─────────────────────────────────
        services.AddSingleton<WebhookConnector>();
        services.AddSingleton<IPuddingConnector>(sp => sp.GetRequiredService<WebhookConnector>());

        // ── HTTP 连接器（最小入站协议）──────────────────────
        services.AddSingleton<HttpConnector>();
        services.AddSingleton<IPuddingConnector>(sp => sp.GetRequiredService<HttpConnector>());

        // ── WebSocket 连接器 ───────────────────────────────
        services.AddSingleton<WebSocketConnector>();
        services.AddSingleton<IPuddingConnector>(sp => sp.GetRequiredService<WebSocketConnector>());

        // ── MQTT 连接器（最小协议）──────────────────────────
        services.AddSingleton<MqttConnector>();
        services.AddSingleton<IPuddingConnector>(sp => sp.GetRequiredService<MqttConnector>());
        return services;
    }

    public static IServiceCollection AddConnectorDelivery(this IServiceCollection services)
    {
        services.AddSingleton<ConnectorDeliveryDispatcher>();
        services.AddHostedService(
            sp => sp.GetRequiredService<ConnectorDeliveryDispatcher>());
        services.AddSingleton<FeishuStreamingProjectionWorker>();
        services.AddHostedService(
            sp => sp.GetRequiredService<FeishuStreamingProjectionWorker>());

        // HOSTED-DISABLED: services.AddHostedService<AgentDailySummaryHostedService>();
        // HOSTED-DISABLED: services.AddHostedService<StartupDailySummaryCompensationService>();

        // ILlmConfigService 已注册（见上方），同时注册 ILlmResolver 兼容旧接口。
        // Provider/model 配置仅从 data/config/llm.providers.json 读取，不再回落到 DB。
        services.AddSingleton<ILlmResolver>(sp =>
        {
            return new FileLlmResolver(
                sp.GetRequiredService<ILlmConfigService>(),
                sp.GetRequiredService<ILogger<FileLlmResolver>>());
        });
        return services;
    }

    public static IServiceCollection AddDreamEvents(this IServiceCollection services)
    {
        services.AddSingleton<PuddingPlatform.Services.Eventing.DreamEventConsumer>();
        services.AddSingleton<PuddingCode.Abstractions.IDreamEvidenceSource>(
            sp => sp.GetRequiredService<PuddingPlatform.Services.Eventing.DreamEventConsumer>());
        return services;
    }
}
