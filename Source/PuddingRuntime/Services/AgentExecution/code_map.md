# PuddingRuntime / Services / AgentExecution 代码地图

> 上级索引：[Services](../code_map.md) · 定位：`AgentExecutionService` 的回合执行、上下文维护、工具调用与输出。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [AgentTurnOrchestrator.cs](AgentTurnOrchestrator.cs) | 组合执行依赖与回合协作者 | 由[执行服务](../AgentExecutionService.cs)创建，保留会话级维护对象 |
| [缓冲状态](BufferedTurnState.cs) · [流式状态](StreamingTurnState.cs) | 请求、用量与结果 | 不同调用和不同枚举不共享可变回合状态 |
| [模型请求](BufferedModelRound.cs) · [工具派发](TurnToolDispatchBridge.cs) · [终态判定](BufferedCompletion.cs) | 缓冲执行阶段 | [阶段结果](TurnRoundAction.cs)交回外层循环处理 |
| [请求准备](StreamingRequest.cs) · [增量](StreamingResponse.cs) · [恢复](StreamingRecovery.cs) · [工具派发](StreamingToolDispatch.cs) | 流式执行阶段 | 保持每帧落库和发送顺序，中断枚举释放上游 |
| [候选生成](WarmPrefixCandidateGenerator.cs) · [终态诊断](TurnStreamDiagnostics.cs) | 压缩与错误报告 | 报告保留可复制的诊断字段 |
| [BufferedTurnRunner.cs](BufferedTurnRunner.cs) | 非流式主循环 | 工具目录在 dispatch 时冻结，新发现工具下轮生效；思考强度统一走 `ReasoningEffortPolicy` |
| [StreamingTurnRunner.cs](StreamingTurnRunner.cs) | SSE 流式主循环 | 与 Buffered 共用冻结前缀、止损与思考强度规则。Hook 与审计共用最终停止原因，只有 Done 才触发成功通知 |
| [TurnInput](TurnInput.cs) · [Steering](TurnSteering.cs) | 当前轮输入围栏、历史注入与中途补充消息 | 只在请求副本替换占位符 |
| [ToolCatalog](TurnToolCatalog.cs) · [ToolAccess](TurnToolAccess.cs) | 工具预加载、目录冻结、轮间提升与准入 | 发现工具在下一轮生效 |
| [ModelSettings](TurnModelSettings.cs) · [RequestBudget](TurnRequestBudget.cs) | 两条路径共用模型配置与上下文预算 | 每次派发独立记录保护尝试和裁剪通知 |
| [ToolFailures](TurnToolFailures.cs) · [SubAgentRuns](TurnSubAgentRuns.cs) | 工具执行统计、故障提示与子任务归档 | 工具失败和截断信息随终态传递 |
| [AgentStreamOutput.cs](AgentStreamOutput.cs) · [TurnJournal](TurnJournal.cs) · [Telemetry](TurnTelemetry.cs) | 流式事件写入、回合记录与观测 | 协调器负责持久化时跳过旧流表写入 |
| [UpstreamRecovery.cs](UpstreamRecovery.cs) | 流式调用在首个增量前中断时续跑 | 每条命令仅限首次领取时续跑一次，校验工具结果并拦截重复调用 |
| [PtcTurn.cs](PtcTurn.cs) | 编程式调用的菜单和执行预算 | 混合模式按需启动程序，子调用交给 [PtcHybridHost](../../Tools/Platform/PtcHybridHost.cs)。仅 PTC 模式使用只读快照，实例授权按工作区项目根解析，并校验执行目录与授权根一致 |
| [TurnCompactionCoordinator.cs](TurnCompactionCoordinator.cs) | 主循环内的上下文压缩触发与安全提交边界 | 仅在前台安全边界提交 |
| [TurnProgressReports.cs](TurnProgressReports.cs) | 执行进度事件与摘要上报 | — |
| [AgentExecutionLlmInvoker.cs](AgentExecutionLlmInvoker.cs) | LLM 调用统一封装（facade 与 legacy 路径） | 绑定冻结视觉路由；透传 `FinishReason`，截断摘要不提交 |
| [AgentExecutionResponseHandler.cs](AgentExecutionResponseHandler.cs) | LLM 输出解析为 Loop 响应并评估终态 | — |
| [WorkBudgetAttempt.cs](WorkBudgetAttempt.cs) | 受管 Work 预算载体到 per-send `LlmAttemptBudget` 转换 | 托管执行缺 facade 或身份不一致时 fail-closed |
| [ExecutionUsageBudgetTracker.cs](ExecutionUsageBudgetTracker.cs) | 单次 dispatch 共享父资源与 Token/成本账本 | 辅助额度不随插件重载重置 |
| [ToolResultContextPolicy.cs](ToolResultContextPolicy.cs) | 工具结果入历史前的体积与头尾截断边界 | 统一 8 KiB，超限原文落盘，终端类预览优先保留末尾 |
| [ToolArgumentPolicy.cs](ToolArgumentPolicy.cs) · [AgentToolArguments.cs](AgentToolArguments.cs) | 工具参数校验与 JSON 纯转换 | — |
| [FailedToolCallTracker.cs](FailedToolCallTracker.cs) · [ToolDiscoveryLoopTracker.cs](ToolDiscoveryLoopTracker.cs) | 重复不变失败与只发现不执行循环止损 | 按 canonical 工具+参数指纹识别 |
| [AgentTurnTimingCollector.cs](AgentTurnTimingCollector.cs) · [StreamPipelineDiagnosticsAccumulator.cs](StreamPipelineDiagnosticsAccumulator.cs) | 单轮耗时与流式热路径诊断聚合 | — |
