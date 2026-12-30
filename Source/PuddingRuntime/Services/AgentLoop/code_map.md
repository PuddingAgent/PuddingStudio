# PuddingRuntime / Services / AgentLoop 代码地图

> 上级索引：[Services](../code_map.md) · 定位：Agent Loop 生命周期 Hook 体系、执行护栏、完成判定与 Goal 续跑决策。

## 核心扩展与护栏

| 路径 | 用途 | 关键符号 / 约束 |
|------|------|-----------------|
| [IAgentLoopHook.cs](IAgentLoopHook.cs) · [清单提醒](TaskChecklistReminderHook.cs) | 12 个生命周期扩展点契约（含工具结果改写） | Hook 是建议层，抛异常只跳过该 Hook，绝不中断主链 |
| [AgentExecutionGuardrails.cs](AgentExecutionGuardrails.cs) | 轮次、时长与资源护栏配置 | — |
| [ExecutionControlRegistry.cs](ExecutionControlRegistry.cs) | 每会话的取消与冻结标志注册表 | — |
| [ExecutionJournal.cs](ExecutionJournal.cs) | 执行轮次流水记录模型（`TurnRecord`） | — |
| [CompletionPolicy.cs](CompletionPolicy.cs) · [CanonicalWorkReport.cs](CanonicalWorkReport.cs) | 完成裁定与五段式工作报告解析 | 显式 `CONTINUE` 不得被同轮 `DONE` 覆盖 |
| [AgentOutputTruncationPolicy.cs](AgentOutputTruncationPolicy.cs) | Provider 截断输出的有界恢复策略 | 仅允许一次恢复，再次截断显式失败 |
| [RunAnomalyDetector.cs](RunAnomalyDetector.cs) · [RepeatedActionGuard.cs](RepeatedActionGuard.cs) | 重复输出/重复动作/频率尖峰检测 | 纯函数，无 I/O 无时钟 |
| [SubAgentBudgetLifecycle.cs](SubAgentBudgetLifecycle.cs) | 子代理预算窗口与收尾宽限状态机 | 通知档位与收尾宽限不可跳过 |
| [ToolResultAppendBudget.cs](ToolResultAppendBudget.cs) | 同轮工具结果追加预算控制 | — |

## 内置 Hook 与 Goal 决策

| 路径 | 用途 |
|------|------|
| [ContextHandoffHook.cs](ContextHandoffHook.cs) | 上下文压力升高时建议模型写入交接摘要 |
| [RuntimeMeterHook.cs](RuntimeMeterHook.cs) | 复用现有遥测，在非控制面工具结果末尾附加客观状态栏 `[meter]`（JSON 安全、缺字段省略、异常静默） |
| [HarnessTelemetryHook.cs](HarnessTelemetryHook.cs) | 每轮 Harness 遥测事实脱敏落盘（只落盘不改写结果） |
| [ToolGuidanceHook.cs](ToolGuidanceHook.cs) | 工具失败时注入下一步修复建议 |
| [MemoryDreamSchedulerHook.cs](MemoryDreamSchedulerHook.cs) · [MemoryDreamPolicy.cs](MemoryDreamPolicy.cs) | 记忆整理（Dream）触发策略与 Hook |
| [LoggingAgentLoopHook.cs](LoggingAgentLoopHook.cs) | Loop 阶段事件结构化日志记录 |
| [GoalLoopDecisionHook.cs](GoalLoopDecisionHook.cs) · [GoalLoopDecider.cs](GoalLoopDecider.cs) · [GoalContinuationGate.cs](GoalContinuationGate.cs) | Goal 续跑决策、证据收集（`GoalEvidence`）、轮次账本（`GoalRoundLedger`）与生命周期 |
