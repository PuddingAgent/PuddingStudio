# PuddingPipelinePolicy.Contracts 代码地图

> 上级索引：[Source](../code_map.md) · 定位：任务流水线策略叶子契约（BCL-only，零业务宿主依赖），定义节点生命周期、审批门禁模式、双层完成门禁（L1 确定性检查 + L2 Checker 五态裁决）与交接/撤回纯值类型。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [PipelinePolicyContracts.cs](PipelinePolicyContracts.cs) | 节点状态枚举、审批模式、L1/L2 裁决模型、循环/无进展预算与回滚影响集契约 | BCL-only；MSBuild `BeforeTargets="ResolveProjectReferences"` 强制零项目引用 |
