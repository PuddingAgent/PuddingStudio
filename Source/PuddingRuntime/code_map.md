# PuddingRuntime CodeMAP

> 源指纹: Source/PuddingRuntime/**=446-1c8b9cb88bfb · 条目数: 398 · 最近整理: 2026-11-22
> 定位：Agent 运行时核心（Agent Loop / LLM 调用 / 工具系统 / 上下文管线 / 子代理 / 后台学习）；.NET 10 类库，唯一服务注册入口 `DependencyInjection.cs`。
> 本文件只做本项目文件级索引；跨项目调用链、测试工程索引、架构文档索引、运行时目录与构建入口只在根 [`code_map.md`](../../code_map.md)。
> 每对象一行；空字段写 `—`。角色 `observe` 的对象只在文末附录列路径。

## 入口与配置

凭据执行边界统一调用 `../PuddingSecretReferences/CredentialReference.cs`：LLM、Embedding、搜索、余额探针及 CalDAV 在发送前解析引用，未解析引用不发往上游。
`DeepSeekWebServiceCollectionExtensions` 与 `LlmUsageSamplingServiceCollectionExtensions` 将 KeyVault 委托装配给读取器；`Tools/BuiltIns/Management/BootstrapRebootTool.cs` 从 DPAPI 启动缓存解析控制令牌，不依赖 KeyVault HTTP 服务。

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `DependencyInjection.cs` | Runtime 全部服务的注册入口 | `RuntimeServiceExtensions` | `Tools/Platform/PuddingToolServiceCollectionExtensions.cs` | 阈值策略对象须由版本化实现提供，组合根不得凭空编造 |
| `PuddingRuntime.csproj` | 项目文件：目标框架与包引用 | — | — | — |
| `Properties/launchSettings.json` | 本机开发启动档案 | — | — | — |
| `IdleDetector.cs` | 运行时最近活动时间的空闲判定 | `IIdleDetector` | `Services/Background/SubconsciousJobScheduler.cs` | — |
| `Models/GoalQueueState.cs` | Goal 队列的持久化状态模型 | `GoalQueueState` | `Services/GoalMode/GoalModeService.cs` | — |
| `Models/HeartbeatPreference.cs` | 心跳频率的持久化偏好模型 | `HeartbeatPreference` | `Tools/BuiltIns/Agents/AgentSleepTool.cs` | — |
| `Models/MemoryCropModels.cs` | 记忆裁剪前后的原始数据包模型 | `RawContentBundle` | `Services/CroppedLayersProvider.cs` | — |
| `Models/SessionRuntimeRecord.cs` | 会话运行时记录模型 | `SessionRuntimeRecord` | `Services/InMemoryRuntimeSessionStore.cs` | — |
| `Controllers/NativeCapabilityController.cs` | 原生能力执行 API 的入口 | `NativeCapabilityController` | `Services/NativeCapabilityExecutor.cs` | 权限与审批校验完成后才转发执行 |
| `Controllers/PluginCatalogController.cs` | 旧 v1 清单导入、读取与诊断，不贡献工具 | `PluginCatalogController` | `Services/Plugins/PluginManifestCatalog.cs` | — |
| `Controllers/ExecutablePluginsController.cs` | 管理员 v2 包导入与 Agent 级加载/卸载 API | `ExecutablePluginsController` | `Services/Plugins/ExecutablePluginService.cs` | 加载明确授权，退出未确认不可算卸载成功 |
| `Controllers/RuntimeExecuteController.cs` | Runtime 执行 API 的请求入口 | `RuntimeExecuteController` | `Services/TurnExecutorAdapter.cs` | — |
| `Controllers/RuntimeSessionController.cs` | Runtime 会话 API 的入口 | `RuntimeSessionController` | `Services/AgentSessionManager.cs` | — |
| `Services/PuddingConfigLoader.cs` | JSON 配置文件的加载器 | `PuddingConfigLoader` | `Services/PuddingJsonConfig.cs` | — |
| `Services/PuddingJsonConfig.cs` | 服务商与工作区等的配置模型定义 | `PuddingJsonConfig` | `Services/PuddingConfigLoader.cs` | — |
| `Services/RuntimeExecutionConfigService.cs` | 运行时执行配置的加载与规范化 | `IRuntimeExecutionConfigService` | `Services/AgentLoop/AgentExecutionGuardrails.cs` | 请求级轮次与预算覆盖以调用参数为准，配置文件只给默认；`toolExposure` 节给出工具 schema 投递预算（默认 48 个/40 KiB），负值夹回 0 |
| `Services/DefaultExecutionEnvironmentProvider.cs` | 执行环境信息的默认提供者 | `IExecutionEnvironmentProvider` | `Services/SandboxExecutor.cs` | — |
| `Services/StartupEnvironmentInfo.cs` | 启动环境信息的一次性采集与注入 | `StartupEnvironmentInfo` | `Services/SystemPromptBuilder.cs` | — |

## 安全分类器 · 判定算子 · 阈值判据

> 抽象在 `PuddingCore`，实现全在本工程；消费方只依赖抽象端口。准入链路的规则与闸门见 `Services/AgentFirewall.cs`。

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Classification/AgentFullAccessGrantService.cs` | 临时「完全访问模式」授予的签发与失效判定 | `IAgentFullAccessGrantService` | `Services/AgentFirewall.cs` | 只放宽授权与审批闸门；不放宽 Yolo、沙箱、工作区与资源边界 |
| `Classification/ClassificationRuleCurator.cs` | 白名单规则的落库策展与同键冲突裁决 | `ClassificationRuleCurator` | `Tools/Approval/ToolApprovalPortalService.cs` | 五元组规则键禁止通配；同键相反 Effect 时 deny 胜 |
| `Classification/ClassifierArbiterRegistrationState.cs` | 仲裁位注册状态的进程内记录 | `ClassifierArbiterRegistrationState` | `Tools/Approval/ClassifierStatusTool.cs` | — |
| `Classification/ClassifierHealthReporter.cs` | 分类器连续 deferred 计数的健康分档与退避 | `IClassifierHealthReporter` | `Classification/OperatorSceneKeys.cs` | 成功返回即清零该分类器全部键 |
| `Classification/OperatorSceneKeys.cs` | 健康计数场景键的取值与归一 | `OperatorSceneKeys.Normalize` | `Classification/ClassifierHealthReporter.cs` | 默认键赋具名常量，绝不使用空串 |
| `Classification/SystemRuleClassifier.cs` | 零网络的规则快路径分类器 | `SystemRuleClassifier` | `Classification/ClassificationRuleCurator.cs` | 未命中一律 `Unknown`，绝不默认放行 |
| `Classification/ToolCallClassifierPipeline.cs` | 规则与仲裁的求值序编排 | `ToolCallClassifierPipeline` | `Classification/SystemRuleClassifier.cs` | 永久类须达逐分类可信度门槛；仲裁不可用不得折叠为 Deny |
| `Operators/OperatorBase.cs` | 算子的横切基类：超时、异常兜底与审计旁挂 | `OperatorBase<TCtx,TResult>` | `Operators/OperatorEnvironment.cs` | 审计写入失败不改变已定裁决 |
| `Operators/ProjectionBases.cs` | 打分、判定与分类三类投影基类 | `ScorerBase<TCtx>` | `Operators/OperatorBase.cs` | 非虚，不引入新抽象成员 |
| `Operators/OperatorEnvironment.cs` | 算子运行环境的端口集合与判定缓存 | `OperatorEnvironment` | `Operators/OperatorBase.cs` | — |
| `Operators/OperatorRegistry.cs` | 场景算子的注册表与注册期守卫 | `IOperatorRegistry` | `Operators/OperatorEnvironment.cs` | 同场景重复注册或一型多端口一律拒绝 |
| `Operators/PublicApi/SkillValueAccessAdapter.cs` | 公共 DTO 校验与原技能评分器结果映射 | `SkillValueAccessAdapter` | `Services/Improvement/SkillValue/SkillValueScorer.cs` | 数据不足返回空分数；不重写公式、不读取或认证宿主遥测 |
| `Operators/PublicApi/PluginOperatorApiLeaseFactory.cs` | 可信插件调用身份与独立算子租约接线 | `IPluginOperatorApiLeaseFactory` | `Operators/PublicApi/OperatorServiceCollectionExtensions.cs` | 只开放 Core API 1.2 确定性评分；拒绝调用方作用域字段 |
| `Operators/PublicApi/OperatorServiceCollectionExtensions.cs` | 公共算子、模型资源与调用工厂的宿主 DI 装配 | `AddPublicOperators` | `../PuddingOperatorAccess/OperatorAccessService.cs` | 不向插件公开注册表或审批权限 |
| `Operators/PublicApi/ModelEvaluationApiFactory.cs` | 宿主父资源和模型能力绑定，调用结束撤销租约 | `ModelEvaluationApiFactory` | `../PuddingModelEvaluation/ModelEvaluationService.cs` | 父身份不可由 RPC 伪造；分类和评审不控制 Goal 终态 |
| `Operators/PublicApi/ConfiguredExecutionModelBinder.cs` | 冻结当前显式模型路由、平价与容量，复用限流和计费记录 | `IExecutionModelBinder` | `Services/ProviderRateLimiter.cs` | 单次网关请求，无隐式模型选择或重试，密钥留在 Runtime |
| `Operators/Adapters/ToolApprovalOperatorAdapter.cs` | 既有审批分类器到算子端口的适配 | `ToolApprovalOperatorAdapter` | `Tools/Approval/ClassifierToolApprovalReviewer.cs` | 被包装者行为逐位不变；无分数就留空，不伪造 |
| `Operators/Adapters/ToolApprovalOperatorContext.cs` | 审批输入的算子上下文包装 | `ToolApprovalOperatorContext` | `Tools/Approval/ToolApprovalPromptBuilder.cs` | `InputDigest` 只在单一位置计算，否则缓存键失效 |
| `Operators/Adapters/OperatorHealthObserverAdapter.cs` | 算子健康接缝到既有健康面的生产接线 | `OperatorHealthObserverAdapter` | `Classification/ClassifierHealthReporter.cs` | 吞掉自身异常但记 Warning 并可探查 |
| `Operators/Adapters/OperatorAuditSinkAdapter.cs` | 算子审计接缝到既有审计存储的生产接线 | `OperatorAuditSinkAdapter` | `Tools/Platform/AuditLogger.cs` | 存储未接线时丢弃但只记一次 Warning |
| `Thresholds/AcceptanceThresholdPolicyCatalog.cs` | 三个逐标签验收门槛的 id 与默认值定义 | `AcceptanceThresholdPolicyIds` | `Thresholds/DefaultAcceptanceThresholdPolicyProvider.cs` | id 留在运行时层，契约层不得出现供应商名词 |
| `Thresholds/DefaultAcceptanceThresholdPolicyProvider.cs` | 判据解析端口：配置缺失时回落到内置默认 | `IAcceptanceThresholdPolicyProvider` | `Thresholds/AcceptanceThresholdPolicyCatalog.cs` | 未知 id 抛错，不得静默返回默认值 |

## Agent Loop · 上下文管线

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Services/AgentCompactionNotifier.cs` | 压缩生命周期通知的对外发布 | `AgentCompactionNotifier` | `Services/ContextCompactionService.cs` | — |
| `Services/AgentContextCompactionSummaryGenerator.cs` | 由当前运行时 Agent 生成压缩摘要 | `IContextCompactionSummaryGenerator` | `Services/FlashContextCompactionSummaryGenerator.cs` | — |
| `Services/AgentExecution/AgentExecutionLlmInvoker.cs` | LLM 调用的统一封装（facade 与 legacy 两条路径） | `AgentExecutionLlmInvoker` | `Services/LlmInvocationService.cs` | 每次调用绑定冻结视觉路由，包含 SSE yield 后的摘要调用；透传 FinishReason，截断摘要不提交 |
| `Services/BudgetedSendAttemptObserver.cs` | 发送边界的预算记账观察者 | `BudgetedSendAttemptObserver` | `PuddingCore/Observability/LlmSendAttemptScope.cs`、`Services/LlmInvocationService.cs` | 唯一预算写入者；未接线前不改变现有单 attempt 行为 |
| `Services/AgentExecution/WorkBudgetAttempt.cs` | 受管 Work 预算载体到每次发送 `LlmAttemptBudget` 的共享转换 | `WorkBudgetAttempt` | `Services/AgentExecution/AgentExecutionLlmInvoker.cs` | 托管执行缺 facade 或身份不一致时 fail-closed；每次发送独立 attempt、同 Work 账户复用；无载体保持旧直连行为 |
| `Services/AgentExecution/AgentExecutionResponseHandler.cs` | LLM 输出解析为 Loop 响应并评估终态 | `AgentExecutionResponseHandler` | `Services/AgentLoop/CompletionPolicy.cs` | — |
| `Services/AgentExecution/AgentExecutionService.Buffered.cs` | 非流式主循环（partial） | `AgentExecutionService` | `Services/AgentExecution/AgentExecutionService.Streaming.cs` | 工具目录在 dispatch 时冻结，新发现的定义只在下一次 LLM round 生效；思考强度由 `ReasoningEffortPolicy.Resolve` 合成后写入 ConfigOverride，两条路径同源 |
| `Services/AgentExecution/AgentExecutionService.Streaming.cs` | SSE 流式主循环（partial） | `AgentExecutionService` | `Services/AgentExecution/AgentExecutionService.Buffered.cs` | 与 Buffered 共用冻结前缀与止损语义；思考强度合成同样走 `ReasoningEffortPolicy`，不得另写一套继承规则 |
| `Services/AgentExecution/AgentToolArguments.cs` | tool-call JSON 到参数的纯转换 | `AgentToolArguments` | `Tools/BuiltIns/Skills/AgentSkillTool.cs` | 纯函数，不读写状态 |
| `Services/AgentExecution/AgentTurnTimingCollector.cs` | 单轮耗时检查点的采集 | `AgentTurnTimingCollector` | `Tools/BuiltIns/Diagnostics/AgentDiagnosticsTool.cs` | — |
| `Services/AgentExecution/ExecutionUsageBudgetTracker.cs` | 单次 dispatch 的共享父资源与 Token/成本账本 | `ExecutionUsageBudgetTracker` | `../PuddingExecutionResources/ExecutionResourceScope.cs` | 主模型/旧委派事后记账；模型算子预留结算；辅助额度不随插件重载重置，输入仍为单请求容量 |
| `Services/AgentExecution/FailedToolCallTracker.cs` | 同一工具与参数的不变失败检测 | `FailedToolCallTracker` | `Services/AgentLoop/ExecutionJournal.cs` | 指纹按 canonical 工具与参数计算 |
| `Services/AgentExecution/NoOpKeyVaultService.cs` | 无密钥库宿主的降级实现 | `NoOpKeyVaultService` | `Services/JevDecisionOptionsProvider.cs` | — |
| `Services/AgentExecution/StreamPipelineDiagnosticsAccumulator.cs` | 流式热路径诊断量的线程安全聚合 | `StreamPipelineDiagnosticsAccumulator` | `Tools/BuiltIns/Diagnostics/AgentDiagnosticsTool.cs` | — |
| `Services/AgentExecution/ToolDiscoveryLoopTracker.cs` | 只发现不执行的循环检测 | `ToolDiscoveryLoopTracker` | `Tools/BuiltIns/Search/SearchToolsTool.cs` | 不同查询文本归入同一进展族 |
| `Services/AgentExecution/ToolResultContextPolicy.cs` | 工具结果进入模型历史前的体积边界 | `ToolResultContextPolicy` | `Tools/Platform/ToolInvocationService.cs` | 边界不可协商；存储失败也必须返回有界预览；统一 8 KiB，终端类预览头尾 1:3，其他 3:1，超限全文落盘 |
| `Services/AgentExecutionService.cs` | 执行编排入口与 session 单写者 | `AgentExecutionService` | `Services/AgentExecution/AgentExecutionService.Buffered.cs` | 本轮输入须以 `CURRENT USER TURN/input_sha256` 围栏，缺失即 fail-closed |
| `Services/AgentFirewall.cs` | 八道闸门的顺序准入 | `AgentFirewall` | `Classification/AgentFullAccessGrantService.cs` | 完全访问授予只放宽授权与审批闸门 |
| `Services/AgentInvocationDispatchFactory.cs` | 由消息元数据构造执行请求 | `IAgentInvocationDispatchFactory` | `Services/RuntimeAgentDispatcher.cs` | 父身份解析失败即报错，不伪造会话 id |
| `Services/AgentLoop/AgentExecutionGuardrails.cs` | Agent Loop 的执行预算与护栏配置 | `AgentExecutionGuardrails` | `Services/RuntimeExecutionConfigService.cs` | — |
| `Services/AgentLoop/RunAnomalyDetector.cs` | Run 级滑动窗口异常检测：重复输出 / 重复动作 / 频率尖峰 → Notice/Pause 判定 | `RunAnomalyDetector` | `Services/AgentLoop/AgentExecutionGuardrails.cs` | 纯函数，无 I/O 无时钟；P0-b 待接线 |
| `Services/AgentLoop/AgentExecutionOutcomePolicy.cs` | 名义成功转降级判定的启发式 | `AgentExecutionOutcomePolicy` | `Services/AgentLoop/CompletionPolicy.cs` | — |
| `Services/AgentLoop/AgentLoopResponse.cs` | Agent Loop 单轮响应的模型 | `AgentLoopResponse` | `Services/AgentExecution/AgentExecutionResponseHandler.cs` | — |
| `Services/AgentLoop/AgentOutputTruncationPolicy.cs` | provider 截断输出的有界恢复策略 | `AgentOutputTruncationPolicy` | `Services/AgentExecution/AgentExecutionService.Streaming.cs` | 只允许一次立即行动恢复，再次截断即显式失败 |
| `Services/AgentLoop/CanonicalWorkReport.cs` | 五段式工作报告的解析与校验 | `CanonicalWorkReport` | `Tools/BuiltIns/Agents/SubAgentTool.cs` | 显式 CONTINUE 不得被同轮 DONE 提升覆盖 |
| `Services/AgentLoop/CompletionPolicy.cs` | 完成判定的裁定枚举 | `CompletionVerdict` | `Services/AgentLoop/CanonicalWorkReport.cs` | — |
| `Services/AgentLoop/ExecutionControlRegistry.cs` | 每会话的取消与冻结标志注册表 | `ExecutionControlRegistry` | `Services/SessionExecutionGate.cs` | — |
| `Services/AgentLoop/ExecutionJournal.cs` | 执行轮次的流水记录模型 | `TurnRecord` | `Services/AgentExecution/FailedToolCallTracker.cs` | — |
| `Services/AgentLoop/IAgentLoopHook.cs` | Loop 生命周期的钩子契约 | `IAgentLoopHook` | `Services/AgentLoop/LoggingAgentLoopHook.cs` | — |
| `Services/AgentLoop/LoggingAgentLoopHook.cs` | Loop 各阶段事件写入结构化日志 | `LoggingAgentLoopHook` | `Services/AgentLoop/IAgentLoopHook.cs` | — |
| `Services/AgentLoop/SubAgentBudgetLifecycle.cs` | 子代理预算窗口的状态机 | `SubAgentBudgetLifecycle` | `Services/SubAgentInvocationService.cs` | 通知档位与收尾宽限不可跳过 |
| `Services/AgentMemorySummaryContextBuilder.cs` | 由会话摘要文件构造历史上下文层 | `AgentMemorySummaryContextBuilder` | `Services/ContextPipelineOrchestrator.cs` | — |
| `Services/AgentSessionManager.cs` | 活跃 Agent 实例的会话管理 | `AgentSessionManager` | `Services/AgentExecutionService.cs` | 另存工具最近使用序（会话隔离、单调递增），供工具曝光预算按 LRU 淘汰 |
| `Services/AgentWakeQueue.cs` | 心跳唤醒队列的到期判定与出队 | `AgentWakeQueue` | `Tools/BuiltIns/Agents/AgentSleepTool.cs` | 出队须扫描全部已到期项，不得只看队首 |
| `Services/Background/SubconsciousConsolidationHook.cs` | 主对话完成后投递后台整合任务 | `SubconsciousConsolidationHook` | `Services/Background/SubconsciousWorkerService.cs` | — |
| `Services/Background/SubconsciousDiagnosticLog.cs` | 潜意识管道诊断日志的选项与写入 | `SubconsciousDiagnosticLogOptions` | `Tools/BuiltIns/Management/SubconsciousTriggerTool.cs` | — |
| `Services/Background/SubconsciousJobScheduler.cs` | 潜意识作业的可租约窗口决策 | `SubconsciousJobScheduler` | `IdleDetector.cs` | — |
| `Services/Background/SubconsciousRuntimeControlService.cs` | 潜意识管道的运行时开关 | `ISubconsciousRuntimeControl` | `Tools/BuiltIns/Management/SubconsciousTriggerTool.cs` | — |
| `Services/Background/SubconsciousWorkerService.cs` | 持久潜意识作业的消费循环 | `SubconsciousWorkerService` | `Services/SubconsciousPlanGenerationService.cs` | — |
| `Services/CanonicalChatTranscriptSynchronizer.cs` | 平台转录到记忆库的增量镜像 | `CanonicalChatTranscriptSynchronizer` | `../PuddingMemoryEngine/` | 高水位持久化加分页幂等，可重复执行 |
| `Services/CompactionCoordinator.cs` | 会话压缩的单飞锁与冷却限流 | `CompactionCoordinator` | `Services/ContextCompactionService.cs` | — |
| `Services/CompactionCoverageFilter.cs` | 压缩覆盖集合的加载与片段过滤 | `CompactionCoverageFilter` | `Services/ContextCompactionService.cs` | 清单缺失或非法时按无覆盖处理 |
| `Services/CompactionEvidenceReader.cs` | 已提交覆盖清单的分页回查 | `ICompactionEvidenceReader` | `../PuddingRuntimeTests/Services/CompactionEvidenceReaderTests.cs` | 工作区/会话/Agent 范围校验；canonical Turn ID、旧摘要清单与原文窗口；缺失/损坏显式返回 |
| `Services/CompactionEvidenceLocator.cs` | 宿主生成的固定大小摘要来源定位块 | `CompactionEvidenceLocator` | `Services/WarmPrefixCompaction.cs` | 自动与手动摘要共同使用；事前预留、事后完整计量；不依赖模型生成 ID |
| `Services/CompositeContextCompactionSummaryGenerator.cs` | 组合式压缩摘要生成器 | `CompositeContextCompactionSummaryGenerator` | `Services/AgentContextCompactionSummaryGenerator.cs` | — |
| `Services/CompositionRecoveryService.cs` | 由持久化 Composition 水合工具集合 | `CompositionRecoveryService` | `Services/PersistentCompositionVersionRegistry.cs` | 恢复失败须显式报出，不得静默降级为空集合 |
| `Services/CompositionSnapshot.cs` | 逐请求的提示词与工具投影哈希归因 | `CompositionSnapshot` | `Services/SqliteCompositionStore.cs` | — |
| `Services/ContextAssemblyService.cs` | 上下文合成的稳定对外契约 | `IContextAssemblyService` | `Services/ContextPipeline.cs` | — |
| `Services/ContextBudgetAllocator.cs` | 上下文预算的算术与压缩档位 | `ContextBudgetAllocator` | `Services/ContextWindowManager.cs` | — |
| `Services/ContextCompactionOptions.cs` | 上下文压缩的配置选项 | `ContextCompactionOptions` | `Services/ContextCompactionService.cs` | — |
| `Services/ContextCompactionService.cs` | 上下文压缩执行与覆盖清单写入 | `IContextCompactionService` | `Services/CurrentTurnCompactionGuard.cs` | 围栏 Turn 落入候选时须在任何写入前 fail-closed；warm-prefix 按持久 ID 或转录身份覆盖，同文旧回复可由前后两个精确用户身份定位，未投影原文、附件规范信封与摘要、清单、代次原子归档 |
| `Services/ContextCompactionService.TokenEstimation.cs` | 压缩服务的 Token 估算（partial） | `ContextCompactionService` | `Services/ContextCompactionService.cs` | — |
| `Services/ContextCompactionStrategy.cs` | 压缩策略的选择与分级填充 | `ContextCompactionStrategy` | `Services/ContextWindowManager.cs` | — |
| `Services/ContextHealthEvaluator.cs` | 上下文健康度的评估 | `ContextHealthEvaluator` | `Tools/BuiltIns/Diagnostics/AgentDiagnosticsTool.cs` | 占用率分母 = 模型窗口、门禁分母 = 有效输入窗口，两者不可混用；容量分量与来源须如实输出，回退输出预算单列而不得冒充用户预算（见下「关键语义」） |
| `Services/ContextLayerContracts.cs` | 上下文分层的契约模型 | `ContextLayerContracts` | `Services/ContextPipelineLayers.cs` | — |
| `Services/ContextPipeline.cs` | 分层上下文组装的对外实现 | `ContextPipeline` | `Services/ContextPipelineLayers.cs` | 稳定 system prefix 与本轮 User tail 必须分离 |
| `Services/ContextPipelineLayers.cs` | 上下文各层的装配 | `ContextPipelineLayers` | `Services/ContextPipelineOrchestrator.cs` | 工具目录取数必须经 `ResolveToolDescriptors`（携带 `ToolExecutionContext`）：退回 `ListAvailable(policy, workspaceId)` 会让 host-catalog 工具源整体缺席（实测目录报 6 个而可用 40+） |
| `Services/AgentPromptSnapshot.cs` | 推理使用的实例提示词快照 | `AgentPromptSnapshot` | `Services/SystemPromptBuilder.cs` | 按 manifest 文档引用读取 UTF-8；分层与直接构建共用实例名称、角色和提示词来源 |
| `Services/ContextPipelineOrchestrator.cs` | 上下文组装编排与分层占比快照 | `ContextPipelineOrchestrator` | `Services/ContextPipelineLayers.cs` | BuildSessionMessagePreviews 仅供快照显示，不可回填模型历史 |
| `Services/ContextWindowConstants.cs` | 上下文窗口的命名常量 | `ContextWindowConstants` | `Services/ContextWindowManager.cs` | — |
| `Services/ContextWindowManager.cs` | 上下文窗口、水合及持久消息身份登记 | `ContextWindowManager` | `Services/ContextCompactionService.cs` | PruneHydratedHistory 只筛选原对象，保留正文、附件、身份与完整工具批次；暖历史及新 checkpoint 保留持久 ID；CaptureCompactionSources 捕获逐条来源；压缩事件共用 compactionId |
| `Services/ControllerRoutedLlmClient.cs` | 经 Controller 中转的 LLM 客户端 | `ControllerRoutedLlmClient` | `Services/LlmInvocationService.cs` | — |
| `Services/CroppedLayersProvider.cs` | 用 Flash 模型裁剪记忆原始层 | `CroppedLayersProvider` | `Models/MemoryCropModels.cs` | — |
| `Services/CurrentTurnCompactionGuard.cs` | 当前轮是否落入压缩候选的守卫 | `CurrentTurnCompactionGuard` | `Services/ContextCompactionService.cs` | — |

### 「约束」列·关键语义（逐字原文）

> 下列为上方表「约束」列的**逐字原文**（行序与表一致）；表内已缩为语义摘要，并以 `（见下「关键语义」）` 指回本段。

- `Services/ContextHealthEvaluator.cs`
  占用率分母 = 模型窗口、门禁分母 = 有效输入窗口，两者不可混用；同时如实输出容量分量与来源（`ProviderInputLimitTokens`/`RequestedOutputBudgetTokens`/`SafetyBufferTokens`/`EffectiveWindowSource`），回退输出预算必须记为 `fallback_output_reserve` 而不得冒充用户预算

## LLM 调用 · 多模态 · 会话事件 · 记忆写入

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Services/DashScopeAsrProvider.cs` | 百炼 DashScope 语音识别 Provider | `IAsrHttpRecognizer` | `Services/VoiceProviderFactory.cs` | — |
| `Services/QwenMessageAsrProvider.cs` | Qwen Message 完整录音与实时 PCM 双入口适配 | `IAsrHttpRecognizer`、`IStreamingSpeechRecognizer` | `../PuddingSpeech/QwenAsr.cs` | 真实 PCM WAV；实时输入不等待录音结束，finish 后排空；不向业务层暴露模型协议 |
| `Services/DashScopeTtsProvider.cs` | 百炼语音合成与增量 SSE | `ITtsProvider` | `Services/VoiceProviderFactory.cs`、`../PuddingSpeech/QwenTts.cs` | ResponseHeadersRead；Qwen3 流式 WAV 归一为 PCM；结束标记缺失报错；供应商错误映射为脱敏语音错误 |
| `Services/DeepSeekWeb/DeepSeekWebSettingsProvider.cs` | DeepSeek 凭据解析：`deepseek_search` 节优先，回退 `providerId=deepseek` | `DeepSeekWebSettingsProvider` | `Tools/BuiltIns/Search/DeepSeekSearchTool.cs` | 错误含两处配置路径且不回显 Key；disabled 终态不回退 |
| `Services/DeepSeekWeb/DeepSeekWebServiceCollectionExtensions.cs` | DeepSeek Search/Fetch 组件在工具组合根的装配入口 | `AddPuddingDeepSeekWeb` | `Tools/Platform/PuddingToolServiceCollectionExtensions.cs` | 只注册配置解析/传输/协议服务；两个工具由 `[Tool]` assembly scan 纳入，不单独登记 |
| `Services/DeepSeekWeb/WebClientDeepSeekTransport.cs` | 组件传输端口到既有 `IWebClient` 的原样适配 | `WebClientDeepSeekTransport` | `../PuddingDeepSeekWeb/DeepSeekWebTransport.cs` | 不分类、不重试、不吞异常；错误语义归组件所有 |
| `Services/Demo/DemoDesktopHostBridge.cs` | 演示用的嵌入式宿主桥接实现 | `DemoDesktopHostBridge` | `Services/INativeHostBridge.cs` | — |
| `Services/DesignCouncilRuntimeService.cs` | MOA 设计委员会的运行时适配与状态持久化 | `IDesignCouncilRuntimeService` | `Services/InMemorySubAgentOrchestrationRunStore.cs` | 派发为只读，结果由调用方回填 |
| `Services/Diagnostics/RuntimeDiagnosisEngine.cs` | 四维运行时指标的确定性诊断 | `RuntimeDiagnosisEngine` | `Tools/BuiltIns/Diagnostics/AgentDiagnosticsTool.cs` | 无证据判 unknown，绝不判 healthy；工具装配失败是确定事实（计入证据），但「无失败」不得充当已跑检查 |
| `Services/DirectLlmClient.cs` | 按选中模型协议直连 LLM 的客户端 | `DirectLlmClient` | `Services/FrozenVisionContextAccessor.cs` | 视觉能力只读冻结快照，无快照即 fail-closed |
| `Services/LlmFailureDiagnostics.cs` | 分类证据与有界尝试快照随异常跨层传递 | `LlmFailureDiagnostics` | `Services/DirectLlmClient.cs` | 重试状态取真实控制流；每次耗时独立计量 |
| `Services/Diagnostics/TerminalDiagnosticExport.cs` | 终态事故投影与可复制报告 | `TerminalDiagnosticExport` | `Services/AgentExecutionService.cs` | 保留全部已采集尝试；TurnId/RunId 来自执行身份，不用 MessageId 替代 |
| `Services/DirectMemoryLlmClient.cs` | 面向记忆的独立配置 LLM 客户端 | `IMemoryLlmClient` | `Services/LlmInvocationService.cs` | — |
| `Services/EmbeddingGenerationHook.cs` | 在 Loop 节点为章节生成嵌入向量 | `EmbeddingGenerationHook` | `Services/OpenAiEmbeddingService.cs` | — |
| `Services/Events/EventDispatcher.cs` | 持久事件队列的出队与分发 | `EventDispatcher` | `Services/Events/InternalEventBus.cs` | — |
| `Services/Events/EventPreprocessor.cs` | 事件的去重与批处理窗口 | `IEventPreprocessor` | `Services/Events/EventDispatcher.cs` | — |
| `Services/Events/InternalEventBus.cs` | 进程内即时事件总线 | `IInternalEventBus` | `Services/Events/EventDispatcher.cs` | 只承载非关键在线通知 |
| `Services/FlashContextCompactionSummaryGenerator.cs` | 用 Flash 模型生成压缩结构化摘要 | `FlashContextCompactionSummaryGenerator` | `Services/CompositeContextCompactionSummaryGenerator.cs` | — |
| `Services/FrozenVisionContextAccessor.cs` | 视觉路由快照的调用链冻结通道 | `FrozenVisionContextAccessor` | `Services/DirectLlmClient.cs` | 无上下文即 null，fail-closed |
| `Services/GoalMode/GoalModeOptions.cs` | Goal 模式的配置选项 | `GoalModeOptions` | `Services/GoalMode/GoalModeService.cs` | 默认关闭，不改变既有 Agent 行为 |
| `Services/GoalMode/GoalModeService.cs` | 连续自主目标循环的实现 | `IGoalModeService` | `Services/TaskTools/GoalResumeTool.cs` | — |
| `Services/GoalMode/IGoalModeService.cs` | Goal 模式的服务契约 | `IGoalModeService` | `Services/GoalMode/GoalModeService.cs` | — |
| `Services/HeartbeatService.cs` | 超时会话的资源清理扫描 | `HeartbeatService` | `Services/AgentSessionManager.cs` | 只管会话超时清理，不是 Agent 自主心跳编排 |
| `Services/HistoryPrefixReconciler.cs` | 规范化历史与 canonical 转录的对齐 | `HistoryPrefixReconciler` | `Services/ContextWindowManager.cs` | 完整前缀验证后才传递持久身份；用户信封按源内容 hash 对齐，不向未投影工具消息推断 ID |
| `Services/Hooks/HookPublisher.cs` | 生命周期事件到内部事件总线的薄适配 | `IHookPublisher` | `Services/Events/InternalEventBus.cs` | — |
| `Services/AgentLoop/ContextHandoffHook.cs` | 上下文过半时建议工作模型留下交接摘要 | `ContextHandoffHook` | `DependencyInjection.cs`、Host Runtime DI | 冻结容量与用量快照；30 分钟冷却；保留 JSON 结构；不调用 LLM/数据库，不触发压缩 |
| `Services/Hooks/SessionCompressedMemoryMaintenanceHook.cs` | 会话压缩事件到持久维护作业的桥接 | `SessionCompressedMemoryMaintenanceHook` | `Services/Background/SubconsciousWorkerService.cs` | — |
| `Services/Improvement/Rsi/IRsiTrajectorySource.cs` | 轨迹取数的身份上下文契约 | `RsiScope` | `Services/Improvement/Rsi/RsiTrajectorySource.cs` | 身份由调用方给出，本层不推导 |
| `Services/Improvement/Rsi/RsiToolOutcome.cs` | 工具调用结局的三态枚举 | `RsiToolOutcome` | `Services/Improvement/Rsi/RsiToolOutcomeDeriver.cs` | Unknown 占零值，缺省落在未知而非成功 |
| `Services/Improvement/Rsi/RsiToolOutcomeDeriver.cs` | 由退出码与错误字段推导工具结局 | `RsiToolOutcomeDeriver` | `Services/Improvement/Rsi/RsiToolOutcome.cs` | 两者皆缺一律 Unknown，不抛异常 |
| `Services/Improvement/Rsi/RsiTrajectoryAssembler.cs` | 事件行装配为带结局标注的轨迹 | `RsiTrajectoryAssembler` | `Services/Improvement/Rsi/RsiTypes.cs` | 失败步不丢弃；配对前须按序号稳定排序 |
| `Services/Improvement/Rsi/RsiTrajectorySource.cs` | 会话级轨迹源实现 | `IRsiTrajectorySource` | `Services/Improvement/Rsi/RsiTrajectoryAssembler.cs` | 只编排，不重写 |
| `Services/Improvement/Rsi/RsiTypes.cs` | 轨迹的步骤与事件行模型 | `RsiToolStep` | `Services/Improvement/Rsi/RsiTrajectoryAssembler.cs` | — |
| `Services/Improvement/SkillValue/SkillValueOperatorContext.cs` | 技能价值打分的场景输入 | `SkillValueOperatorContext` | `Services/Improvement/SkillValue/SkillValueScorer.cs` | 只承载真实存在的事实，不用零值占位 |
| `Services/Improvement/SkillValue/SkillValueScene.cs` | 技能价值场景的常量与刻度定义 | `SkillValueScene` | `Services/Improvement/SkillValue/SkillValueScorer.cs` | — |
| `Services/Improvement/SkillValue/SkillValueScorer.cs` | 技能价值的纯确定性打分器 | `SkillValueScorer` | `Services/Improvement/SkillValue/SkillValueScene.cs` | 无观测数据走不足档，不等于低分；阈值必须外置 |
| `Services/INativeHostBridge.cs` | 宿主原生能力桥接契约 | `INativeHostBridge` | `Controllers/NativeCapabilityController.cs` | — |
| `Services/InMemoryRuntimeSessionStore.cs` | 会话运行时记录的进程内存储 | `InMemoryRuntimeSessionStore` | `Models/SessionRuntimeRecord.cs` | — |
| `Services/InMemorySubAgentOrchestrationRunStore.cs` | MOA run 快照的进程内存储 | `ISubAgentOrchestrationRunStore` | `Services/DesignCouncilRuntimeService.cs` | 版本 CAS 防重复领取，不做跨重启恢复 |
| `Services/IRuntimeLlmClient.cs` | LLM 客户端抽象 | `IRuntimeLlmClient` | `Services/DirectLlmClient.cs` | — |
| `Services/JevDecisionOptionsProvider.cs` | Jev 连接参数的解析（资源池优先） | `IJevDecisionOptionsProvider` | `Services/JevDecisionService.cs` | 未配置即报错，绝不返回空端点；密钥不入日志；资源池 apiKey 为 `{{vault:…}}` 引用时必须经 KeyVault 解开，解不开按未配置失败 |
| `Services/JevDecisionService.cs` | Jev 决策模型的 HTTP 适配器 | `JevDecisionService` | `Tools/Approval/JevToolCallClassifier.cs` | 返回结构化决策数据；非 2xx 一律 fail-closed |
| `Services/KnowledgeAccessRuntime.cs` | Runtime 侧知识基础设施的访问桥接 | `KnowledgeAccessRuntime` | `Tools/BuiltIns/Memory/MemoryLibraryTool.cs` | — |
| `Services/LlmInvocationPurposeAccessor.cs` | 单次 LLM 调用的计费归因作用域 | `LlmInvocationPurposeAccessor` | `Services/DirectLlmClient.cs` | 嵌套调用完成后必须恢复外层作用域 |
| `Services/LlmInvocationService.cs` | LLM 调用的稳定对外门面 | `ILlmInvocationService` | `Services/IRuntimeLlmClient.cs` | — |
| `Services/LlmProfileResolver.cs` | provider 与 profile 到完整配置的解析 | `ILlmProfileResolver` | `Services/PuddingJsonConfig.cs` | — |
| `Services/LlmReplyBudget.cs` | 单轮回复输出上限与窗口预留的唯一口径 | `LlmReplyBudget` | `Services/LlmRequestBudgetGuard.cs` | 登记 `MaxOutputTokens`（393,216）是模型输出**能力**上限，不是本轮申请量；请求 `max_tokens` 与窗口预留同取 `min(登记, 64,000)`，未登记或 0 原样透传（不臆造上限、不预留）。1M 窗口有效输入 605,760 → 934,976 |
| `Services/LlmRequestBudgetGuard.cs` | 请求级预算守卫与软压缩触发；输入上限文案解析；失败异常带推导分量 | `LlmRequestBudgetGuard` | `Services/ContextCompactionService.cs` | 上限解析须认两种文案：`Range of input length` / `maximum context length is N tokens`；摘要 raw 不回写主校准（ADR-095 D6）；`Prepare` 仅超限时、`CaptureLlmRequest` 后、删消息前剪枝；未超限不动历史 |
| `Services/LlmRequestTextBudget.cs` | 路由无关的独立文本上传预算与发送前复核（provider/endpoint 身份存在即按窗口折算，缺身份则不虚构预算） | `LlmRequestTextBudget` | `Services/LlmRequestBudgetGuard.cs` | 每轮检查文本与工具定义；预算=6 B/token × 有效输入窗口（下限 512 KiB），图片另走视觉预算；超限零发送，携带压缩原因及体积分解；`MeasureTool` 与工具曝光预算同序列化口径 |
| `Services/BoundedCompactionSummary.cs` | 选中历史的有界分段总结与递归归并 | `BoundedCompactionSummary` | `Services/AgentExecutionService.cs` | 128 KiB 分段、64 次调用与 4 层恢复上限；截断/超额从完整源精简重生成，再拆段归并；返回逐次诊断，部分摘要不提交 |
| `Services/Diagnostics/CompactionDiagnosticJournal.cs` | 压缩计划、分段请求/返回及提交结果的本地脱敏现场 | `CompactionDiagnosticJournal` | `Services/AgentExecutionService.cs` | 每案 8 MiB、最多 32 案/7 天；为中断和终态预留 64 KiB，大段提交内容单独记录；记录前后请求形状，凭据脱敏，截断/写入失败显式可见 |
| `Services/ManagedOggOpusTranscoder.cs` | 频道短音频的纯托管转码 | `IAudioTranscoder` | `Services/DashScopeTtsProvider.cs` | — |
| `Services/MemoryLlmInvocationClient.cs` | 面向记忆的共享门面 LLM 客户端 | `IMemoryLlmClient` | `Services/LlmInvocationService.cs` | — |
| `Services/MemoryMaintenancePlanWriteCommandMapper.cs` | 记忆维护方案到写命令的映射 | `MemoryMaintenancePlanWriteCommandMapper` | `Services/SubconsciousPlanGenerationService.cs` | — |
| `Services/MemoryQualityFilter.cs` | 记忆质量检查与拒收判定 | `MemoryQualityResult` | `Tools/BuiltIns/Memory/SaveMemoryTool.cs` | — |
| `Services/MemorySnippetRelevanceCalculator.cs` | 记忆线索关联度的计算 | `MemorySnippetRelevanceCalculator` | `Services/CroppedLayersProvider.cs` | — |
| `Services/MemoryWikiPageUpdateService.cs` | 记忆 Wiki 页面的更新 | `MemoryWikiPageUpdateService` | `Services/WikiPageWriteEntry.cs` | — |
| `Services/MemoryWriteCoordinator.cs` | 记忆写入的协调 | `MemoryWriteCoordinator` | `Tools/BuiltIns/Memory/SaveMemoryTool.cs` | — |
| `Services/MessageLogStripper.cs` | 消息日志中的隐私内容剥离 | `MessageLogStripper` | `Services/Messaging/MessageDeliveryDispatcher.cs` | — |
| `Services/Messaging/AgentExecutionAdmissionCoordinator.cs` | 前后台投递的准入与抢占协调 | `AgentExecutionAdmissionCoordinator` | `Services/Messaging/AgentExecutionStateRegistry.cs` | 前台需求到达时抢占活动后台投递 |
| `Services/Messaging/AgentExecutionStateRegistry.cs` | Agent 执行状态的进程内注册表 | `IAgentExecutionStateRegistry` | `Services/Messaging/DefaultAgentExecutionAvailabilityProvider.cs` | — |
| `Services/Messaging/DefaultAgentExecutionAvailabilityProvider.cs` | 由执行状态注册表派生可用性 | `IAgentExecutionAvailabilityProvider` | `Services/Messaging/AgentExecutionStateRegistry.cs` | 投影缺失报 unknown，不由队列缺席推导空闲 |
| `Services/Messaging/MessageDeliveryDispatcher.cs` | 持久消息投递的领取与受理 | `MessageDeliveryDispatcher` | `Services/Messaging/AgentExecutionAdmissionCoordinator.cs` | 会话身份解析失败即重试或死信，绝不回落到主会话 |

## 子代理 · 编排 · 任务 · 会话存储 · 技能

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Services/NativeCapabilityExecutor.cs` | 宿主原生能力执行前的本地守门 | `NativeCapabilityExecutor` | `Services/SandboxExecutor.cs` | — |
| `Services/NoOpTerminalProcessManager.cs` | 终端进程管理器的空实现降级 | `NoOpTerminalProcessManager` | `Services/TerminalProcessManager.cs` | — |
| `Services/Observability/AmbientRuntimeTraceAccessor.cs` | 环境运行时追踪的访问器 | `IRuntimeTraceAccessor` | `Tools/BuiltIns/Diagnostics/AgentDiagnosticsTool.cs` | — |
| `Services/OpenAiEmbeddingService.cs` | OpenAI 兼容的嵌入向量生成 | `IEmbeddingService` | `Services/SessionChunkIndexer.cs` | — |
| `Services/Orchestration/AgentOrchestrationNodeInputResolver.cs` | 由图输入与上游端口解析节点输入 | `AgentOrchestrationNodeInputResolver` | `Services/Orchestration/AgentOrchestrationWorkerService.cs` | 未实现的 sourcePath 与 targetKey 一律拒绝 |
| `Services/Orchestration/AgentOrchestrationWorkerService.cs` | 编排节点的领取与原子推进 | `AgentOrchestrationWorkerService` | `Services/Orchestration/AgentOrchestrationNodeInputResolver.cs` | 续租与 fence 提交保证单写者 |
| `Services/Orchestration/ImageGenerateOrchestrationNodeExecutor.cs` | 图像生成节点的执行器 | `IAgentOrchestrationNodeExecutor` | `Services/VolcengineArkImageGenerationProvider.cs` | 使用稳定幂等键，避免重复计费 |
| `Services/Orchestration/ImagePreviewOrchestrationNodeExecutor.cs` | 图像预览节点的执行器 | `ImagePreviewOrchestrationNodeExecutor` | `Services/Orchestration/ImageGenerateOrchestrationNodeExecutor.cs` | 只引用上游 Artifact，不复写图片字节 |
| `Services/Orchestration/SubAgentOrchestrationNodeExecutor.cs` | 子代理节点的只读执行器 | `SubAgentOrchestrationNodeExecutor` | `Services/SubAgentInvocationService.cs` | 角色与模板冻结后不得改写 |
| `Services/PersistentCompositionVersionRegistry.cs` | Composition 版本的持久化与恢复结果 | `ICompositionVersionRegistry` | `Services/CompositionRecoveryService.cs` | 恢复失败必须可被调用方观察 |
| `Services/Plugins/PluginDiagnosticsSink.cs` | 插件基础设施诊断证据的写入 | `PluginDiagnosticsSink` | `Services/Plugins/PluginManifestCatalog.cs` | — |
| `Services/Plugins/HostToolContributions.cs` · `Services/Plugins/ToolPluginLifecycle.cs` | 产品工具内核、声明包服务绑定与作用域加载/卸载 | `HostToolContributions` | `Tools/Platform/PuddingToolServiceCollectionExtensions.cs` | 声明包首次枚举即自动挂载；显式卸载钉住不再自动挂回 |
| `Services/Plugins/PluginManifestCatalog.cs` | 数据根下旧 v1 描述符的元数据目录 | `PluginManifestCatalog` | `Controllers/PluginCatalogController.cs` | 不实现 ToolSource；重新打包为 v2 才可执行 |
| `Services/Plugins/ExecutablePluginService.cs` · `ExecutablePluginToolSource.cs` | 叶子插件组件、当前调用 Agent API 租约与平台工具合同适配 | `IContextualPuddingToolSource` | `Tools/Platform/PuddingToolRegistry.cs` | Core 不加载 DLL；配置能力只绑定持久执行 Agent；通过端口获取租约，不引用平台实现 |
| `Services/Plugins/ExecutablePluginHook.cs` | 通过既有 Hook 链追加插件建议 | `IAgentLoopHook` | `AgentExecutionService.cs` | 保留原始 Success/Output/Error/ExitCode |
| `Tools/BuiltIns/Plugins/PluginTools.cs` | Agent 可调用的目录/导入/加载/卸载/诊断工具 | `PluginLoadTool` | `Services/Plugins/ExecutablePluginService.cs` | 复用防火墙，返回 Active/Unloaded 才报告成功 |
| `Services/Plugins/PluginPackageInstaller.cs` | 插件 ZIP 包的安全安装 | `PluginPackageInstaller` | `Services/Plugins/PluginManifestCatalog.cs` | 安装前校验路径与包结构 |
| `Services/PreCompactionFlushService.cs` | 压缩前的会话冲洗 | `IPreCompactionFlushService` | `Services/ContextCompactionService.cs` | — |
| `Services/ProviderRateLimiter.cs` | 按 Provider 与模型名的并发限流 | `ProviderRateLimiter` | `Services/DirectLlmClient.cs` | — |
| `Services/RuntimeAgentDispatcher.cs` | 运行时 Agent 的派发 | `IRuntimeAgentDispatcher` | `Services/AgentInvocationDispatchFactory.cs` | — |
| `Services/RuntimeSelfRegistrationService.cs` | 节点向 Controller 的自注册与续约 | `RuntimeSelfRegistrationService` | `Controllers/RuntimeExecuteController.cs` | — |
| `Services/SandboxExecutor.cs` | 沙箱执行的二级门控入口 | `SandboxExecutor` | `Services/AgentFirewall.cs` | — |
| `Services/Search/SearchAttemptLedger.cs` | 搜索尝试的失败账本与短路判定 | `SearchAttemptOutcome` | `Tools/BuiltIns/Search/SearchGrepTool.cs` | — |
| `Services/SessionArchiver.cs` | 会话原始记录到 Markdown 的导出 | `SessionArchiver` | `Services/SessionSummaryStore.cs` | — |
| `Services/SessionChunkBackfillService.cs` | 会话块向量的存量回填作业 | `SessionChunkBackfillService`、`SessionChunkBackfillCheckpoint` | `Services/SessionChunkIndexer.cs` | 每批成功后才原子推进；批内失败/取消重扫（幂等）；checkpoint 写失败不阻断；不重扫已完成区间 |
| `Services/SessionChunkIndexer.cs` | 会话块切分与向量写入 | `ISessionChunkIndexer` | `Services/OpenAiEmbeddingService.cs` | 不回查到哈希时按源文本现算兜底 |
| `Services/SessionExecutionGate.cs` | 会话状态的进程内单写者门控 | `SessionExecutionGate` | `Services/AgentSessionManager.cs` | — |
| `Services/SessionSummaryStore.cs` | 会话压缩摘要的持久化 | `SessionSummaryStore` | `Services/AgentMemorySummaryContextBuilder.cs` | — |
| `Services/Skills/AgentSkillEvolutionStore.cs` | 技能演进记录的存储 | `AgentSkillEvolutionStore` | `Services/Skills/AgentSkillFileService.cs` | — |
| `Services/Skills/AgentSkillFileService.cs` | Agent 私有技能文件的读写 | `AgentSkillFileService` | `Tools/BuiltIns/Skills/AgentSkillTool.cs` | 读取缺失索引时无副作用，只有显式写操作才建目录 |
| `Services/Skills/ConversationSkillEvolutionTrajectorySource.cs` | 对话侧技能演进轨迹源 | `ConversationSkillEvolutionTrajectorySource` | `Services/Improvement/Rsi/RsiTrajectorySource.cs` | — |
| `Services/Skills/SkillEnforcerService.cs` | 关键词命中技能正文的注入 | `SkillEnforcerService` | `Services/Skills/AgentSkillFileService.cs` | 遥测为旁路且 fail-open，不改匹配判定 |
| `Services/Skills/Telemetry/ISkillUsageTelemetrySink.cs` | 技能使用遥测的落点契约 | `ISkillUsageTelemetrySink` | `Services/Skills/Telemetry/JsonlSkillUsageTelemetrySink.cs` | — |
| `Services/Skills/Telemetry/JsonlSkillUsageTelemetrySink.cs` | 遥测记录按 UTC 分片的 JSONL 落盘 | `JsonlSkillUsageTelemetrySink` | `Services/Skills/Telemetry/SkillUsageRecord.cs` | 任何 IO 或序列化异常只记警告，绝不外抛 |
| `Services/Skills/Telemetry/SkillUsageRecord.cs` | 技能使用遥测的终态模型 | `SkillUsageOutcome` | `Services/Skills/Telemetry/ISkillUsageTelemetrySink.cs` | — |
| `Services/SqliteCompositionStore.cs` | Composition 快照的 SQLite 存储 | `ICompositionStore` | `Services/CompositionSnapshot.cs` | 追加写且版本严格递增，乱序即抛错 |
| `Services/SseEventForwarder.cs` | 流式事件到 SSE 帧的转发 | `SseEventForwarder` | `Controllers/RuntimeExecuteController.cs` | — |
| `Services/StreamingEventBus.cs` | 基于通道的流式事件总线 | `IStreamingEventBus` | `Services/SseEventForwarder.cs` | — |
| `Services/StreamWatchdog.cs` | 流式响应卡死的滑动窗口检测 | `StreamWatchdog` | `Services/AgentExecution/AgentExecutionService.Streaming.cs` | — |
| `Services/SubAgentInvocationService.cs` | 子代理调用的门面 | `ISubAgentInvocationService` | `Services/AgentLoop/SubAgentBudgetLifecycle.cs` | 批量预算等分不可行时整批拒绝 |
| `Services/SubAgents/MemoryExplorerSubAgent.cs` | 检索不足时的深入记忆探索 | `MemoryExplorerSubAgent` | `Services/SubconsciousRecallPipeline.cs` | — |
| `Services/SubconsciousPlanGenerationService.cs` | 后台维护任务的生成与校验 | `SubconsciousPlanGenerationService` | `Services/MemoryMaintenancePlanWriteCommandMapper.cs` | 只生成与校验，不执行 |
| `Services/SubconsciousRecallPipeline.cs` | 潜意识召回管道 | `SubconsciousRecallPipeline` | `Services/CompactionCoverageFilter.cs` | 已覆盖片段与同源哈希片段不得重复注入 |
| `Services/SubconsciousTextProcessingService.cs` | 日摘要与滚动摘要的文本处理门面 | `SubconsciousTextProcessingService` | `Services/MemoryLlmInvocationClient.cs` | — |
| `Services/SystemPromptBuilder.cs` | 分层系统提示的拼装 | `SystemPromptBuilder` | `Services/ContextPipeline.cs` | — |
| `Services/TaskPlanning/TaskDelegationPolicy.cs` | 任务委派的准入策略 | `ITaskDelegationPolicy` | `Tools/BuiltIns/Agents/SubAgentTool.cs` | — |
| `Services/TaskPlanning/TaskPlannerContextBuilder.cs` | 任务规划上下文层的构造 | `TaskPlannerContextBuilder` | `Services/ContextPipelineOrchestrator.cs` | — |
| `Services/TaskTools/GoalLifecycleTools.cs` | Goal 生命周期工具的结果映射 | `GoalLifecycleTools` | `Services/TaskTools/GoalResumeTool.cs` | — |
| `Services/TaskTools/GoalResumeTool.cs` | `goal_resume`：自主恢复暂停或阻塞的目标 | `GoalResumeTool` | `Tools/BuiltIns/Agents/GoalReadTool.cs` | 只允许 paused 或 blocked 转活跃 |
| `Services/TaskTools/ManageTasksTool.cs` | `manage_tasks`：跨 Agent 的看板管理 | `ManageTasksTool` | `Services/TaskTools/TaskToolModels.cs` | 依赖非法即 fail-closed 并给错误码 |
| `Services/TaskTools/TaskClaimTool.cs` | `task_claim`：认领分配给我的任务 | `TaskClaimTool` | `Services/TaskTools/TaskToolModels.cs` | 活动上下文缺失时按归属安全重建 |
| `Services/TaskTools/TaskGetTool.cs` | `task_get`：单任务的完整详情 | `TaskGetTool` | `Services/TaskTools/TaskToolModels.cs` | — |
| `Services/TaskTools/TaskGoalStartTool.cs` | `task_goal_start`：单卡进入 Goal 模式 | `TaskGoalStartTool` | `Services/GoalMode/GoalModeService.cs` | — |
| `Services/TaskTools/TaskListTool.cs` | `task_list`：按范围列出任务 | `TaskListTool` | `Services/TaskTools/TaskToolModels.cs` | — |
| `Services/TaskTools/TaskToolModels.cs` | 任务工具的共享参数模型与守卫 | `TaskToolGuard` | `Services/TaskTools/TaskUpdateTool.cs` | 上下文重建失败只附加非泄露诊断 |
| `Services/TaskTools/TaskUpdateTool.cs` | `task_update`：提交状态迁移与处置 | `TaskUpdateTool` | `Services/TaskTools/TaskToolModels.cs` | 状态与处置合法性一律由服务端状态机裁决 |
| `Services/TerminalProcessManager.cs` | OS 级进程的完整生命周期管理 | `ITerminalProcessManager` | `Tools/BuiltIns/Terminal/TerminalTools.cs` | 正常完成在输出排空后公布；状态与输出同锁取快照；引擎由 `HostShellResolver` 决定，Windows 默认 pwsh 7，可用 `shell` 参数覆盖 |
| `Services/TerminalSecurity.cs` | 终端命令的白名单与危险模式拦截 | `ITerminalCommandPolicy` | `Tools/BuiltIns/Shell/HostShellTool.cs` | — |
| `Services/TimeClusterAnalyzer.cs` | 会话间隔的时间聚类分析 | `TimeClusterAnalyzer` | `Services/ContextPipeline.cs` | — |
| `Services/TodoTools/TodoCheckTool.cs` | `todo_check`：勾选单项待办状态 | `TodoCheckTool` | `Services/TodoTools/TodoToolModels.cs` | — |
| `Services/TodoTools/TodoReadTool.cs` | `todo_read`：读取某作用域的待办表 | `TodoReadTool` | `Services/TodoTools/TodoToolModels.cs` | — |
| `Services/TodoTools/TodoToolModels.cs` | 待办三工具的共享参数模型 | `TodoToolJson` | `Services/TodoTools/TodoWriteTool.cs` | — |
| `Services/TodoTools/TodoWriteTool.cs` | `todo_write`：全量替换待办表 | `TodoWriteTool` | `Services/TodoTools/TodoReadTool.cs` | — |
| `Services/Tools/ToolExposurePlanner.cs` | 与 Provider 无关的工具暴露规划（延迟加载 + 有界可见集预算） | `ToolExposurePlanner` | `Tools/Platform/PuddingToolRegistry.cs` | 每个 turn 冻结可见集（core ∪ 最近使用的非核心，默认 48 个/40 KiB）；顺序恒为 stable_append，不得改回 canonical 重排（否则每轮改写前缀）；被淘汰定义只能由 `search_tools` 重新加载 |
| `Services/Tools/ToolSummaryTier.cs` | L1 摘要级工具定义：冷门工具只发「首句 + 参数名 + 必填」 | `ToolSummaryTier.Apply`、`SummarizeDescription` | `Services/Tools/ToolExposurePlanner.cs` | 纯函数且**幂等**（重复压缩不得再变形，否则工具块字节每轮变）；必须丢掉 `RawJsonSchema`，否则等于没压缩；英文句点只在「后接空白且前词非单字母缩写」时算句末 |
| `Services/TurnExecutorAdapter.cs` | Turn 执行的门控与请求适配 | `TurnExecutorAdapter` | `Services/Messaging/AgentExecutionAdmissionCoordinator.cs` | 后台忙碌时采用有界退避与节流日志；失败诊断按公开字段白名单写入 TerminalInfo，交由 canonical Journal 持久化 |
| `Services/UserPreferenceService.cs` | 用户偏好的预取注入与写入 | `UserPreferenceService` | `Tools/BuiltIns/Memory/SavePreferenceTool.cs` | — |
| `Services/VoiceProviderFactory.cs` | 语音 Provider 的按需构造 | `IVoiceProviderFactory` | `Services/DashScopeAsrProvider.cs` | — |
| `Services/VolcengineArkImageGenerationProvider.cs` | 火山方舟的图片生成适配 | `VolcengineArkImageGenerationProvider` | `Services/Orchestration/ImageGenerateOrchestrationNodeExecutor.cs` | — |
| `Services/WarmPrefixCompaction.cs` | 完整历史/已完成执行跨度的压缩预案与检查点契约 | `WarmPrefixCompaction` | `Services/AgentExecution/AgentExecutionService.Compaction.cs` | 显式追加适配保留新尾部；按当前完整出站信封计量摘要；来源、收益、预算及持久代次 CAS |
| `Services/AgentExecution/AgentExecutionService.Compaction.cs` | Streaming/Buffered 共用的准备与提交边界 | `TryWarmPrefixCompactionAsync` | `PuddingContextPolicy/PrefixCompactionPolicy.cs` | 每次请求评估注册窗口和独立上传预算；后台冻结准备不改前缀，70% 配置阈值等待；失败阻止模型请求 |
| `Services/BackgroundCompactionCandidate.cs` | 执行内单候选、进展租约及提交闸门 | `BackgroundCompactionCandidate` | `AgentExecutionService.Compaction.cs` | 完整分段续期无进展期限；就绪后停止准备计时；前台在安全边界释放闸门并等待提交；区分外层取消、释放与无进展超时 |
| `Services/CompactionSummaryCheckpointStore.cs` | 会话级有界分段成果缓存 | `CompactionSummaryCheckpointStore` | `BoundedCompactionSummary` | 精确输入与会话/路由隔离；跨执行复用完整摘要，不复用 usage；条数、字符量和 TTL 受限；不代替持久检查点 |
| `Services/WarmPrefixMaintenanceAdmission.cs` | 预算裁剪后的补充保护准入 | `WarmPrefixMaintenanceAdmission` | `Services/AgentExecution/AgentExecutionService.Streaming.cs`、`…Buffered.cs` | 主调度每请求评估并按 round 去重；该辅助器只控制后续预算保护分支的重复调用 |
| `Services/WarmPrefixSoftReclaimAdmission.cs` | 软维护压缩的「微小回收」准入判定 | `WarmPrefixSoftReclaimAdmission` | `Services/AgentExecution/AgentExecutionService.Compaction.cs` | 见下「关键语义」 |
| `Services/WikiPageWriteEntry.cs` | 记忆 Wiki 页面的确定性写入入口 | `WikiPageWriteRequest` | `Services/MemoryWikiPageUpdateService.cs` | — |
| `Services/WorkspaceAgentsContextBuilder.cs` | 工作区 Agent 名册上下文层的构造 | `WorkspaceAgentsContextBuilder` | `Services/ContextPipelineOrchestrator.cs` | — |
| `Services/YoloSignalService.cs` | 监听工作区 yolo.signal 的后台服务 | `YoloSignalService` | `Services/AgentFirewall.cs` | 只读文件信号，不放宽任何资源边界 |

### 「约束」列·关键语义（逐字原文）

> 下列为上方表「约束」列的**逐字原文**（行序与表一致）；表内已缩为语义摘要，并以 `（见下「关键语义」）` 指回本段。

- `Services/WarmPrefixCompaction.cs`
  只接受真实缩小的结果；策略决定完整替换片段与 token/字节/包装/摘要额度。`RefreshAppendOnlyPlan` 要求整个冻结前缀不变，追加消息原样保留；`VerifyApplication` 在提交锁内重算包含真实摘要、当前信封和工具定义的出站体积。当前 User 不动，checkpoint 带 IsContextSummary，逻辑 Assistant 在网关映射为 user 背景；原生 Responses 续传载荷参与身份及回放。
  所有摘要通过 `BoundedCompactionSummary` 仅总结被替换跨度，按规划额度约束输出；生成上限与最终容量分离；截断/超额先从同一完整源重生成，仍失败则有界拆段归并；全部成功后走同一 VerifyApplication/持久提交边界（`summarySource=provider_segmented`）。仅 provider 输入拒绝或无用输出可使用已配置的 Extractive；传输失败、截断或不完整分段保持原历史。
  文本超限时摘要候选可覆盖最近八条中的完整旧轮次，当前 User、未完成批次和最新完整执行单元仍受保护；精确持久 ID 全部可用时不再按正文回退匹配。不可压缩部分已超预算则生成摘要前拒绝。

- `Services/WarmPrefixMaintenanceAdmission.cs`
  软维护每 dispatch 一次；硬保护逐轮重新评估，不被软维护封顶屏蔽；软维护调用若已走 `RequiresSynchronousProtection` 分支（即已执行同步硬保护），`RecordAttempt` 同时置硬保护标记，禁止同一 round 再发一次字节级相同的摘要请求（2026-10-17 事故：同 round 两次 1.68M token 请求、两张失败卡片）

- `Services/WarmPrefixSoftReclaimAdmission.cs`
  回收下限 = max(2000 tokens, 起始用量 5%)；仅在软维护（`RequiresSynchronousProtection=false`）且非强制准备时生效，硬保护路径与手动压缩不受影响。命中跳过时不生成摘要、不改历史，只记 `Skip trivial soft reclaim` 日志并清掉预置状态（2026-10-23 实测：181 次自动压缩中 22% 回收 ≤5k token，而压缩调用缓存命中≈1.2%，且改写历史尾部会作废整段前缀缓存）。

## 工具审批与准入实现

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Tools/Approval/ClassifierStatusTool.cs` | `classifier_status`：分类器健康面的只读探查 | `ClassifierStatusTool` | `Classification/ClassifierHealthReporter.cs` | 只读探查，不授予权限也不触发分类器调用 |
| `Tools/Approval/ClassifierToolApprovalReviewer.cs` | 分类器驱动的审批评审适配器 | `IToolApprovalReviewer` | `Classification/ToolCallClassifierPipeline.cs` | 未知结论一律 deferred，不折叠为拒绝 |
| `Tools/Approval/FakeToolApprovalReviewer.cs` | 硬化规则集的审批评审器 | `FakeToolApprovalReviewer` | `Tools/Approval/InMemoryToolApprovalService.cs` | — |
| `Tools/Approval/FileToolApprovalStores.cs` | 审批票据与规则的文件存储 | `IToolApprovalTicketStore` | `Tools/Approval/InMemoryToolApprovalTicketStore.cs` | — |
| `Tools/Approval/InMemoryToolApprovalAllowlistStore.cs` | 白名单规则的进程内存储 | `IToolApprovalAllowlistStore` | `Classification/ClassificationRuleCurator.cs` | — |
| `Tools/Approval/InMemoryToolApprovalAuditStore.cs` | 审批审计事件的进程内存储 | `IToolApprovalAuditStore` | `Operators/Adapters/OperatorAuditSinkAdapter.cs` | — |
| `Tools/Approval/InMemoryToolApprovalService.cs` | 审批判定的主实现与检查次序 | `InMemoryToolApprovalService` | `Services/AgentFirewall.cs` | 授权与审批的判定次序不可调换 |
| `Tools/Approval/InMemoryToolApprovalTicketStore.cs` | 审批票据的进程内存储 | `IToolApprovalTicketStore` | `Tools/Approval/FileToolApprovalStores.cs` | — |
| `Tools/Approval/InMemoryToolAuthorizationService.cs` | 工具授权的进程内服务 | `IToolAuthorizationService` | `Tools/Approval/InMemoryToolApprovalService.cs` | — |
| `Tools/Approval/JevToolApprovalOptions.cs` | Jev 评审的配置选项 | `JevToolApprovalOptions` | `Tools/Approval/JevToolApprovalReviewer.cs` | — |
| `Tools/Approval/JevToolApprovalReviewer.cs` | Jev 决策模型驱动的审批评审器 | `JevToolApprovalReviewer` | `Services/JevDecisionService.cs` | 危险模式命中即不调用模型；不可用一律 deferred |
| `Tools/Approval/JevToolCallClassifier.cs` | Jev 仲裁分类器 | `JevToolCallClassifier` | `Services/JevDecisionService.cs` | 解析失败即 Unknown；每次至多请求一次 |
| `Tools/Approval/ListToolApprovalsTool.cs` | `list_tool_approvals`：待审批票据查询 | `ListToolApprovalsTool` | `Tools/Approval/InMemoryToolApprovalTicketStore.cs` | — |
| `Tools/Approval/LlmToolApprovalReviewer.cs` | 由 LLM 出题的审批评审器 | `LlmToolApprovalReviewer` | `Tools/Approval/InMemoryToolApprovalService.cs` | 保留为可配置回退路径，不删除 |
| `Tools/Approval/RequestToolApprovalTool.cs` | `request_tool_approval`：发起一次性授权请求 | `RequestToolApprovalTool` | `Tools/Approval/InMemoryToolApprovalService.cs` | — |
| `Tools/Approval/ToolApprovalBuiltInAllowlistRules.cs` | 内置白名单规则集 | `ToolApprovalBuiltInAllowlistRules` | `Classification/ClassificationRuleCurator.cs` | — |
| `Tools/Approval/ToolApprovalClassifierOptions.cs` | 分类器降级配置 | `ToolApprovalClassifierOptions` | `Classification/ClassifierHealthReporter.cs` | 只新增键，不改既有默认 |
| `Tools/Approval/ToolApprovalCommandFirewall.cs` | 危险命令行模式的确定性拒绝 | `ToolApprovalCommandFirewall` | `Tools/Approval/JevToolApprovalReviewer.cs` | — |
| `Tools/Approval/ToolApprovalPortalService.cs` | 分类门户：分类与规则管理 | `ToolApprovalPortalService` | `Classification/ClassificationRuleCurator.cs` | 人工规则绝不冒充分类器终局 |
| `Tools/Approval/ToolApprovalPromptBuilder.cs` | 审批出题单的构造 | `ToolApprovalPromptBuilder` | `Tools/Approval/LlmToolApprovalReviewer.cs` | — |
| `Tools/Approval/ToolApprovalReviewParser.cs` | 评审答复的解析 | `ToolApprovalReviewParser` | `Tools/Approval/LlmToolApprovalReviewer.cs` | — |
| `Tools/Approval/ToolDefinitionHash.cs` | 工具定义的 canonical 哈希 | `ToolDefinitionHash` | `Tools/Platform/PuddingToolRegistry.cs` | — |
| `Tools/Approval/WorkspaceAuditAgentProvider.cs` | 工作区审计 Agent 的运行时侧适配 | `IWorkspaceAuditAgentProvider` | `Services/AgentFirewall.cs` | — |
| `Tools/Legacy/AgentSkillPackageRegistry.cs` | 运行时技能包注册表 | `AgentSkillPackageRegistry` | `Tools/Legacy/SkillRuntime.cs` | — |
| `Tools/Legacy/IAgentSkill.cs` | 运行时侧 Agent 技能接口 | `IAgentSkill` | `Tools/Legacy/SkillRuntime.cs` | — |
| `Tools/Legacy/SkillPackageDownloadService.cs` | 技能包下载与解压 | `SkillPackageDownloadService` | `Tools/Legacy/AgentSkillPackageRegistry.cs` | — |
| `Tools/Legacy/SkillRuntime.cs` | 可供 Agent 调用的技能套件管理 | `SkillRuntime` | `Tools/BuiltIns/Skills/AgentSkillTool.cs` | — |

## 内置工具（Tools/BuiltIns）

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Tools/BuiltIns/Agents/AgentSleepTool.cs` | `sleep`：Agent 自适应心跳间隔设置 | `AgentSleepTool` | `Services/AgentWakeQueue.cs` | 空闲间隔被夹取在合法区间内 |
| `Tools/BuiltIns/Agents/AgentStatusTool.cs` | `agent_status`：工作区 Agent 状态的只读查询 | `AgentStatusTool` | `Services/Messaging/DefaultAgentExecutionAvailabilityProvider.cs` | 投影缺失或过期一律报 unknown |
| `Tools/BuiltIns/Agents/AgentTestTool.cs` | `test_tool`：工具试跑入口 | `AgentTestTool` | `Tools/Platform/ToolInvocationService.cs` | — |
| `Tools/BuiltIns/Agents/GoalReadTool.cs` | `goal_read`：读取调用方私有的目标文件 | `GoalReadTool` | `Services/GoalMode/GoalModeService.cs` | — |
| `Tools/BuiltIns/Agents/GoalUpdateTool.cs` | `goal_update`：追加或整体覆盖目标文件 | `GoalUpdateTool` | `Tools/BuiltIns/Agents/GoalReadTool.cs` | — |
| `Tools/BuiltIns/Agents/PoolListingFormatter.cs` · `Services/ToolTimeRendering.cs` | 池/工具时间渲染 | `PoolListingFormatter`、`FormatEditTime`、`RenderTaskCount` | `SubAgentTool.cs`、`QuerySubAgentsTool.cs` | SubSessionId 全量；本地+日期（`HH:mm:ss` 丢日、UTC≠本地）；`default`→`-`；`InvariantCulture` 避佛历；派发带「次」（裸数字≠任务数） |
| `Tools/BuiltIns/Agents/QuerySubAgentsTool.cs` | `query_sub_agents`：查询子代理状态 | `QuerySubAgentsTool` | `Services/ToolTimeRendering.cs` | list/status 的时间走 `ToolTimeRendering`：`HH:mm:ss` 会同时丢日期与把 UTC 当本地（同一 run 与池 list 差 8 小时） |
| `Tools/BuiltIns/Agents/SubAgentTool.cs` | `spawn_sub_agent` 派生；logs 限本 agent 归档；bulk 可预演 | `SubAgentTool`、`SubAgentToolArgs.DryRun` | `Services/SubAgentInvocationService.cs` | 写全 provider/modelId；交付物外置；管理动作先于 task；不消费正文；带 `PoolOwnerScope`；五类失败分渲染、未就绪≠空池；模板继承显式优先；cleanup 复核归档非投影；dry_run 两模式措辞不混 |
| `Tools/BuiltIns/CodeIntelligence/CodeOutlineTool.cs` | `code_outline`：文件顶层结构的树形输出 | `CodeOutlineTool` | `Tools/BuiltIns/CodeIntelligence/OutlineSyntaxVisitor.cs` | — |
| `Tools/BuiltIns/CodeIntelligence/CodeProjectManagementTools.cs` | 代码索引项目的注册与查询工具 | `CodeProjectAddTool` | `Services/Tools/ToolExposurePlanner.cs` | — |
| `Tools/BuiltIns/CodeIntelligence/CodeQueryTools.cs` | 符号检索与调用关系查询工具集 | `CodeQueryToolHelper` / `ReadIndexFreshness` | `Tools/BuiltIns/CodeIntelligence/CodeSummaryTool.cs` | 新鲜度只有一处口径：四工具共用 `ReadIndexFreshness`；`status` 是注册记录，运行时真相看 `index_freshness.state` |
| `Tools/BuiltIns/CodeIntelligence/CodeSummaryTool.cs` | `code_summary`：文件用途摘要的快速抽取 | `CodeSummaryTool` | `Tools/BuiltIns/CodeIntelligence/CodeQueryTools.cs` | — |
| `Tools/BuiltIns/CodeIntelligence/OutlineNode.cs` | 大纲节点的模型 | `OutlineNode` | `Tools/BuiltIns/CodeIntelligence/OutlineSyntaxVisitor.cs` | — |
| `Tools/BuiltIns/CodeIntelligence/OutlineSyntaxVisitor.cs` | Roslyn 语法树的顶层结构遍历 | `OutlineSyntaxVisitor` | `Tools/BuiltIns/CodeIntelligence/OutlineNode.cs` | — |
| `Tools/BuiltIns/CodeIntelligence/ProjectMapTool.cs` | `project_map`：项目模块概览 | `ProjectMapTool` | `Tools/BuiltIns/CodeIntelligence/CodeSummaryTool.cs` | — |
| `Tools/BuiltIns/Context/SessionCompactTool.cs` | `compact_session`：会话上下文的手动压缩 | `SessionCompactTool` | `Services/ContextCompactionService.cs` | 当前轮围栏守卫优先于手动压缩 |
| `Tools/BuiltIns/Context/ContextHandoffTool.cs` | `context_handoff`：工作模型 save/read 交接摘要 | `ContextHandoffTool` | `PuddingContextHandoff/HandoffStore.cs` | 6000 字节正文；宿主作用域和 Turn ID；save 仅回定位；原文/后续用户纠正优先 |
| `Tools/BuiltIns/Diagnostics/AgentDiagnosticsTool.cs` | `agent_diagnostics`：Agent 自我诊断（含 runtime_identity 运行身份核实） | `AgentDiagnosticsTool` | `Services/Diagnostics/RuntimeDiagnosisEngine.cs` | 数据源不可用时显式报出，不当作无问题；运行身份只报磁盘事实，读不到时报 error 不编造；diagnose 必须带上工具装配失败清单；诊断键名必须匹配取值口径（窗口内≠可用/库内） |
| `Tools/BuiltIns/Documents/ReadOfficeDocumentTool.cs` | `read_office_document`：办公文档读取 | `ReadOfficeDocumentTool` | `Tools/BuiltIns/Files/FileChunkService.cs` | — |
| `Tools/BuiltIns/Events/EventSubscriptionTool.cs` | `event_subscribe`：事件类型的订阅与退订 | `EventSubscriptionTool` | `Services/Events/EventDispatcher.cs` | — |
| `Tools/BuiltIns/Files/FileChunkService.cs` | 大文件的分块与流式窗口 | `FileChunkService` | `Tools/BuiltIns/Files/FileTools.cs` | — |
| `Tools/BuiltIns/Files/FileMutationQueue.cs` | 同一文件写入的串行队列 | `FileMutationQueue` | `Tools/BuiltIns/Files/FilePatchTool.cs` | — |
| `Tools/BuiltIns/Files/FilePatchTool.cs` | `file_patch`：文本文件的增量补丁 | `FilePatchTool` | `Tools/BuiltIns/Files/FileMutationQueue.cs` | 删除须显式空替换；行尾等价匹配；new_text 未带换行即删除；容忍歧义边界拒绝写入；预览 diff 按行对齐；scope 行范围按原文计偏移；无变化时上报结构化 status=no_match（成功态，与失败严格区分） |
| `Tools/BuiltIns/Files/FileSearchTool.cs` | `file_search`：按文件名检索 | `FileSearchTool` | `Tools/BuiltIns/Search/SearchGrepTool.cs` | 无命中只在覆盖完整时输出；参数合同失败上报 contract_error（宿主可用性与目标不存在保持 null） |
| `Tools/BuiltIns/Files/FileTools.cs` | 文件读写与目录列举工具集 | `HostFileToolPaths` | `Tools/BuiltIns/Files/FilePatchTool.cs` | AgentExecutionService 冻结工作目录（文件/Shell/插件共用）；夹取/越界不静默：max_entries→MaxEntriesNotice、分页→[PAGING]（limit 可单选窗），两路共用判据；META size 带单位且口径一致；MaxChars 先定窗再截顶；续读位只按实际交付算 |
| `Tools/BuiltIns/Files/MissingPathDiagnostics.cs` | 文件/目录未命中的诊断语补强 | `MissingPathDiagnostics` | `Tools/BuiltIns/Files/FileTools.cs` | 只补充已发生的事实（解析后的绝对路径、最深已存在祖先、缺失层数）；不猜意图、不做相似度联想；构造异常时原样返回原消息，不得把未命中升级为异常 |
| `Tools/BuiltIns/Finance/BiyingFinanceTools.cs` | `biying_market` / `biying_financial`：行情与财报，含网关单例 | `BiyingFinanceRuntime` / `BiyingMarketQueryTool` | `../PuddingFinance/Biying/BiyingClient.cs` | 单例持有配额与缓存，调用时新建会静默重置；配置缺失只在调用时报错 |
| `Tools/BuiltIns/Finance/BiyingRawHostTool.cs` | `biying_raw`：任意注册表端点直通，覆盖前四个工具之外的约 170 个 | `BiyingRawQueryTool` | `../PuddingFinance/Biying/BiyingRawTools.cs` | 端点白名单即 SSRF 边界；查询键校验统一在组件层实现，工具层不重复；默认只回 3 行 |
| `Tools/BuiltIns/Finance/BiyingSectorFlowHostTools.cs` | `biying_sector` / `biying_flow`：板块概念与资金流向 | `BiyingSectorQueryTool` / `BiyingFlowQueryTool` | `Tools/BuiltIns/Finance/BiyingFinanceTools.cs` | 共用同一单例；`stockList` 缺 keyword 在发请求前拒绝 |
| `Tools/BuiltIns/Git/GitAddTool.cs` | `git_add`：暂存指定文件 | `GitAddTool` | `Tools/BuiltIns/Git/GitConstants.cs` | — |
| `Tools/BuiltIns/Git/GitBlameTool.cs` | `git_blame`：逐行归属查询 | `GitBlameTool` | `Tools/BuiltIns/Git/GitConstants.cs` | — |
| `Tools/BuiltIns/Git/GitBranchCreateTool.cs` | `git_branch_create`：创建分支 | `GitBranchCreateTool` | `Tools/BuiltIns/Git/GitBranchSwitchTool.cs` | — |
| `Tools/BuiltIns/Git/GitBranchListTool.cs` | `git_branch_list`：列出分支与工作树 | `GitBranchListTool` | `Tools/BuiltIns/Git/GitConstants.cs` | — |
| `Tools/BuiltIns/Git/GitBranchSwitchTool.cs` | `git_branch_switch`：切换分支 | `GitBranchSwitchTool` | `Tools/BuiltIns/Git/GitCheckoutTool.cs` | — |
| `Tools/BuiltIns/Git/GitCheckoutTool.cs` | `git_checkout`：检出文件或提交 | `GitCheckoutTool` | `Tools/BuiltIns/Git/GitResetTool.cs` | — |
| `Tools/BuiltIns/Git/GitCloneTool.cs` | `git_clone`：克隆仓库 | `GitCloneTool` | `Tools/BuiltIns/Git/GitInitTool.cs` | — |
| `Tools/BuiltIns/Git/GitCommitTool.cs` | `git_commit`：提交暂存内容 | `GitCommitTool` | `Tools/BuiltIns/Git/GitAddTool.cs` | files 参数同时接受字符串与字符串数组 |
| `Tools/BuiltIns/Git/GitConstants.cs` | Git 工具的共享常量 | `GitConstants` | `Tools/BuiltIns/Git/GitStatusTool.cs` | — |
| `Tools/BuiltIns/Git/GitDiffTool.cs` | `git_diff`：差异输出 | `GitDiffTool` | `Tools/BuiltIns/Git/GitStatusTool.cs` | — |
| `Tools/BuiltIns/Git/GitFetchTool.cs` | `git_fetch`：抓取远端更新 | `GitFetchTool` | `Tools/BuiltIns/Git/GitPullTool.cs` | — |
| `Tools/BuiltIns/Git/GitInitTool.cs` | `git_init`：初始化仓库 | `GitInitTool` | `Tools/BuiltIns/Git/GitCloneTool.cs` | — |
| `Tools/BuiltIns/Git/GitLogTool.cs` | `git_log`：提交历史查询 | `GitLogTool` | `Tools/BuiltIns/Git/GitBlameTool.cs` | `file_path` 必走 `NormalizeFilterPath`；`branch` 不存在即失败、不回落；回执 `branch` 报实际查询分支（非 HEAD）；截断/夹取报 `truncated`+`notice`；游离 HEAD 报 `detached at <sha>`；上限看生效值；已给的不劝收窄 |
| `Tools/BuiltIns/Git/GitMergeTool.cs` | `git_merge`：合并分支 | `GitMergeTool` | `Tools/BuiltIns/Git/GitPullTool.cs` | — |
| `Tools/BuiltIns/Git/GitPullTool.cs` | `git_pull`：拉取并合并 | `GitPullTool` | `Tools/BuiltIns/Git/GitFetchTool.cs` | 游离 HEAD 未指定 branch 时失败关闭 |
| `Tools/BuiltIns/Git/GitPushTool.cs` | `git_push`：推送本地提交 | `GitPushTool` | `Tools/BuiltIns/Git/GitRemoteTool.cs` | 游离 HEAD 未指定 branch 时失败关闭 |
| `Tools/BuiltIns/Git/GitRemoteTool.cs` | `git_remote`：远端配置的查看与设置 | `GitRemoteTool` | `Tools/BuiltIns/Git/GitCloneTool.cs` | — |
| `Tools/BuiltIns/Git/GitResetTool.cs` | `git_reset`：重置暂存区或提交 | `GitResetTool` | `Tools/BuiltIns/Git/GitCheckoutTool.cs` | — |
| `Tools/BuiltIns/Git/GitStashTool.cs` | `git_stash`：工作区暂存与恢复 | `GitStashTool` | `Tools/BuiltIns/Git/GitStatusTool.cs` | — |
| `Tools/BuiltIns/Git/GitStatusTool.cs` | `git_status`：工作区状态查询 | `GitStatusTool` | `Tools/BuiltIns/Git/GitDiffTool.cs` | 默认不枚举忽略文件；显式 include_ignored 可诊断忽略规则；游离 HEAD 报 `detached at <sha>` |
| `Tools/BuiltIns/Git/GitTagTool.cs` | `git_tag`：标签管理 | `GitTagTool` | `Tools/BuiltIns/Git/GitLogTool.cs` | — |
| `Tools/BuiltIns/Http/FlurlWebClient.cs` | 基于 Flurl 的 HTTP 传输实现 | `IWebClient` | `Tools/BuiltIns/Http/HttpFetchContracts.cs` | — |
| `Tools/BuiltIns/Http/HttpFetchContentFormatter.cs` | 抓取结果到可读文本的格式化 | `IHttpFetchContentFormatter` | `PuddingHtml`（叶子组件：正文抽取 + Markdown 转换） | — |
| `Tools/BuiltIns/Http/HttpFetchContracts.cs` | HTTP 抓取的端口与数据契约 | `IWebClient` | `Tools/BuiltIns/Http/HttpFetchSkill.cs` | — |
| `Tools/BuiltIns/Http/HttpFetchSkill.cs` | `http_fetch`：发起 HTTP 请求并返回正文 | `HttpFetchSkill` | `Tools/BuiltIns/Http/HttpFetchContentFormatter.cs` | — |
| `Tools/BuiltIns/Llm/ListLlmProvidersTool.cs` | `list_llm_providers`：资源池路由表查询 | `ListLlmProvidersTool` | `Services/LlmProfileResolver.cs` | 严禁输出 apiKey 与 baseUrl |
| `Tools/BuiltIns/Management/AgentStateTool.cs` | `agent_state`：Agent 私有状态的读写 | `AgentStateTool` | `Services/AgentSessionManager.cs` | — |
| `Tools/BuiltIns/Management/BootstrapRebootTool.cs` | `bootstrap_reboot`：Guardian 编译/重启控制 | `BootstrapRebootTool` | `Services/RuntimeSelfRegistrationService.cs` | core/desktop 目标、build/restart/rollback/start/stop 动作、请求 ID；202 接单后查询 Guardian 的健康/回滚结果 |
| `Tools/BuiltIns/Management/LlmResourcePoolTool.cs` | `llm_resource_pool`：服务商与模型清单 | `LlmResourcePoolTool` | `Tools/BuiltIns/Llm/ListLlmProvidersTool.cs` | — |
| `Tools/BuiltIns/Management/SubconsciousTriggerTool.cs` | `subconscious_trigger`：手动触发潜意识管道 | `SubconsciousTriggerTool` | `Services/Background/SubconsciousWorkerService.cs` | — |
| `Tools/BuiltIns/Memory/GrepMemoryTool.cs` | `grep_memory`：记忆全文与混合检索 | `GrepMemoryTool` | `Tools/BuiltIns/Memory/MemoryLibraryTool.cs` | — |
| `Tools/BuiltIns/Memory/Handlers/BookHandler.cs` | 记忆 Book 的创建与列举删除 | `BookHandler` | `Tools/BuiltIns/Memory/ManageMemoryTool.cs` | — |
| `Tools/BuiltIns/Memory/Handlers/ChapterHandler.cs` | 记忆 Chapter 的增删改查 | `ChapterHandler` | `Tools/BuiltIns/Memory/ManageMemoryTool.cs` | — |
| `Tools/BuiltIns/Memory/Handlers/DedupHandler.cs` | Book 去重与章节合并 | `DedupHandler` | `Tools/BuiltIns/Memory/Handlers/BookHandler.cs` | — |
| `Tools/BuiltIns/Memory/Handlers/GraphHandler.cs` | 知识图谱关联的增列查 | `GraphHandler` | `Tools/BuiltIns/Memory/ManageMemoryTool.cs` | — |
| `Tools/BuiltIns/Memory/Handlers/ReferenceHandler.cs` | 引用指针的增列 | `ReferenceHandler` | `Tools/BuiltIns/Memory/ManageMemoryTool.cs` | — |
| `Tools/BuiltIns/Memory/ManageMemoryTool.cs` | `manage_memory`：记忆操作的 action 分发 | `ManageMemoryTool` | `Tools/BuiltIns/Memory/Handlers/BookHandler.cs` | 只做分发，逻辑在 Handler |
| `Tools/BuiltIns/Memory/MemoryLibraryTool.cs` | `search_memory`：记忆库检索 | `MemoryLibraryTool` | `Tools/BuiltIns/Memory/GrepMemoryTool.cs` | — |
| `Tools/BuiltIns/Memory/MemoryToolArgs.cs` | 记忆工具的参数模型 | `SaveMemoryArgs` | `Tools/BuiltIns/Memory/ManageMemoryTool.cs` | — |
| `Tools/BuiltIns/Memory/MemoryToolHelper.cs` | 记忆工具的共享辅助 | `MemoryToolHelper` | `Tools/BuiltIns/Memory/MemoryLibraryTool.cs` | — |
| `Tools/BuiltIns/Memory/MemoryTools.cs` | 记忆工具的聚合注册 | `MemoryTools` | `Tools/BuiltIns/Memory/MemoryLibraryTool.cs` | — |
| `Tools/BuiltIns/Memory/MemoryToolsHelpers.cs` | 记忆工具辅助类型的归集 | `MemoryToolsHelpers` | `Tools/BuiltIns/Memory/MemoryTools.cs` | — |
| `Tools/BuiltIns/Memory/SaveMemoryTool.cs` | `save_memory`：主动写入事实与摘要 | `SaveMemoryTool` | `Services/MemoryQualityFilter.cs` | — |
| `Tools/BuiltIns/Memory/SavePreferenceTool.cs` | `save_preference`：用户偏好的写入 | `SavePreferenceTool` | `Services/UserPreferenceService.cs` | — |
| `Tools/BuiltIns/Messaging/ListFeishuRecipientsTool.cs` | `list_feishu_recipients`：绑定渠道白名单收件人 | `ListFeishuRecipientsTool` | `../PuddingCore/Platform/FeishuRecipientContracts.cs` | 不暴露凭据；子代理使用配置 Agent 身份 |
| `Tools/BuiltIns/Messaging/ListAgentsTool.cs` | `list_agents`：消息可达 Agent 名册 | `ListAgentsTool` | `Services/Messaging/MessageDeliveryDispatcher.cs` | — |
| `Tools/BuiltIns/Messaging/ReceiveMessagesTool.cs` | `receive_messages`：拉取收件箱 | `ReceiveMessagesTool` | `Services/Messaging/MessageDeliveryDispatcher.cs` | — |
| `Tools/BuiltIns/Messaging/SendMessageTool.cs` | `send_message`：向其他 Agent 或用户发消息 | `SendMessageTool` | `Services/Messaging/MessageDeliveryDispatcher.cs` | Agent 默认只通知；飞书显式 ID 优先；唯一白名单默认，多候选拒绝猜测 |
| `Tools/BuiltIns/Search/AnySearchSearchTool.cs` | `anysearch_search`：通用网页搜索 | `AnySearchSearchTool` | `Tools/BuiltIns/Search/DoubaoSearchTool.cs` | — |
| `Tools/BuiltIns/Search/DoubaoSearchTool.cs` | `doubao_search`：豆包搜索 | `DoubaoSearchTool` | `Tools/BuiltIns/Search/AnySearchSearchTool.cs` | — |
| `Tools/BuiltIns/Search/DeepSeekFetchTool.cs` | `deepseek_fetch`：DeepSeek 官方单页抓取（Markdown 正文） | `DeepSeekFetchTool` | `../PuddingDeepSeekWeb/IDeepSeekWebService.cs` | 低风险只读网络工具（AutoAllowed 免授权）；url ≤8192/绝对 http(s)/无 userinfo；输出 ≤60k 有界截断 |
| `Tools/BuiltIns/Search/DeepSeekSearchTool.cs` | `deepseek_search`：DeepSeek 官方网页搜索 | `DeepSeekSearchTool` | `Tools/BuiltIns/Search/DeepSeekFetchTool.cs` | 低风险只读网络工具（AutoAllowed 免授权）；count 夹取 1–50；摘要级结果需再用 fetch 核实原文 |
| `Tools/BuiltIns/Search/GitHubSearchTool.cs` | `github_search`：GitHub 仓库与代码检索 | `GitHubSearchTool` | `Tools/BuiltIns/Search/AnySearchSearchTool.cs` | — |
| `Tools/BuiltIns/Search/SearchGrepTool.cs` | `search_grep`：工作区文本检索 | `SearchGrepTool` | `Services/Search/SearchAttemptLedger.cs` | 索引只产候选，匹配以磁盘当前内容为准；未建索引报 `dependency_wait`、引擎故障报 `contract_error`；新鲜度不可核实时不把 0 命中当作不存在的证据（见下「关键语义」） |
| `Tools/BuiltIns/Search/SearchToolsTool.cs` | `search_tools`：工具目录检索与加载 | `SearchToolsTool` | `Services/Tools/ToolExposurePlanner.cs` | 只返回权限过滤后的条目 |
| `Tools/BuiltIns/Search/ZhihuGlobalSearchTool.cs` | `zhihu_global_search`：全网检索 | `ZhihuGlobalSearchTool` | `Tools/BuiltIns/Search/ZhihuSearchShared.cs` | — |
| `Tools/BuiltIns/Search/ZhihuSearchShared.cs` | 知乎检索的共享配置与渲染 | `ZhihuSearchShared` | `Tools/BuiltIns/Search/ZhihuSearchTool.cs` | — |
| `Tools/BuiltIns/Search/ZhihuSearchTool.cs` | `zhihu_search`：知乎站内检索 | `ZhihuSearchTool` | `Tools/BuiltIns/Search/ZhihuSearchShared.cs` | — |
| `Tools/BuiltIns/Sessions/QuerySessionLogsTool.cs` | `query_session_logs`：原始转录、精确 Turn、FTS 与压缩回查 | `QuerySessionLogsTool` | `Services/CompactionEvidenceReader.cs` | 转录窗口保留筛选条件；FTS 区分 canonical/markdown/`no_corpus` 覆盖；归档原文需 diagnostic=true |
| `Tools/BuiltIns/Sessions/QuerySessionsTool.cs` | `query_sessions`：会话消息转录查询 | `QuerySessionsTool` | `Tools/BuiltIns/Sessions/QuerySessionLogsTool.cs` | — |
| `Tools/BuiltIns/Shell/HostShellExecutor.cs` | 宿主命令的直执行与输出收集 | `HostShellExecutor` | `Services/TerminalSecurity.cs` | CMD 保留原始引号；PowerShell 拒绝 cd /d 前缀；解析链与 argv 传递委托 `HostShellResolver`；结果含 `Shell` 与 `Executable` |
| `Tools/BuiltIns/Shell/HostShellResolver.cs` | shell 解析与启动参数的唯一真源 | `HostShellResolver` | `Services/TerminalProcessManager.cs` | Windows pwsh7>ps5>cmd 且恒优先 pwsh；cmd 走 `Arguments` 原样传递，其余走 `ArgumentList`；未知 shell fail-closed |
| `Tools/BuiltIns/Shell/HostShellTool.cs` | `shell`：短命令的宿主执行 | `HostShellTool` | `Tools/BuiltIns/Shell/HostShellExecutor.cs` | — |
| `Tools/BuiltIns/Skills/AgentSkillTool.cs` | `agent_skill`：技能文件的读取与增改 | `AgentSkillTool` | `Services/Skills/AgentSkillFileService.cs` | — |
| `Tools/BuiltIns/Skills/SkillHubTool.cs` | `skill_hub`：技能市场清单与安装 | `SkillHubTool` | `Services/Skills/AgentSkillFileService.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartDeployTool.cs` | `smart_deploy`：部署角色入口 | `SmartDeployTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartDevelopTool.cs` | `smart_develop`：开发角色入口 | `SmartDevelopTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartExploreTool.cs` | `smart_explore`：探索角色入口 | `SmartExploreTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | 只读探索，不产生副作用 |
| `Tools/BuiltIns/SmartWorkflow/SmartPlanTool.cs` | `smart_plan`：方案角色入口 | `SmartPlanTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartResearchTool.cs` | `smart_research`：调研角色入口 | `SmartResearchTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartReviewTool.cs` | `smart_review`：审阅角色入口 | `SmartReviewTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartTestTool.cs` | `smart_test`：测试角色入口 | `SmartTestTool` | `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | — |
| `Tools/BuiltIns/SmartWorkflow/SmartWorkflowToolBase.cs` | 角色化工作流工具的公共基类 | `SmartWorkflowToolBase<TArgs>` | `Tools/BuiltIns/Agents/SubAgentTool.cs` | 校验失败时原样返回子代理产出并附说明 |
| `Tools/BuiltIns/Terminal/TerminalSkill.cs` | 终端命令执行的技能封装 | `TerminalSkill` | `Tools/BuiltIns/Terminal/TerminalTools.cs` | — |
| `Tools/BuiltIns/Terminal/TerminalTools.cs` | `terminal_*`：终端任务的完整工具集 | `TerminalToolJson` | `Services/TerminalProcessManager.cs` | start 默认收集 1000ms 且可传 `shell`（auto→pwsh 7）；完成无需 wait；运行中按游标阻塞等待 |

### 「约束」列·关键语义（逐字原文）

> 下列为上方表「约束」列的**逐字原文**（行序与表一致）；表内已缩为语义摘要，并以 `（见下「关键语义」）` 指回本段。

- `Tools/BuiltIns/Search/SearchGrepTool.cs`
  索引只产候选，匹配以磁盘当前内容为准；`backend=index` 未建索引报 `dependency_wait`（环境前置），引擎故障报 `contract_error`；可选注入 `IFullTextIndexFreshnessProbe`，未注册时输出逐字不变，注册后摘要追加 `indexFreshness/lastIndexed/indexAge/indexDirMtime`，且 0 命中而新鲜度不可核实时报「不是不存在的证据」

### 代码智能：outline 输入解析已抽出（2026-10-29）

- `Services/Tools/CodeOutlineTargetResolver.cs` — `code_outline` 的 `file_path` 校验、工作目录基准、
  绝对/相对路径规范化、文件存在性、小写扩展名。**纯输入解析，不读文件内容**。
  抽出动机：`workspace_open` 需要同一套路径语义，两份拷贝必然漂移。
- `Services/Tools/CodeOutlineService.cs` — `ICodeOutlineService` / `CodeOutlineService`：
  读源码、选解析路径、严重语法错误判定（有 Error 诊断且可解析节点 < 5）、截断（上限 30 顶层类型）。
  **返回结构化节点，不返回 JSON** —— 排版留在工具层，`workspace_open` 才能复用同一份数据。
- `Tools/BuiltIns/CodeIntelligence/CodeOutlineTool.cs` — 现在只剩两段：调 resolver + 调 service，
  再按 `Origin` 选格式化器（`AppendTree`/`ToJson` 或 `AppendOutlinerNode`/`OutlinerNodeToJson`）。
  服务在构造里 `new`，**不走构造注入**：`AddPuddingToolsFromAssembly` 会解析每个工具，
  多一个构造参数就多一个"没注册就启动失败"的坑；DI 接线留到 S5。
- **两个 OutlineNode 类型不是重复代码**：C# 侧是 `PuddingRuntime.Services.Tools.OutlineNode`，
  outliner 侧是 `PuddingCodeIntelligence.Contracts.OutlineNode`。这解释了为何有两个格式化器。
  合并类型属单独决定，未做。
- 约束：旧 `ResolveFullPath` 的注释曾声称「校验其在工作区范围内」，代码实际**没有**子树校验。
  行为未改、只改注释，并用特征测试 `AbsolutePathOutsideWorkingDirectory_IsAccepted` 钉住；
  将来真要加沙箱，会先让该测试红掉，从而暴露「这是行为变更」。
### 代码智能：summary 的文档注释提取已抽出（2026-10-29）

- `Services/Tools/CodeSummaryDocCommentReader.cs` — `internal static`，从 `CodeSummaryTool` 搬来 118 行：
  `ExtractDocCommentFast`（行扫描，廉价路径）、`ExtractDocComment`（Roslyn AST 回退）、
  `IsDeclarationNode` / `TryGetDeclarationName`（AST 路径的判定辅助）。
  搬动动机与 outline 相同：`ICodeSummaryService` 要复用同一份「怎么找 `///` 注释」的语义，
  两处各写一份会在空行 / attribute / 嵌套类型这些边界上漂移。
- `CodeSummaryTool` 现在只有两个调用点引用它（`CodeSummaryDocCommentReader.ExtractDocCommentFast` /
  `.ExtractDocComment`），其余逻辑（摘要文本 `BuildSummaryText`、JSON 投影）仍在工具内。
- **这段搬动起初没有测试覆盖（2026-10-29 08:15 已补，见 `CodeSummaryToolCharacterizationTests.ExistingFileWithXmlDocComment_EmitsDocumentationField`）**：4 条 `code_summary` 特征测试里符号文件并不存在，
  `docComment` 走 null 分支。因此这段搬动的安全性只靠「代码原样搬运 + 调用点唯一 + 4 条测试保持绿」，
  而不是靠新断言 —— 将来抽 `ICodeSummaryService` 时应补一条"文件存在且带 `///` 注释"的用例。
### 代码智能：summary 已抽成服务（2026-10-29）

- `Services/Tools/CodeSummaryService.cs` — `ICodeSummaryService` / `CodeSummaryService`：
  校验参数 → 解析项目（`CodeQueryToolHelper.ResolveAndEnsureProjectIdAsync`）→ 搜符号（上限 10 取首条）
  → 取文档注释（快路径 + AST 回退，>25KB 不解析）→ 取 callers/callees（各上限 5）。
  **返回结构化 `CodeSummaryOutcome`，不返回 JSON**。
- `Tools/BuiltIns/CodeIntelligence/CodeSummaryTool.cs` — 只剩：调服务 + `BuildSummaryText` + JSON 投影 + `Ok`/`Fail`。
  工具从 7,330 降到 5,081 字节。
- 关系图查询失败仍是**有意降级**（catch 后留空数组），不设标志位 —— 调用方从空数组即可判断。
- 服务在工具构造里 `new`，不走构造注入（同 outline，理由见上一条）。
### 代码智能：project_map 已抽成服务（2026-10-29）

- `Services/Tools/CodeProjectMapService.cs` — `ICodeProjectMapService` / `CodeProjectMapService`：
  解析根路径 → 夹取 depth（1–3）→ 按深度遍历目录（每目录上限 50 文件）→ 对每个 .cs 取顶层类型（上限 3）。
  目录树模型 `ProjectMapNode` / `ProjectMapFileEntry` 也从工具里搬出来成为公开类型。
- `Tools/BuiltIns/CodeIntelligence/ProjectMapTool.cs` — 只剩：调服务 + `AppendTreeText` + `ToJsonNode` + `Ok`/`Fail`。
  工具 309 → 152 行。
- 两个上限常量**单一定义点**在服务里（`public const`），工具通过 `CodeProjectMapService.MaxFilesPerDir/MaxTopLevelTypes` 引用，
  避免"服务按 50 截断、工具按另一个数显示"的漂移。
- 服务在工具里 `new`，不走构造注入（同 outline/summary，理由见上）。
- **2026-10-30 修：`types` 曾退化成命名空间名。** `OutlineSyntaxVisitor` 把 `namespace` 也记为根节点，
  而现代 C# 普遍用文件作用域命名空间 ⇒ 直接取 `RootNodes` 时“每个文件只有一个类型，且那个类型是 namespace”，
  `MaxTopLevelTypes` 截断永不触发。现由 `FlattenNamespaces` 展开命名空间容器（递归）。
  回归守卫：`ProjectMapToolCharacterizationTests.FileScopedNamespace_ReportsTypesNotNamespaceWrapper`。
  注：`code_outline` 仍以 namespace 为根，那是**结构树**语义（子节点展开），与本字段的“类型清单”语义不同，勿顺手统一。
- **2026-10-30 修（两处静默截断，ADR-089 §8.3 hollow negation）**：
  - `TotalFileCount` 曾被赋成「已截断后的条数」（`csFiles.Count`，而 `csFiles` 已被 `Take(MaxFilesPerDir)` 削过）
    ⇒ `ProjectMapTool` 那条 `node.TotalFileCount > MaxFilesPerDir` 的 `(showing 50/N files)` 分支**永远是死分支**，
    调用方以为看到了全部文件。总数取 `allFiles.Length`（真实总数）；截断由「`Files.Count < TotalFileCount`」可见。
    回归守卫：`ProjectMapToolCharacterizationTests.MoreFilesThanLimit_ReportsTrueTotalInText`。
  - `MapFileEntry` 曾丢掉 `TotalTypeCount` ⇒ `workspace_open` 的 map 视图里，一个含 12 个类型的文件只列 3 个且**无任何截断提示**，
    读起来就是「这个文件只有 3 个类型」。现 `MapFileEntry(Name, Types, TotalTypeCount)`，
    工具 JSON 同步输出 `total_type_count`。回归守卫：`WorkspaceOpenContractTests.FromProjectMap_PreservesTrueTypeCount`。
  - 教训：**「总数」字段若来自已截断的集合，它就是假的，而且会把下游的截断提示分支变成死代码**。
### workspace_open v1 已实现（2026-10-29）

- `Services/Tools/WorkspaceOpenContract.cs` — 冻结的类型：`WorkspaceOpenRequest/Result`、
  判别容器 `WorkspaceOpenPayload`（`ExcerptPayload` / `OutlinePayload`）、`OutlineEntry`、
  `WorkspaceOpenMapping`、`IWorkspaceOpenService`。结果构造即自校验（成功必有负载、失败必有原因、
  截断必给理由）。
- `Services/Tools/WorkspaceOpenService.cs` — v1 实现：`excerpt`（文件切片，`MaxBytes` 为**总字节**上限）
  与 `outline`（委派 `ICodeOutlineService` 后映射）。
  **路径边界校验在本层**：路径必须落在 workspace scope 根的子树内（`IsWithin`），
  比 `code_outline` 严 —— open 属于检索面。
- 已补 `map` 视图（bbf3aec）：`MapPayload`/`MapEntry`/`MapFileEntry` 委派 `ICodeProjectMapService`，
  `WorkspaceOpenResult` 定义未变（当初留的判别容器生效）。
- **`map` 顶层 `truncated` 必须由 `DescribeMapTruncation` 扫描整棵树得出**（2026-10-30）：
  每个目录最多 50 个文件、每个文件最多 3 个类型，两处都保留真实总数，但早期 `OpenMapAsync`
  **从不传 `truncated`** ⇒ 永远 `false`。只读这个标志的调用方会把「只列了 3 个」读成「只有 3 个」，
  属 ADR-089 §8.3 hollow negation。回归守卫：`Map_TypeListTruncation_SetsTruncatedWithReason`。
- **工具外壳（S5）已接线**（e2d6efd）：`WorkspaceOpenTool` 内部 `new WorkspaceOpenService(...)`，
  构造参数全带默认值 —— 多一个无默认值参数就多一个「没注册就启动期失败」的坑（见下节检索端口事故链）。
- **`summary`/`relations`/`status` 未实现，但报错必须与「视图名写错」区分**（e5ded73）：
  §8.3 已定义这三个视图。它们原先与拼错的名字一样报「不支持的 view」，调用方会以为自己写错、
  反复换写法试错 —— 真实原因是能力缺口。现由 `Deferred(...)` 报「已定义 + 尚未实现 + 该用哪个工具」
  （`code_summary` / `code_callers`·`code_callees` / `code_index_status`），真正未知的名字仍报「不支持的 view」。
  回归守卫：`WorkspaceOpenToolCharacterizationTests.DefinedButUnimplementedView_IsRejectedWithActionableHint`。
- 尚未做：`symbol_ref` 体系（上述三个视图都依赖它）。`excerpt`/`outline`/`map` 是 v1 的全部能力。

### 检索端口组合根单点化（2026-10-29，修复启动期崩溃）

- `RetrievalServiceCollectionExtensions.cs` — `AddPuddingRetrievalPort()`：登记
  `IRetrievalScopeDirectories` / `IRetrievalTextSource` / `IRetrievalPort`（全部 `TryAdd`，幂等）。
- **为什么必须单点**：产品宿主**不调用** `AddPuddingRuntime()`，它直接
  `AddPuddingToolsFromAssembly` 扫描工具 ⇒ 谁扫描工具，谁就必须同时登记工具依赖。
  漏登记的后果不是“工具不可用”，而是 `BuildServiceProvider` 的 `ValidateOnBuild` 抛
  `AggregateException`，进程 exit **-532462766**，健康检查超时后自动回滚。
- 实测事故链（2026-10-29）：`WorkspaceSearchTool(IRetrievalPort)` 被扫描到 → 端口未登记 →
  连续三次部署（`build-restart` ×2 + `prebuilt-artifact` ×1）全部 `phase=rolled-back`、
  `error=Deployment rejected: TimeoutException`。此前归因“复制段坏死”**是错的**：
  拷贝、重启、回滚三者都正常工作，坏的是候选包自身起不来。
- 测试口径同步：`WorkspaceSearchToolCompositionTests` 原先用 `AddPuddingRuntime()` 组装，
  **与生产组合根不同源**会让全绿掩盖宿主崩。组合根复用 `AddPuddingRetrievalPort()`，
  并新增 `ToolActivatesFromSharedCompositionExtension`（`ValidateOnBuild=true` 下解析工具本身）。
- 残留缺口：宿主侧**是否调用**该扩展仍无测试看守（需宿主级组合冒烟），当前靠部署验收兜底。

### workspace_open 支持 `ref`（2026-10-30）

- `WorkspaceOpenArgs` 新增 `Ref`（与 `Path` 二选一，同时给报「二选一」）。`WorkspaceOpenService.OpenByRefAsync`
  先 `SymbolRefV1.TryParse`，再交给 `SymbolRefFreshness.Evaluate` 三态判定：
  **只有 Fresh 才按 ref 行号打开**；Stale 一律报 `stale_ref`，唯一候选只作提示、不代替打开；位置相关 id（含 `@span`）不提供候选。
- `ISymbolRefSource` 由 `CodeIndexSymbolRefSource` 实现。`content_hash` 取自 **manifest 的源指纹，不是磁盘 hash**；
- **签发端**：`SymbolRefIssuanceService`（`Services/Tools/`）把搜索命中接到 `SymbolRefIssuer`（`PuddingCodeIndex/Services/Retrieval/`）；`code_symbol_search` 结果新增 `symbol_ref` / `symbol_ref_issued` / `symbol_ref_note`（**只增不改**）。manifest 每项目每搜索只装载一次；存储读取失败降级为「不签发 + note」，不打断搜索。
  未命中返回 `null`（表示「不知道」）。若用磁盘 hash，「索引滞后于磁盘」的窗口里就会把陈旧 ref 判成 Fresh ——
  正是 §8.3 禁止的「沿旧行号打开当前代码」。
- 已知代价：manifest 是**整 scope 读**，单点查 hash 也是 O(文件数)。远期在存储侧加「按路径取指纹」定向查询，
  **不在调用方缓存** —— 缓存等于把陈旧窗口搬个地方。
- 已知数据保真度：候选提示的行范围取自索引 `StartLine/EndLine`，对类型符号实测为 `31-31`（单行），
  候选路径是**绝对路径**而 ref 里是项目相对路径。两者只影响提示可读性，不影响 Fresh/Stale 判定。
- **运行时实测（2026-10-30 03:00 前后，HEAD `43e8372` / request `a5a12772`，`phase=healthy`）**：
  `ref=not-a-symbol-ref` ⇒ `ref 前缀不符（应以 pmsym1. 开头）`；
  合法 token（项目 `c4020187…`、文件未入 manifest）⇒ `stale_ref：当前索引缺少该文件的版本信息…` + 候选，
  **未回落 path**。两条合起来证明「短路已去除 + 判定真跑」。
- 教训：S5 接入时工具层曾留 `return Fail("ref 打开尚未接线")` 的短路，而服务层 6 条 ref 用例全绿、
  组合冒烟只验「空容器能构造出工具」 ⇒ **两层各自绿、中间那条短路没人碰**。
  凡「外壳转发到服务」的分层，必须有一条用例**走外壳的执行路径**，否则测的是服务、不是线上。

### ref 打开按**项目根**解析（2026-10-30）

- `ISymbolRefSource` 增 `GetProjectRootAsync`（`CodeIndexSymbolRefSource` 用注册表 `ProjectPath` 回答）；
  `WorkspaceOpenService.ResolveRefFilePathAsync` 以**项目根**为基准解析 `SymbolRefV1.FilePath`。
- 为什么不能用工作区根：ref 存的是**项目内相对路径**，而工作区根 != 项目根（实测工作区根 `D:\Data\workspaces\default`、
  项目根 `D:\...\Source\PuddingRuntime`）。用工作区根拼出来的位置**仍在工作区内**，边界检查照样通过，
  只在 `File.Exists` 处失败并报「文件不存在」—— 看起来像文件被删了。
- 项目无记录时**显式失败**（`没有可用的根目录记录…`），**不回落工作区根**：那会把另一个同名文件当成 ref 指向的文件。
- 不重复做 `..` / 绝对路径检查：`SymbolRefV1.Parse` 已拒绝，边界在契约层，同一件事实现两份只会让两份慢慢不一致。
- 守卫用例：`Fresh_ProjectRootUnknown_IsRejectedInsteadOfUsingWorkspaceRoot`（工作区根下同名文件真实存在）、
  `Fresh_ResolvesAgainstProjectRoot_NotWorkspaceRoot`（工作区根放同名干扰文件，断言读到项目根那份）。

## 工具平台与展示投影

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Tools/Platform/AuditLogger.cs` | 工具与审批审计事件的写入 | `AuditLogger` | `Tools/Approval/InMemoryToolApprovalAuditStore.cs` | — |
| `Tools/Platform/HarnessToolCompatibilityAdapter.cs` | 训练框架别名到 canonical 工具的适配 | `HarnessToolCompatibilityAdapter` | `Tools/Platform/ToolInvocationService.cs` | canonical 工具保持唯一；搜索退出码 1 识别为无命中 |
| `Tools/Platform/JsonElementExtensions.cs` | JsonElement 的读取扩展 | `JsonElementExtensions` | `Tools/BuiltIns/Memory/MemoryToolArgs.cs` | — |
| `Tools/Platform/OperationZone.cs` | 工具操作分区的枚举 | `OperationZone` | `Tools/Platform/ToolPermissionPolicyService.cs` | — |
| `Tools/Platform/PuddingToolRegistry.cs` | 工具注册表与 schema 投影 | `IPuddingToolRegistry` | `Services/Tools/ToolExposurePlanner.cs` | 内置工具在进程生命周期内保持稳定 |
| `Tools/Platform/PuddingToolActivationDiagnostics.cs` | 工具激活失败的进程内证据 | `IToolActivationDiagnostics` | `Tools/Platform/PuddingToolServiceCollectionExtensions.cs` | 只读视图；按工具类型去重，保存类型与原始容器异常 |
| `Tools/Platform/PuddingToolServiceCollectionExtensions.cs` | 工具与分类器的装配注册 | `PuddingToolServiceCollectionExtensions` | `DependencyInjection.cs` | 新增注册一律追加，不改既有注册行；工具逐个解析，单个激活失败只隔离该工具 |
| `Tools/Platform/ToolInvocationService.cs` | 工具调用的统一执行边界 | `IToolInvocationService` | `Services/AgentFirewall.cs` | callId 进入注册表后保持不变 |
| `Tools/Platform/ToolLoopInstructionBuilder.cs` | 工具循环指引的稳定生成 | `ToolLoopInstructionBuilder` | `Services/Tools/ToolExposurePlanner.cs` | 只在 `search_tools` 可见时才宣称可发现延迟工具 |
| `Tools/Platform/ToolPermissionPolicyService.cs` | 默认的工具权限策略 | `IToolPermissionPolicyService` | `Services/AgentFirewall.cs` | — |
| `Tools/Presentation/ToolPresentationCatalog.cs` | 工具展示声明的登记表 | `ToolPresentationCatalog` | `Tools/Presentation/ToolPresentationProjector.cs` | — |
| `Tools/Presentation/ToolPresentationJson.cs` | 展示投影用的 JSON 读取助手 | `ToolPresentationJson` | `Tools/Presentation/ToolPresentationCatalog.cs` | 只读事实，不猜值 |
| `Tools/Presentation/ToolPresentationProjector.cs` | 工具调用的展示投影器 | `IToolPresentationProjector` | `Tools/Presentation/ToolPresentationCatalog.cs` | — |

## 工具效率测试入口

- [ComputerInputTool](Tools/BuiltIns/Computer/ComputerInputTool.cs)：Windows GUI 输入适配器；显式窗口、截图 ID/图内点、Unicode/剪贴板与结构化派发回执。平台逻辑在 [Windows 组件](../PuddingComputer.Windows/code_map.md)，共享观察会话由 [工具注册](Tools/Platform/PuddingToolServiceCollectionExtensions.cs) 装配。
- [ComputerUseCompositionTests](../../Tests/PuddingHost.Tests/Tools/ComputerUseCompositionTests.cs)：Host 工具注册唯一性及 observe/input 会话同一性。

- [TerminalStartEfficiencyTests](../PuddingRuntimeTests/Tools/TerminalStartEfficiencyTests.cs)：短任务同次返回、零等待、截断、超时与非法参数不启动。
- [GitStatusEfficiencyTests](../PuddingRuntimeTests/Tools/GitStatusEfficiencyTests.cs)：忽略文件默认排除、真实改动保留与显式查询。

## 本项目约束与坑

- 并发与单写者：`Services/AgentExecutionService.cs` 是会话的单写者；`Services/SessionExecutionGate.cs` 提供进程内门控；跨进程互斥靠租约与 fence。
- 输入围栏：本轮输入以 `CURRENT USER TURN/input_sha256` 围栏，缺失即 fail-closed；压缩候选命中本轮时在任何写入前 fail-closed。
- 前缀稳定：稳定 system 前缀只被真实稳定头变化打破；召回与 inbound 内容只能进本轮 User tail，否则缓存命中率会掉。
- 能力边界：`Services/AgentFirewall.cs` 的完全访问授予只放宽授权与审批闸门；Yolo、沙箱、工作区与资源边界不受影响。
- 判定与留痕：算子与分类器的审计写入失败只记警告，不改变已定裁决；健康计数成功返回后按分类器维度重置。
- 未命中不放大：`Unknown` 表示无证据或不可判定，绝不折叠为放行或拒绝；分类器健康面同样如此。
- 预算与止损：预算裁剪、失败指纹、发现循环三类止损各自有阈值；剩余预算诚实归零并带派生标记。
- 长任务执行：终端与构建类任务走后台作业加阻塞式等待，不进行秒级轮询。
- 心跳职责：`Services/HeartbeatService.cs` 只做会话超时清理；Agent 自主心跳编排在 `Services/Background/` 与 `Services/AgentWakeQueue.cs`。
- 单成员清理顺序：cleanup 先按 `SubSessionId` 清持久化记录并复核，再销毁池条目；清理未生效则不销毁并回传 SubSessionId（先销毁会丢掉唯一定位键，重试只能清 0 条）；忙碌条目反向——先销毁（级联取消）再清理，否则清理会跳过运行中的记录。

## 观察项（observe，不写语义）

- `build_output.txt`
- `PuddingRuntime.csproj.lscache`
- `runtimes/win-x64/native/Everything64.dll`

### workspace_search 支持 `symbolRef`（2026-10-30）

- `WorkspaceSearchArgs` 新增 `SymbolRef`：与 `query` **二选一**（同时给直接报 mutually exclusive ——
  「对谁做」不能有两个来源）。给 ref 时 `intent` 必须是关系面（callers/callees/references/implementation/impact）。
- 工具构造函数新增 `ISymbolRefSource? refSource = null`（**带默认值**）：未注册时 ref 请求得到
  「not wired」显式拒绝，**不静默回落到名字检索**。构造参数仍只有一个必填（`IRetrievalPort`）。
- `ResolveAnchorAsync` 三道卡口：①未接线拒绝 ②`SymbolRefV1.TryParse` 失败报错
  ③`SymbolRefFreshness.Evaluate` 非 Fresh ⇒ 报陈旧 + 重定位候选，且**不构造任何检索请求**。
- 装配断言改口径：`ToolTypeDependsOnlyOnRetrievalPort` → `ToolTypeHasOnlyOneRequiredDependency`。
  原断言「参数个数 == 1」会把新增**可选**协作者误判成缺陷；真正要防的是「新增**必填**依赖」导致
  启动期 `AggregateException`（见上一节的 exit -532462766）。
- 三态证据：14/14 绿 → 变异（跳过 FRESH 判定）1 红且正是 `StaleSymbolRef_FailsWithHint_AndNeverReachesDataPlane`
  → 还原 SHA 位级一致 + `-t:Rebuild` 14/14 复绿。

## goal 模式组件（2026-11-01 新增）

> 由 goal 模式线的纯逻辑层组成；全部无 IO，共 113 条测试。接线只差主干一处（见 `Docs/12_features/2026-11-01-goal续跑最后一跳方案与影响面.md`）。

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `Services/AgentLoop/GoalLifecycle.cs` | 目标生命周期状态机；phase 持久 / activation 进程本地；完成必须带可核验证据 | `GoalLifecycle`、`GoalState`、`GoalPhase`、`GoalActivation` | `GoalEvidence` | 纯函数，无 IO；activation 永不落盘 |
| `Services/AgentLoop/GoalEvidence.cs` | 完成证据（Command/Test/File/Url，引用与说明均非空） | `GoalEvidence`、`GoalEvidenceKind` | `GoalLifecycle` | — |
| `Services/AgentLoop/GoalRoundLedger.cs` | 轮次准入记账：只有进入历史的 round 才计额度；轮号必须 == 已用+1 | `GoalRoundLedger`、`GoalRoundReservation` | `GoalRegistry` | 纯状态机，无 IO |
| `Services/AgentLoop/RepeatedActionGuard.cs` | 空转检测：同一动作**连续**重复即判循环 | `RepeatedActionGuard` | `GoalLoopDecisionHook` | 按连续而非窗口计数（窗口会误判交替读写） |
| `Services/AgentLoop/GoalRegistry.cs` | 按会话绑定状态与账本；`ApplyRestart` 只 disarm 保留 phase 与轮次 | `GoalRegistry`、`GoalSlot` | `GoalLifecycle`、`GoalRoundLedger` | 进程内，不持久化 |
| `Services/AgentLoop/GoalLoopDecider.cs` | 统一决策入口，输出 Continue/Complete/Yield/Stop/Block + 稳定原因码 | `GoalLoopDecider`、`GoalLoopInput`、`GoalLoopOutcome` | 上述四个判定 | 顺序即规则：用户消息优先于一切 |
| `Services/AgentLoop/GoalLoopDecisionHook.cs` | 挂既有 `OnLoopCompleteAsync` 的观测期钩子；采集工具签名喂空转守卫；读待办数 | `GoalLoopDecisionHook` | `GoalRegistry`、`GoalOpenItemsReader` | 默认关（`PUDDING_GOAL_DECIDER=1`），只记日志不改控制流 |
| `Services/AgentLoop/GoalOpenItemsReader.cs` | 从 `ITodoStore` 按 (agent, session) 读未完成待办数 | `GoalOpenItemsReader` | `ITodoStore` | 按 `CompletedAtUtc` 结构判断，不解析 status 文本 |
| `Services/AgentLoop/GoalBootstrap.cs` | 方案 3 临时入口：从 `PUDDING_GOAL_OBJECTIVE` 建目标 | `GoalBootstrap` | `GoalRegistry` | 仅开发验证用，不得演变为产品入口 |
| `Services/AgentLoop/GoalRoundPrompt.cs` | 续跑一轮的模型提示；目标 JSON 转义（含尖括号） | `GoalRoundPrompt` | `GoalState` | 目标文本不得破坏标签结构 |
| `Services/AgentLoop/GoalRunEquivalence.cs` | 开关两态等价性比对（轮次/结束原因/工具序列） | `GoalRunEquivalence`、`GoalRunTrace` | — | 不比时间戳与耗时，避免假差异 |
