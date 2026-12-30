# Pudding.DeviceIntegration 代码地图

> [Source](../code_map.md) · 桌面采集、家居与外部渠道适配

- [屏幕采集](ScreenCapture/WindowsScreenCaptureBackend.cs) 和 [编码](ScreenCapture/ScreenCaptureEncoder.cs) 供截图工具调用。
- [实时桌面选项](RealtimeDesktop/RealtimeDesktopAgentOptions.cs) 默认关闭。[规划网关工厂](RealtimeDesktop/ConfiguredResponsesLlmGatewayFactory.cs) 使用冻结路由。会话入口见 [API](../PuddingStudio.Api/RealtimeDesktop/code_map.md)。
- [家居实例](HomeAssistant/HaInstanceStore.cs) 管理实例配置。
- [Slack](Slack/SlackConnector.cs) 和 [渠道清单](Channels/AgentManifestCatalog.cs) 供通道工厂装配。
