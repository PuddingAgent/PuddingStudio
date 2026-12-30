# PuddingHost / Services 代码地图

> 上级索引：[PuddingHost](../code_map.md) · 定位：连接器宿主与消息入口、钉钉/飞书/Slack 接入、心跳后台服务、热重载与宿主诊断。

| 路径 | 用途 |
|------|------|
| [ConnectorHost.cs](../../Pudding.Connectors/ConnectorHost.cs) · [MessageGatewayIngress.cs](MessageGatewayIngress.cs) · [ConnectorDeliveryDispatcher.cs](../../PuddingPlatform/Services/MessageGateway/ConnectorDeliveryDispatcher.cs) | 连接器统一管理、入站消息受理与出站投递分发 |
| [飞书入口](../../PuddingStudio.Api/Connectors/FeishuConnectorFactory.cs) · [流式回复](../../PuddingPlatform/Services/MessageGateway/FeishuStreamingProjectionWorker.cs) | 飞书连接器与投影，语音和图片发送见 [渠道适配](../../PuddingStudio.Api/Connectors/) |
| [钉钉入站](../../PuddingStudio.Api/Connectors/DingTalkConversationIngress.cs) · [群通道](../../PuddingStudio.Api/Connectors/DingTalkGroupChannel.cs) · [公开问答](DingTalkPublicAgent.cs) · [执行](DingTalkTurnExecutor.cs) | 钉钉企业群公开问答与回执日志 |
| [SlackConnectorFactory.cs](../../PuddingStudio.Api/Connectors/SlackConnectorFactory.cs) | Slack 连接器工厂与凭据接线 |
| [HeartbeatService.cs](HeartbeatService.cs) · [ReviewWorkerHostedService.cs](ReviewWorkerHostedService.cs) | Agent 心跳唤醒与评审 Worker 后台服务。主会话运行受限时按原间隔延期，不投递心跳。只读摘要超时即省略 |
| [ConfigHotReloadService.cs](ConfigHotReloadService.cs) · [JsonConfigSeedService.cs](../../PuddingPlatform/Services/Configuration/JsonConfigSeedService.cs) · [AgentManifestCatalog.cs](../../Pudding.DeviceIntegration/Channels/AgentManifestCatalog.cs) | 配置文件热重载、默认配置播种与 Agent 清单目录 |
| [KeyVaultStartupValidationService.cs](KeyVaultStartupValidationService.cs) · [GatewayAuthService.cs](GatewayAuthService.cs) | 启动期密钥校验与网关鉴权 |
| [PlatformEventDispatchHostedService.cs](PlatformEventDispatchHostedService.cs) | 按提交信号和定时轮询驱动插件投递与流水线触发，两个循环分别退避 |
| [HostActivePluginSubscriptionSource.cs](HostActivePluginSubscriptionSource.cs) · [HostWorkspacePluginEventTarget.cs](HostWorkspacePluginEventTarget.cs) | 宿主侧活跃插件事件订阅与投递目标 |
| [阶段 CLI](../../PuddingPlatform/Services/Studio/StudioStageCli.cs) · [阶段 API](StudioStageApiExecutor.cs) | [可用性](StudioStageModelHealth.cs)检查额度和熔断。CLI 复核安装，API 在独立 AgentLoop 会话按阶段限制工具 |
| [预建](IndexPrebuildService.cs) · [代码](../../PuddingPlatform.Maintenance/Services/Indexing/CodeIndexStatusProbe.cs) · [全文](../../PuddingPlatform.Maintenance/Services/Indexing/FullTextIndexStatusProbe.cs) | 索引预建与状态探针共用显式配置的 `FullTextIndex.Scopes` |
| [SqlStatementMetricsReportService.cs](SqlStatementMetricsReportService.cs) · [AgentDailySummaryHostedService.cs](AgentDailySummaryHostedService.cs) | 数据库 SQL 统计定时上报与每日摘要后台任务 |
