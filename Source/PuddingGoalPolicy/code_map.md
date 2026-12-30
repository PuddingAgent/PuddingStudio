# PuddingGoalPolicy 代码地图

[续跑策略](GoalContinuationPolicy.cs) 只读冻结事实，不写库、不调用模型或工具。[工程边界](PuddingGoalPolicy.csproj) 只允许引用[策略契约](../PuddingGoalPolicy.Contracts/code_map.md)。

- `CheckAdmission` 按状态、激活轮次、版本、额度、迭代冲突顺序判定。[派发与受理](../PuddingPlatform.Persistence/Services/Goals/GoalIterationAdmission.cs) 分别读取最新事实。
- `CheckProgress` 取无进展、相同阻塞、基础设施故障三个连续计数的最大值。仅首次达到阈值时允许尝试重排。事务、状态转换与事件写入由 [GoalSettlementStore](../PuddingPlatform.Persistence/Services/Goals/GoalSettlementStore.cs) 负责。
- `AllowsCompletion` 在要求评审时只接受 Satisfied。[结算验证器](../PuddingPlatform/Services/Goals/ConservativeGoalIterationVerifier.cs) 先核对证据，再核对评审。
- `Decide` 给出完整快照的续跑建议，`NextRoundKey` 生成稳定键。生产方按阶段调用纯规则，保留原有状态机与持久化键。
