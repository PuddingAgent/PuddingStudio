# PuddingRuntime / Services 代码地图

> 上级索引：[PuddingRuntime](../code_map.md) · 定位：Agent 执行引擎、上下文与压缩管线、LLM/语音客户端、子代理及后台服务。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `AgentExecution/` | Buffered/Streaming 双主循环、LLM 调用封装、预算追踪与工具结果边界 | [AgentExecution/code_map.md](AgentExecution/code_map.md) |
| `AgentLoop/` | `IAgentLoopHook` 生命周期扩展、护栏、完成判定、Goal 决策与异常检测 | [AgentLoop/code_map.md](AgentLoop/code_map.md) |

## 核心根服务入口

| 路径 | 用途 | 关键符号 / 约束 |
|------|------|-----------------|
| [AgentExecutionService.cs](AgentExecutionService.cs) | 执行编排入口与会话单写者 | 缺 `[CURRENT USER TURN input_sha256=…]` 围栏即 fail-closed |
| [AgentFirewall.cs](AgentFirewall.cs) | 八道闸门顺序准入（权限、审批、Yolo、沙箱等） | 完全访问授予只放宽授权与审批闸门 |
| [TurnExecutorAdapter.cs](TurnExecutorAdapter.cs) · [RuntimeAgentDispatcher.cs](RuntimeAgentDispatcher.cs) | Web/外部 Turn 入口适配与派发 | 失败诊断透传至 `TurnTerminalInfo.Diagnostic` |
| [AgentSessionManager.cs](AgentSessionManager.cs) · [SessionExecutionGate.cs](SessionExecutionGate.cs) | 活跃会话状态与执行并发闸门 | 记录会话级工具 LRU 序供工具曝光预算淘汰 |
| [ContextPipeline.cs](ContextPipeline.cs) · [ContextPipelineOrchestrator.cs](ContextPipelineOrchestrator.cs) | 分层上下文组装（stable prefix + volatile tail） | 配合 [ContextWindowManager.cs](ContextWindowManager.cs) 与 [SystemPromptBuilder.cs](SystemPromptBuilder.cs) |
| [SubconsciousRecallPipeline.cs](SubconsciousRecallPipeline.cs) | L6 历史召回与摘要缓存 | 心跳和回执不改变会话状态，检索与 Flash 各自限时。可选配置见 `Subconscious:Recall` |
| [ContextCompactionService](ContextCompactionService.cs) · [CompactionCoordinator](CompactionCoordinator.cs) | 会话压缩与预准备 | [WarmPrefixCompaction](WarmPrefixCompaction.cs) · [分块摘要](BoundedCompactionSummary.cs) |
| [压缩与首份输入快照](Diagnostics/CompactionSnapshots.cs) | 关联摘要来源、提交结果和后续请求 | [覆盖证据端口](../../PuddingCore/Abstractions/ICompactionEvidenceReader.cs) |
| [DirectLlmClient.cs](DirectLlmClient.cs) · [DirectLlmTransportOptions.cs](DirectLlmTransportOptions.cs) | 按服务商和模型统计五分钟首字延迟中位数 | 无状态辅助角色可选快模型，主会话保持原路由 |
| [LlmInvocationService.cs](LlmInvocationService.cs) · [LlmRequestBudgetGuard.cs](LlmRequestBudgetGuard.cs) | LLM 网关路由、限流与出站前冻结预算护栏 | [DirectLlmClient.cs](DirectLlmClient.cs)提供只读熔断状态，[ProviderRateLimiter.cs](ProviderRateLimiter.cs)提供可用槽位。调用层区分限流、余额不足与熔断 |
| [SubAgentInvocationService.cs](SubAgentInvocationService.cs) | 子代理委派调用与预算固化 | `model` 须为 `providerId/modelId` |
| [RuntimeExecutionConfigService.cs](RuntimeExecutionConfigService.cs) | 运行时执行预算与 `toolExposure` 配置归一 | 默认可见集 48 个 / 40 KiB |
| [VoiceProviderFactory.cs](VoiceProviderFactory.cs) | 统一 ASR/TTS（Qwen/DashScope 等）与图像生成路由 | — |
| [SandboxExecutor.cs](SandboxExecutor.cs) · [TerminalProcessManager.cs](TerminalProcessManager.cs) | 沙箱命令与受控终端进程执行 | 配合 [TerminalSecurity.cs](TerminalSecurity.cs) |

## 其他领域子目录

| 目录 | 职责 |
|------|------|
| [Background/](Background/) | 潜意识后台作业调度（`SubconsciousJobScheduler` 等） |
| [Deployment/ReleaseTierClassifier.cs](Deployment/ReleaseTierClassifier.cs) | 按仓库相对路径取最高发布级别，L0 直接合入、L1 仅部署前端、L2 按批构建并重启 Core |
| [Plugins/](Plugins/) | 运行时可执行插件管理、加载/卸载与清单目录（`ExecutablePluginService`） |
| [Skills/](Skills/) | Skill 发现、加载与运行时注入 |
| [Improvement/](Improvement/) | 技能价值评分（`SkillValueScorer`）与自进化评估 |
| [GoalMode/](GoalMode/) · [Orchestration/](Orchestration/) · [Pipelines/](Pipelines/) · [TaskPlanning/](TaskPlanning/) | Goal 模式服务、多 Agent 编排、任务流水线子代理执行器/Checker 分类器/`manage_pipeline` 工具与任务规划 |
| [常驻智能体与施工队管理](AgentTools/ManageAgentsTool.cs) | 内置工具与 CLI Hub 共用[参数契约](../../../Tools/StudioCliAgents/manage-agents.schema.json)和执行器，逐次核验当前工作区管理权限，分别处理常驻智能体与任务队员。 |
| [Tools/](Tools/) · [TaskTools/](TaskTools/) · [TodoTools/](TodoTools/) | 工具曝光规划（`ToolExposurePlanner`）及任务/待办服务支撑。[归档制成品](TaskTools/PublishArtifactTool.cs) 绑定当前指派。`manage_tasks` 的 list/get 默认摘要，`verbose=true` 取全文 |
| [Hooks/](Hooks/) · [Events/](Events/) · [Diagnostics/](Diagnostics/) · [Observability/](Observability/) | Hook 装配、领域事件、压缩/执行诊断、[本机性能采集](Diagnostics/HostMetricsService.cs)与遥测 |
| [DeepSeekWeb/](DeepSeekWeb/) · [Retrieval/](Retrieval/) · [Search/](Search/) · [Llm/](Llm/) | 外部网页检索适配、统一检索桥。全文查询按工作区当前项目根选索引，缺失时返回 `NotIndexed` |
| [Messaging/](Messaging/) · [SubAgents/](SubAgents/) | 消息与子代理辅助服务 |
