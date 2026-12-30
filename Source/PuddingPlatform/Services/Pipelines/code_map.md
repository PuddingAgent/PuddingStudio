# PuddingPlatform / Services / Pipelines 代码地图

> 上级索引 [Services](../code_map.md) · 任务流水线从定义、启动、执行到验收的入口。

## 启动与运行记录

| 路径 | 用途 |
|------|------|
| [SqliteTaskPipelineService.cs](SqliteTaskPipelineService.cs) | 服务装配、运行查询和生命周期命令 |
| [定义](SqliteTaskPipelineDefinitions.cs) · [触发器](SqliteTaskPipelineTriggers.cs) | 工作流定义、模板、事件绑定与触发去重 |
| [启动归属](TaskStartCommand.cs) · [按版绑定](../../../PuddingPlatform.Persistence/Services/Pipelines/TaskWorkflowSchema.cs) | 启动事务核对工作区、任务和执行归属 |
| [输入](SqliteTaskPipelineIntake.cs) · [节点提示词](PipelineNodePrompt.cs) | 初始输入、交接包与节点任务说明 |
| [运行读取](SqliteTaskPipelineRunReader.cs) | 在传入的连接上顺序读取节点、边、消息、验收、交接修订和事件 |

## 调度与验收

| 路径 | 用途 |
|------|------|
| [后台调度](TaskPipelineWorkerService.cs) · [派发](SqliteTaskPipelineDispatch.cs) | 运行槽位和节点派发 |
| [节点执行](SqliteTaskPipelineExecution.cs) · [工作目录](SqliteTaskPipelineNodeLease.cs) | 领取和执行节点、隔离目录租用与释放 |
| [组件](SqliteTaskPipelineComponents.cs) · [本机执行](PipelineHostProcess.cs) | 条件、脚本和 HTTP 节点。本机脚本与命令默认关闭，启用后仍需工具审批 |
| [路由](SqliteTaskPipelineRouting.cs) · [子工作流](SqliteTaskPipelineChildren.cs) | 端口决策、子流程启动与回收 |
| [状态判定](TaskPipelineStateMachine.cs) · [验收写入](SqliteTaskPipelineVerification.cs) | 先按节点优先级判定状态，仅在失败分支读取已选出口并核对下游是否完成 |
| [人工干预](SqliteTaskPipelineIntervention.cs) | 审批、提问和交接包修订 |

## 协作与交付

- [施工队分配](MessageFabricNodeAdapter.Crew.cs) 优先使用本卡队员，可借用同工作区未终结的直属父卡队员。[开工](WorkflowNodeTurnQueue.cs)时复核授权和写入范围。
- [接力派单](MessageFabricNodeAdapter.cs)绑定执行身份，[对账](SqliteTaskPipelineOutbox.cs)按操作号续办。
- [单卡执行](SqliteTaskPipelineSingle.cs)与[交接](SqliteTaskPipelineSettlement.cs)复用任务门禁事务，冻结候选并让出槽位。
- [串行合入](../Tasks/WorkflowMergeQueue.cs)须经[独立签署](SqliteTaskPipelineSignature.cs)、HG-3 和变基复验。仅推进指定本地分支，成功后发布完成回执并解锁依赖。
