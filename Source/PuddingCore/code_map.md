# PuddingCore 代码地图

> 上级索引：[Source](../code_map.md) · 定位：跨层抽象与契约核心，定义各层共享接口、领域模型、Goal 状态机、安全与可观测合同；不依赖宿主或具体数据库实现。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `Goals/` | Goal 持久目标合同、纯状态机、`/goal` 语法解析与续行/证据契约 | [Goals/code_map.md](Goals/code_map.md) |
| `Models/` | 消息/多模态/LLM 选项响应、工具调用、消息总线、语音与记忆模型 | [Models/code_map.md](Models/code_map.md) |
| `Platform/` | 平台仓储、执行快照、投影 DTO、思考强度与 RSI 轨迹契约 | [Platform/code_map.md](Platform/code_map.md) |
| [会话记忆端口](Memory/IConversationMemory.cs) | 转录导入、上下文读取与检查点提交 | [索引来源](Memory/IMemoryIndexSource.cs) |
| [运行时控制端口](Runtime/RuntimeControlPorts.cs) | 执行、会话和原生能力 | [插件目录](Runtime/PluginCatalogPorts.cs) |
| [分布式执行端口](Runtime/DistributedNodePorts.cs) | 可选节点绑定投影与审批后路由 | [工具执行位置表](Tools/ToolExecutionLocality.cs)区分控制面、工作区和专用能力，独立于权限分类 |
| [PeerSteerPlanner](Runtime/PeerSteerPlanner.cs) | 同伴软插话的引擎选择、内容限制和来源优先级 | [会话插话契约](Abstractions/ISessionSteeringService.cs) |

## 其他领域目录

| 目录 | 职责 | 关键入口 / 约束 |
|------|------|-----------------|
| [Abstractions/](Abstractions/) | 跨层核心端口接口（100+ 接口：LLM、用量、子代理池、浏览器委派、记忆等） | [ILlmGatewayFactory](Abstractions/ILlmGatewayFactory.cs) · `ILlmGatewayUsageRecorder` · `ISubAgentPool` · `ITokenUsageRecorder` · `IBrowserDelegationLifecycle` |
| [Observability/](Observability/) | 出站请求指纹与报文捕获 | [LlmRequestBodyFingerprint](Observability/LlmRequestBodyFingerprint.cs) · [LlmRequestCapture](Observability/LlmRequestCapture.cs) |
| 发送边界与日志链路 | 发送尝试与本机性能指标契约 | [LlmSendAttemptScope](Observability/LlmSendAttemptScope.cs) · [IHostMetricsService](Observability/HostMetricsSnapshot.cs) · [采样端口](Observability/IHostMetricsProvider.cs) |
| [Security/](Security/) | External API v1 opaque Token 与 scope 白名单 | [ExternalAccessTokenContracts](Security/ExternalAccessTokenContracts.cs) · [ExternalTaskApiScopes](Security/ExternalTaskApiScopes.cs) |
| [Core/](Core/) · [Runtime/](Runtime/) · [Configuration/](Configuration/) | 核心基础实现、运行时共享抽象与配置模型，系统配置与路径见 [配置契约](../Pudding.Config.Contracts/code_map.md) | [SystemJsonWriteGate](Configuration/SystemJsonWriteGate.cs) 串行执行本机 MCP、调度和存储策略对 system.json 的进程内读改写，回调禁止重入 |
| [统一模型目录](Configuration/CliProviderModels.cs) · [模型池](Configuration/ModelPoolModels.cs) | API 与 CLI 通过来源、提供方、模型三项定位 | [静态校验与候选展开](Configuration/ModelPoolRules.cs) |
| [Operators/](Operators/) · [Classification/](Classification/) · [Diagnostics/](Diagnostics/) | 判定算子、安全分类与诊断基础契约 | — |
| [Tasks/](Tasks/) · [Scheduling/](Scheduling/) | 任务模型、[任务制成品归档](Tasks/ITaskArtifactPublisher.cs)、[施工队服务与回执](Tasks/TaskCrewContracts.cs)、[舰队状态与用量](Tasks/FleetStatusContracts.cs)、自动派发/跟踪合同 | [阶段策略](Tasks/TaskStageContracts.cs)按顺序引用模型池，可覆盖智能体获取方式 |
| [Orchestration/](Orchestration/) · [Pipelines/](Pipelines/) · [Swarm/](Swarm/) | 任务流水线控制面与多 Agent 编排契约 | [TaskPipelineContracts.cs](Pipelines/TaskPipelineContracts.cs) |
| [Agents/](Agents/) · [SubAgents/](SubAgents/) · [Skills/](Skills/) · [Tools/](Tools/) | Agent 定义、子代理、技能与工具基础模型 | — |
| [Events/](Events/) · [Panels/](Panels/) · [Documents/](Documents/) · [Improvement/](Improvement/) | 事件、交互面板、文档与自进化基础类型 | — |
| [Storage/](Storage/) · [Serialization/](Serialization/) · [Services/](Services/) | 存储、序列化与服务基础类型 | [存储维护 DTO](../Pudding.Storage.Contracts/code_map.md) |

## 出站地址策略

- [OutboundUrlSafetyPolicy](Security/OutboundUrlSafetyPolicy.cs) 按用途校验 URL 和实际连接地址。直连固定本次校验的 IP，显式代理只解析代理端点。处理器禁用自动重定向和 Cookie，保留系统 TLS 校验。
- [OutboundPolicyRuntime](Security/OutboundPolicyRuntime.cs) 通过 `WithRuntime` 注入 DNS、网卡、TUN 前缀、受信出口、日志和本机保留端口。动态端口只能追加保护，固定管理端口始终受限。
- [ModelNetworkScope](Security/ModelNetworkScope.cs) 将 `public`（缺省）、`private`、`local` 分别绑定到 `DirectLlm`、`DirectLlmPrivate`、`DirectLlmLocal`。仅公网模型池支持代理、TUN 和显式受信的内网出口。
- 远程图片用 `PublicHttps`，仅直连公网 HTTPS。技能下载用 `SkillDownload`，允许系统代理与 HTTPS 域名的 TUN 虚拟地址。两者都不继承模型的内网权限。

## 关键不变量

- **严格向上隔离**：`PuddingCore` 是共享契约基座，不反向引用 `PuddingRuntime`、`PuddingPlatform`、`PuddingHost` 或 `Pudding.Contracts`。
- **只放契约与纯规则**：重 I/O、数据库访问与供应商 SDK 适配必须留在外层组件。
