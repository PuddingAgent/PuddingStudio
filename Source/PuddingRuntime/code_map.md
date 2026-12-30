# PuddingRuntime 代码地图

> 上级索引：[Source](../code_map.md) · 定位：Agent 运行时核心（Agent Loop、LLM 调用、工具系统、上下文管线、子代理与后台学习）。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `Services/` | 执行编排、上下文管线与压缩、LLM/语音调用、子代理、插件与后台维护 | [Services/code_map.md](Services/code_map.md) |
| `Tools/` | 工具注册与执行平台、自动审批防线与 24 组内置工具 | [Tools/code_map.md](Tools/code_map.md) |

## 根目录与其他模块入口

| 路径 | 用途 | 关键入口 / 约束 |
|------|------|-----------------|
| [DependencyInjection.cs](DependencyInjection.cs) | 独立运行时编排注册，记忆存储由组合根提供 | `RuntimeServiceExtensions`，独立宿主需提供 [ILlmGatewayFactory](../PuddingCore/Abstractions/ILlmGatewayFactory.cs) 以使用直连模型 |
| [Modules/](Modules/) | 产品与独立运行时复用执行、上下文、工具、Hook 和后台服务注册 | 两个入口分别决定覆盖策略，编排与潜意识工作线程各自只有一处声明 |
| [RuntimeControlExtensions.cs](RuntimeControlExtensions.cs) | 将执行、会话和插件单例绑定到控制端口 | [HTTP 入口](../PuddingRuntime.Api/code_map.md) |
| [Classification/](Classification/) | 零网络规则分类器、仲裁管线、临时完全访问授权与健康退避 | `ToolCallClassifierPipeline` · `SystemRuleClassifier`（未命中一律 `Unknown`） |
| [Operators/](Operators/) | 判定/打分/分类算子基类、注册表及公共 API 适配（Core API 1.2/1.3） | `OperatorBase` · `OperatorRegistry` · `Operators/PublicApi/` |
| [Thresholds/](Thresholds/) | 逐标签验收门槛目录与解析端口 | `AcceptanceThresholdPolicyCatalog`（未知 id 抛错） |
| [Models/](Models/) | 运行时持久化/内存状态模型（Goal 队列、心跳偏好、裁剪包） | `GoalQueueState` |
| [IdleDetector.cs](IdleDetector.cs) | 运行时最近活动时间空闲判定（供后台潜意识调度） | `IIdleDetector` |

## 关键不变量

- [会话存储](../PuddingCore/Memory/IConversationMemory.cs) 负责转录、历史读取和检查点事务。Runtime 保留压缩决策，通过端口调用。

- [独立运行时](DependencyInjection.cs) 消费[代码智能端口](../PuddingRetrieval.Contracts/CodeIntelligence/)和[桌面工具端口](../PuddingTools.Contracts/code_map.md)。[产品宿主](../PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs) 装配能力实现。凭据在执行边界经 `PuddingSecretReferences` 解析，未解析引用不发上游。
- **扩展走 Hook**：扩展 Agent Loop 行为优先实现 [`IAgentLoopHook`](Services/AgentLoop/IAgentLoopHook.cs) 并注册 DI，不直接侵入主循环分支。
- **单向依赖**：消费 `PuddingCore` 抽象与叶子组件（`PuddingContextPolicy`、`PuddingContextPruning`、`PuddingDiagnostics` 等），不反向依赖 `PuddingHost`。
