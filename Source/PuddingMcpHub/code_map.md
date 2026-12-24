# 本机外部智能体 Hub

[上级索引](../code_map.md) · [独立测试](../../Tests/PuddingMcpHub.Tests/code_map.md)

| 入口 | 职责 |
|---|---|
| [ExternalAgentBindingStore](ExternalAgentBindingStore.cs) | 每个绑定固定一个账号和工作区。创建和重置返回一次凭据，持久化仅保留盐和摘要。凭据失效通知旧会话和等待者，重置后使用新的取消令牌。 |
| [ExternalHubTools](ExternalHubTools.cs) | 向 [MCP 契约](../PuddingMcpServer.Contracts/) 提供工具描述和处理器，按绑定共享发送额度。 |
| [IExternalHubBackend](ExternalHubContracts.cs) | 目录、消息、任务、检索和审计的宿主适配接口。 |
| [Hub](../PuddingAgentHub/code_map.md) | 统一回合授权、限流及持久化收件箱。 |

传输层负责定期进度通知。调用超时后按关联 ID 续等，确认前消息仍可读取。
