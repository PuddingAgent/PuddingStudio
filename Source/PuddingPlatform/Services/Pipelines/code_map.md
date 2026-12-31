# PuddingPlatform / Services / Pipelines 代码地图

> 上级索引 [Services](../code_map.md) · 任务流水线从定义、启动、执行到验收的入口。

## 启动与运行记录

| 路径 | 用途 |
|------|------|
| [SqliteTaskPipelineService.cs](SqliteTaskPipelineService.cs) | 服务入口，委托[实例上下文](TaskPipelineContext.cs)装配的协作者 |
| [定义](PipelineDefinitions.cs) · [触发器](PipelineTriggerDispatcher.cs) | 工作流定义、模板、事件绑定与触发去重。[内置剧本](../../../PuddingPipelineDsl/CollaborationPlaybooks.cs) 仅在启动时按需列出 |
| [启动归属](../../../PuddingPlatform.Persistence/Services/Pipelines/TaskStartCommand.cs) · [按版绑定](../../../PuddingPlatform.Persistence/Services/Pipelines/TaskWorkflowSchema.cs) | 启动事务核对工作区、任务和执行归属 |
| [输入](PipelineIntake.cs) · [节点提示词](PipelineNodePrompt.cs) | 初始输入、交接包与节点任务说明 |
| [运行读取](../../../PuddingPlatform.Persistence/Services/Pipelines/TaskPipelineStore.cs) | 在传入的连接上顺序读取节点、边、消息、验收、交接修订和事件 |
| [生命周期](PipelineLifecycle.cs) · [运行写入](../../../PuddingPlatform.Persistence/Services/Pipelines/PipelineRunWriter.cs) | 调用方持有事务，关联启动记录与节点写入 |
| [端口与状态](../../../PuddingPlatform.Persistence/Services/Pipelines/PipelineTransitionStore.cs) | 读取当前尝试的边决策，更新运行状态 |

## 调度与验收

| 路径 | 用途 |
|------|------|
| [后台调度](TaskPipelineWorkerService.cs) · [派发](../../../PuddingPlatform.Persistence/Services/Pipelines/PipelineDispatchStore.cs) | 运行槽位和节点派发 |
| [节点执行](TaskPipelineExecutionCoordinator.cs) · [工作目录](PipelineNodeLease.cs) | 领取和执行节点、隔离目录租用与释放 |
| [组件](PipelineComponents.cs) · [本机执行](PipelineHostProcess.cs) | 条件、脚本和 HTTP 节点。本机脚本与命令默认关闭，启用后仍需工具审批 |
| [路由](PipelineOutputs.cs) · [子工作流](PipelineChildren.cs) | 输出校验、子流程启动与回收 |
| [状态判定](../../../PuddingPipelineRouting/TaskPipelineStateMachine.cs) · [验收写入](PipelineVerificationWriter.cs) | 先按节点优先级判定状态，仅在失败分支读取已选出口并核对下游是否完成 |
| [人工干预](PipelineIntervention.cs) | 审批、提问和交接包修订 |

## 协作与交付

- [施工队分配](MessageFabricNodeAdapter.Crew.cs) 优先使用本卡队员，可借用同工作区未终结的直属父卡队员。[开工](WorkflowNodeTurnQueue.cs)时复核授权和写入范围。
- [接力派单](MessageFabricNodeAdapter.cs)绑定执行身份，[对账](PipelineOutbox.cs)按操作号续办。
- [单卡执行](SingleTaskExecution.cs)与[交接](PipelineSettlement.cs)复用任务门禁事务，冻结候选并让出槽位。
- [串行合入](../Tasks/WorkflowMergeQueue.cs)须经[独立签署](PipelineSignature.cs)、HG-3 和变基复验。仅推进指定本地分支，成功后发布完成回执并解锁依赖。
