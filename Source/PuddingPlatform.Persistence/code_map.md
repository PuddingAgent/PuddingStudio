# PuddingPlatform.Persistence 代码地图

[Source](../code_map.md) · [工程与依赖白名单](PuddingPlatform.Persistence.csproj) · [平台应用](../PuddingPlatform/code_map.md)

## EF Core + SQLite

| 入口 | 职责 |
|------|------|
| [PlatformDbContext](Data/PlatformDbContext.cs) · [实体](Data/Entities/) | 平台库模型、索引与种子数据 |
| [按域查询](Data/PlatformQueries.cs) | 按需要暴露工作区、执行、会话、渠道与计量查询，共享请求作用域实例，不提供保存或连接入口 |
| [迁移](Migrations/) · [模型快照](Migrations/PlatformDbContextModelSnapshot.cs) | 与上下文同程序集，历史迁移引用 Npgsql 元数据 |
| [数据库注册](Data/PlatformDatabaseRegistration.cs) · [运行时工厂](Data/PlatformDbContextFactory.cs) | 工厂与作用域实例共用配置，按需安装事务通知 |
| [设计期工厂](DesignTimeDbContextFactory.cs) | 独立创建 SQLite 上下文 |
| [连接拦截器](Data/PlatformSqliteConnectionInterceptor.cs) · [SQL 诊断](Data/Diagnostics/) | 连接设置与可选的语句统计 |
| [读模型表名](Data/ConversationReadModelSchema.cs) · [事件写入](Data/ConversationEventOutbox.cs) | 事件账本与投递记录共用写事务 |

## 按域定位存储

- [运行快照](Services/Pipelines/TaskPipelineStore.cs) · [领取](Services/Pipelines/PipelineDispatchStore.cs) · [状态更新](Services/Pipelines/PipelineTransitionStore.cs) · [验收写入](Services/Pipelines/PipelineVerificationStore.cs)
- [工作流持久化](Services/Pipelines/)沿用调用方的连接与事务，只向下引用契约、DSL、路由与策略组件。

- [执行日志与租约](Services/Execution/) · [预算账本](Services/ExecutionBudgets/) · [会话投影](Services/AgentChat/)
- [消息收件箱](Services/MessageFabric/) · [事件订阅与提交信号](Services/Eventing/) · [插件作业](Services/Plugins/)
- [任务](Services/Tasks/) · [规划](Services/TaskPlanning/) · [目标](Services/Goals/) · [调度](Services/Scheduling/)
- [工作区制成品建表](Services/Files/WorkspaceArtifactSchemaBootstrapper.cs) · [发布中心模型](Data/Entities/ArtifactCatalogModel.cs) 与插件版本账本分开存储。
- [智能体池](Services/AgentPool/) · [文件引用](Services/Files/) · [存储清单](Services/StorageManagement/)

## 任务写入与查询

- [任务表](Services/Tasks/WorkspaceTaskSchemaBootstrapper.cs)与[调度表](Services/Scheduling/TaskSchedulingSchemaBootstrapper.cs)按现有顺序初始化，阶段数据沿用原 JSON 和表结构。
- [任务写入](Services/Tasks/SqliteWorkspaceTaskStore.cs)与[阶段同步](Services/Tasks/TaskStageWrites.cs)共用调用者事务。[领域事件](Services/Eventing/DomainEventOutboxWriter.cs)与状态一并提交。
- [调度评估](Services/Scheduling/TaskAutoDispatchEvaluator.cs)读取可派发事实，[决策存储](Services/Scheduling/TaskSchedulerDecisionStore.cs)记录结果。
- [目标结算](Services/Goals/GoalSettlementStore.cs) · [执行结算](Services/Tasks/TaskCompletionSettlementService.cs) · [领域策略](../PuddingTaskPolicy/code_map.md)
- [工作区访问查询](Services/WorkspaceAccessQuery.cs) · [智能体目录端口](Services/WorkspaceAgentCatalog.cs)

## 跨域写入

- [任务派发与目标启动](Services/Goals/TaskGoalDispatchTransactionStore.cs)复用[派发写入](Services/Tasks/TaskDispatchWrites.cs)和[模板启动](Services/Pipelines/WorkflowLaunchWrites.cs)。
- [评审作业](Services/Reviews/ReviewJobStore.cs)复核冻结的验收快照和授权。[编排图存储](Services/Orchestration/SqliteAgentOrchestrationStore.cs)与[子代理归档](Services/FileSubAgentRunStore.cs)分别维护持久记录。
- [会话受理](Services/ConversationAcceptanceStore.cs)与[事件序号分配](Services/ConversationEventStore.cs)保留各自的事务。审批投影由应用装配，在同一连接写入。

## 会话与用量

- [首屏与历史查询](Services/AgentChat/ConversationOpenQueryService.cs)只读已提交的投影，分页按既有游标推进。
- [转录写入](Services/ChatTranscriptWriter.cs) · [会话干预队列](Services/SessionSteeringService.cs) · [时间线查询](Services/Diagnostics/RuntimeTimelineQueryService.cs)
- [运行用量](Services/TokenUsageRecorder.cs)和[网关用量](Services/LlmGatewayUsageRecorder.cs)使用同一计量规则。[重建](Services/TokenUsageRebuildService.cs)沿用原始事实与缓存失效顺序。

## 运行时使用的数据接口

- [历史消息](Services/ChatHistoryService.cs) · [压缩消息](Services/ChatMessageRepository.cs) · [工作区项目根](Services/WorkspaceProjectRootResolver.cs) · [运行预览](Services/AgentChat/AgentPeekService.cs)
- [用量事件](Services/TokenUsageEventRepository.cs) · [归因查询](Services/GoodputAttributionService.cs) · [活动记录](Services/RuntimeActivitySink.cs) · [目标查询](Services/Goals/GoalQueryService.cs)

## 边界

- L2 仅引用契约与领域组件。沿用原命名空间，禁止反向依赖应用、Runtime 或 ASP.NET Core。
- 各域独立建表逻辑与存储放在本工程。[应用层初始化](../PuddingPlatform/Data/PlatformSchemaInitializer.cs)控制调用顺序及启动恢复。
- [分层变异检查](../../TestScripts/test-layer-gate-mutations.ps1)验证依赖方向与框架限制。
