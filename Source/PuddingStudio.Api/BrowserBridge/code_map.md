# PuddingStudio.Api / BrowserBridge 代码地图

> 上级索引：[PuddingStudio.Api](../code_map.md) · 定位：Core 侧浏览器自动化桥接、WebSocket 端点、命令代理与跨进程传输路由（ADR-097）。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [BrowserBridgeServiceCollectionExtensions.cs](../../PuddingHost/Extensions/BrowserBridgeServiceCollectionExtensions.cs) | BrowserBridge DI 装配入口 | — |
| [DesktopBrowserBridgeEndpointExtensions.cs](DesktopBrowserBridgeEndpointExtensions.cs) · [DesktopBrowserBridgeWebSocketEndpoint.cs](DesktopBrowserBridgeWebSocketEndpoint.cs) | Desktop 认证桥与[浏览器扩展](../../PuddingBrowser.Extension/code_map.md)的独立 WebSocket 路由 | 扩展只接受本机直连、固定来源和一次性连接码 |
| [DesktopBrowserCommandBroker.cs](../../PuddingBrowser.Bridge/DesktopBrowserCommandBroker.cs) · [DesktopBrowserConnectionRegistry.cs](../../PuddingBrowser.Bridge/DesktopBrowserConnectionRegistry.cs) | 活动连接注册与命令关联分发 | 严格消费 Protocol DTO，单项/列表/空值不可混用 |
| [TransportRoutedBrowserCapabilitySurface.cs](TransportRoutedBrowserCapabilitySurface.cs) · [BridgeBrowserCapabilitySurface.cs](../../PuddingBrowser.Bridge/BridgeBrowserCapabilitySurface.cs) | 传输路由与 Bridge 能力表面实现 | 配合 `DesktopBrowserBindingGate` / `CapabilityChannelBindingGate` |
| [HostBrowserDelegationLifecycle.cs](HostBrowserDelegationLifecycle.cs) | 实现 `IBrowserDelegationLifecycle` 的宿主委派生命周期 | Runtime/Platform 与 Host 之间的唯一浏览器委派接缝 |
| [RemoteBrowserRuntime.cs](../../PuddingBrowser.Bridge/RemoteBrowserRuntime.cs) · [RemoteBrowserContext.cs](../../PuddingBrowser.Bridge/RemoteBrowserContext.cs) · [RemoteBrowserPage.cs](../../PuddingBrowser.Bridge/RemoteBrowserPage.cs) | Core 侧远程浏览器运行时/上下文/页签代理 | — |
| [BrowserScreenshotArtifactPublisher.cs](BrowserScreenshotArtifactPublisher.cs) | 浏览器截图转存为统一视觉 Artifact | — |
| [ChannelDocumentCapabilitySurface.cs](ChannelDocumentCapabilitySurface.cs) · [ChannelPanelCapabilitySurface.cs](ChannelPanelCapabilitySurface.cs) | 经能力通道提供的文档与交互面板表面 | — |
