# PuddingTaskPolicy 代码地图

[Source](../code_map.md) · [工程引用](PuddingTaskPolicy.csproj) · [存储调用方](../PuddingPlatform.Persistence/code_map.md)

L1 任务策略只根据传入的事实与配置做决定。存储层持有连接、事务和事件写入，应用负责调度与执行。

## 入口

| 领域 | 入口 |
|---|---|
| 上下文 | [绑定规则、分层摘要与交接](Tasks/ProjectContextPolicy.cs) |
| 写入 | [写入范围合并与冲突判断](Tasks/TaskWritePlans.cs) · [阶段规则](Tasks/StagePolicy.cs) |
| 调度 | [自动派发选项和路由](Scheduling/TaskAutoDispatchOptions.cs) · [执行类型](Scheduling/TaskExecutionTypes.cs) |
| 结算 | [执行终态](Tasks/TaskSettlementPolicy.cs) · [门禁策略](Tasks/TaskGatePolicy.cs) |
| 目标 | [验收合同校验](Goals/GoalContractProposalValidator.cs) · [检查定义](Goals/GoalCheckDefinitionRegistry.cs) |

本项目不依赖 EF、ASP.NET、宿主和运行时。执行成功但缺乏交付结论时不能自动签收。
