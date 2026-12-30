# Hub 持久化

[Source](../code_map.md) · [回合策略](../PuddingAgentHub/code_map.md) · [外部契约](../PuddingMcpHub.Contracts/code_map.md)

- [收件箱和原子文件写入](HubInboxCoordinator.cs) · [插话](HubSteeringInbox.cs)
- [公告](HubAnnouncementBoard.cs) · [订阅](HubEventSubscriptions.cs) · [外部绑定](ExternalAgentBindingStore.cs)
- 只依赖契约，按原有工作区、接收者和会话边界读写文件。MCP 工具仍由应用层装配。
