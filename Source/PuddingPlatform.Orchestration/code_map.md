# PuddingPlatform.Orchestration 代码地图

[Source](../code_map.md) · [项目与引用边界](PuddingPlatform.Orchestration.csproj) · [注册入口](OrchestrationModule.cs)

本 L4 组件管理编排图、修订版本、运行请求和事件订阅。仅引用 Core 与平台持久层。

## 业务入口

- [编排编辑与校验](Services/Orchestration/AgentOrchestrationAuthoringService.cs)使用组件注册表与图编译器。
- [手动执行](Services/Orchestration/AgentOrchestrationManualRunService.cs)和 [HTTP 触发](Services/Orchestration/AgentOrchestrationHttpHookService.cs)由 API 适配外部请求。
- [事件订阅](Services/Orchestration/AgentOrchestrationEventFollower.cs)按游标继续读取已提交的事件。

## 状态与存储

- [编排存储](../PuddingPlatform.Persistence/Services/Orchestration/SqliteAgentOrchestrationStore.cs)同时处理运行状态转换和 SQL，读写接口共享同一实例。
- [提交信号](Services/Orchestration/AgentOrchestrationCommittedEventSignal.cs)与[建表入口](../PuddingPlatform.Persistence/Services/Orchestration/AgentOrchestrationSchemaBootstrapper.cs)分别由应用和持久层负责。
