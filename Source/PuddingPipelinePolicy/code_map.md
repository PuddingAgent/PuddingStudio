# PuddingPipelinePolicy 代码地图

> 上级索引：[Source](../code_map.md) · 定位：任务流水线完成门禁与状态裁决纯函数内核（仅引用 `PuddingPipelinePolicy.Contracts`）。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [PipelineCompletionGateEvaluator.cs](PipelineCompletionGateEvaluator.cs) | 双层完成门禁纯裁决器（L1 必选失败强制降级、L2 `NeedHuman` 暂停防误判、循环/无进展熔断）、节点启/交审批流转与 DAG 撤回影响集计算 | 纯函数、零 I/O；单元测试见 `Tests/Pudding.Components.Tests/PuddingPipelinePolicy/` |
| [PipelineL1Gate.cs](PipelineL1Gate.cs) | 按预期清单核对实收报告、TRX 和证据来源 | 必验项须逐项唯一通过，交接及审批复用同一规则 |
