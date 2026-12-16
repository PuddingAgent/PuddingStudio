# PuddingCore / Platform 代码地图

> 上级索引：[PuddingCore](../code_map.md) · 定位：Runtime 与 Platform 之间共享的仓储端口、执行快照、思考强度策略与轨迹契约。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [IPlatformRepositories.cs](IPlatformRepositories.cs) | 平台持久化仓储边界与 `ChatMessageRow` | 含 `WorkspaceId/MessageId/TurnId/ContentPartsJson` 透传 |
| [IExecutionCommandReader.cs](IExecutionCommandReader.cs) | `ExecutionCommand` 与冻结工作单元预算只读边界 | `ClientRequestId` 仅作关联候选，不可作可信预算身份 |
| [ExecutionRunContracts.cs](ExecutionRunContracts.cs) | `LlmRouteSnapshot` / `CallerLlmSnapshot` 执行冻结快照 | 含可选 `VisionPolicy` 与 `ReasoningEffort` |
| [AgentProjectionDtos.cs](AgentProjectionDtos.cs) | 会话读模型与 `TurnEventWindow` 投影 DTO | `Sequence` 必填，用于前端识别截断 |
| [ReasoningEffortPolicy.cs](ReasoningEffortPolicy.cs) · [IAgentReasoningEffortStore.cs](IAgentReasoningEffortStore.cs) | 思考强度唯一纯决策与读写端口 | 仅模型声明 `reasoning` 能力时使用产品默认 `high` |
| [CompactionRequestException.cs](CompactionRequestException.cs) | 手动压缩跨 HTTP/事件的安全失败合同 | 区分失败阶段与摘要提交事实，原异常不外泄 |
| [ApprovalCode.cs](ApprovalCode.cs) | 审批确认码 CSPRNG 生成与恒时校验 | `FixedTimeEquals` 比较，连续失败达上限自动作废 |
| [IRsiTrajectoryDataAccess.cs](IRsiTrajectoryDataAccess.cs) · [RsiEventTimestamp.cs](RsiEventTimestamp.cs) | RSI 轨迹索引访问接缝与严格 UTC 时间解析 | 只走 `(TurnId, Type)` 索引，不可解析即 fail-closed 抛出 |
| [FeishuRecipientContracts.cs](FeishuRecipientContracts.cs) | 飞书主动收件人白名单查询与发送契约 | — |
