# 本机外部智能体 Hub

[上级索引](../code_map.md) · [独立测试](../../Tests/PuddingMcpHub.Tests/code_map.md)

| 入口 | 职责 |
|---|---|
| [ExternalAgentBindingStore](../PuddingAgentHub.Persistence/ExternalAgentBindingStore.cs) | 每个绑定固定一个账号和工作区。创建和重置返回一次凭据，持久化仅保留盐和摘要。凭据失效通知旧会话和等待者，重置后使用新的取消令牌。删除时回收额度与收件箱。 |
| [ExternalHubTools](ExternalHubTools.cs) | 向 [MCP 契约](../PuddingMcpServer.Contracts/) 提供工具描述和处理器，按绑定共享发送额度，审计写入失败不覆盖工具结果。仅 `hub_task_get` 支持工作区内唯一的 8 位及以上十六进制前缀，写操作使用完整编号。 |
| [智能体管理](../PuddingMcpHub.Contracts/AgentActions.cs) | `hub.agent.manage` 默认关闭。管理目标使用 `targetAgentId`，调用方和工作区固定取自绑定。写操作必须带 `operationId`。 |
| [IExternalHubBackend](../PuddingMcpHub.Contracts/ExternalHubContracts.cs) | 目录、消息、任务、智能体管理、检索和审计的宿主适配接口。 |
| [Hub](../PuddingAgentHub/code_map.md) | 统一回合授权、限流及持久化收件箱。 |

发送成功后才计入绑定的分钟额度。[同伴限流器](../PuddingAgentHub/HubPairRateLimit.cs) 在投递期间预留双向名额，失败或取消立即归还，成功后开始计时。记忆检索在数据库投影阶段截断正文，序列化时进一步限制为每章 2048 个 UTF-16 代码单元，截断时保留完整码点。

传输层负责定期进度通知。调用超时后按关联 ID 续等，未确认的消息始终保留，按消息顺序保留最近 1024 条已确认消息的游标用于去重。更早的游标失效后需从头读取。
