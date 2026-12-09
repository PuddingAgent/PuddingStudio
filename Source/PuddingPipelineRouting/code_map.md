# PuddingPipelineRouting 代码地图

工作流执行器在一次节点交付时调用此组件。调用者提供当前 attempt 的边裁决、等待中的节点和已使用的回环次数。

| 入口 | 用途 |
|---|---|
| [PipelinePortRouter.cs](PipelinePortRouter.cs) | 判断入口，按边规划命中与剪枝，计算汇合点、回环重试目标及受影响的前向节点 |
| [PipelineOperatorOutput.cs](PipelineOperatorOutput.cs) | 从 judge、scorer 与 classifier 的算子结果生成目录约定的出口和 JSON 数据 |
| [PuddingPipelineRouting.csproj](PuddingPipelineRouting.csproj) | 构建时限制直接项目引用为 DSL |

同一 attempt 的边 ID 必须唯一。存储层需要在同一事务中保存节点结果、边裁决和待调度节点，再对外发布交付事件。
