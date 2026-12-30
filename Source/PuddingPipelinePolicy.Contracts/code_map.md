# PuddingPipelinePolicy.Contracts 代码地图

> 上级索引：[Source](../code_map.md) · 定位：任务流水线策略叶子契约（BCL-only，零业务宿主依赖），定义节点生命周期、审批门禁模式、双层完成门禁（L1 确定性检查 + L2 Checker 五态裁决）与交接/撤回纯值类型。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [TaskPipelineRunStatus.cs](TaskPipelineRunStatus.cs) | 运行状态 | 与节点状态同属叶子契约，保留命名空间与枚举值 |
| [PipelinePolicyContracts.cs](PipelinePolicyContracts.cs) | 节点状态、审批模式、L1 预期清单与实收报告、TRX 目标与证据来源、L2 裁决、循环预算及回滚影响集 | BCL-only；MSBuild `BeforeTargets="ResolveProjectReferences"` 强制零项目引用 |
