# PuddingCore / Goals 代码地图

> 上级索引：[PuddingCore](../code_map.md) · 定位：ADR-074 Goal 持久目标合同层与纯状态机。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [GoalContracts.cs](GoalContracts.cs) | Goal 阶段、命令、快照、限额与错误码总集 | 硬上限 256 轮，objective 1..4000 |
| [GoalStateMachine.cs](GoalStateMachine.cs) | Goal 纯状态机与预算裁决 | 转换矩阵、终态与 resume/edit 守卫 |
| [GoalEventTypes.cs](GoalEventTypes.cs) | `goal.*` canonical 事件命名目录 | 消费方按前缀或精确类型读取，不做穷举 switch |
| [GoalCommandTextParser.cs](GoalCommandTextParser.cs) | `/goal` 严格命令行语法解析 | 未知 `policy` 值 fail-closed |
| [IGoalCommandService.cs](IGoalCommandService.cs) | 命令与查询应用服务契约 | slash 与结构化 API 共用 |
| [GoalRunOptions.cs](GoalRunOptions.cs) | `GoalRuns` 配置节与边界 | `Enabled` 默认 false，局部配置不得扩大硬边界 |
| [GoalContinuationContracts.cs](GoalContinuationContracts.cs) | 续行 outbox wire、Acceptance fence 与失败码 | — |
| [GoalVerificationContracts.cs](GoalVerificationContracts.cs) | Evidence Capsule、verifier 契约与 blocker 白名单 | — |
| [TaskBoundGoalContracts.cs](TaskBoundGoalContracts.cs) | Task-bound Goal 原子启动与跨域 Store 契约 | 含 Agent 路由 SHA-256 |
