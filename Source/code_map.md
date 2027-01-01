# Source 代码地图

> 上级索引：[根索引](../code_map.md) · 完整程序集清单见 [`PuddingAgentNetwork.slnx`](../PuddingAgentNetwork.slnx)。
> 测试集中在 [Tests](../Tests/code_map.md)，按组件筛选。手工探针见 [PuddingProbes.slnx](../PuddingProbes.slnx)。

## 1. 产品主干（Core · Desktop · Web UI）

| 组件 | 职责 | 入口 |
|------|------|------|
| `PuddingDesktop` | WinUI 3 Shell、WebView2 工作台与 Core 子进程监督 | [code_map](PuddingDesktop/code_map.md) |
| `PuddingDesktop.Guardian` | 独立守护进程：本地 HTTP 构建/重启、健康探针与回滚 | [code_map](PuddingDesktop.Guardian/code_map.md) |
| `PuddingDesktop.*` 辅助组件 | [Foundation](PuddingDesktop.Foundation/code_map.md) · [CapabilityHost](PuddingDesktop.CapabilityHost/code_map.md) · [Diagnostics](PuddingDesktop.Diagnostics/code_map.md) | 各目录 `code_map.md` |
| ↳ | [ExitObserver](PuddingDesktop.ExitObserver/code_map.md) · [WpfArchive](PuddingDesktop.WpfArchive/code_map.md)（旧验证基线） | — |
| 启动与存储契约 | [系统配置与路径](Pudding.Config.Contracts/code_map.md) · [存储维护 DTO](Pudding.Storage.Contracts/code_map.md) | 两个 L0 叶子均只依赖 BCL |
| `PuddingAgent` | Core 入口薄壳（Console / DesktopChild） | [code_map](PuddingAgent/code_map.md) |
| `PuddingHost` | Core 组合根：HTTP 宿主、控制面、Bridge 与连接器装配 | [code_map](PuddingHost/code_map.md) |
| PuddingStudio.Api | Studio API、渠道端点、浏览器桥与实时桌面会话 | [code_map](PuddingStudio.Api/code_map.md) |
| PuddingBrowser.Bridge | 远程浏览器连接、命令与页面代理 | [code_map](PuddingBrowser.Bridge/code_map.md) |
| Pudding.Connectors | HTTP、Webhook、WebSocket 与 MQTT 渠道 | [code_map](Pudding.Connectors/code_map.md) |
| Pudding.DeviceIntegration | 桌面采集、家居与外部渠道适配 | [code_map](Pudding.DeviceIntegration/code_map.md) |
| PuddingNode.Application | 节点装配、绑定与远端 CLI 选择 | [code_map](PuddingNode.Application/code_map.md) |
| PuddingTaskPolicy | 写入范围、调度选项、结算与验收策略 | [code_map](PuddingTaskPolicy/code_map.md) |
| PuddingTaskActions | API 与 CLI 共用的任务和队员操作 | [code_map](PuddingTaskActions/code_map.md) |
| 旧局域网直连 | 与 Node 控制面分离的历史发现服务和管理员 API | [code_map](Pudding.Legacy.P2P/code_map.md) |
| `PuddingRuntime` | Agent Loop、LLM 调用、工具系统、上下文管线与子代理 | [code_map](PuddingRuntime/code_map.md) |
| `PuddingRuntime.Api` | 运行时控制器，依赖控制端口 | [code_map](PuddingRuntime.Api/code_map.md) |
| `PuddingMemoryEngine.Core` | 记忆内容处理、标准书籍和向量运算 | [code_map](PuddingMemoryEngine.Core/code_map.md) |
| `PuddingAuthentication` | 账号两步验证、短期挑战与安全状态持久化 | [code_map](PuddingAuthentication/code_map.md) |
| `PuddingPlatform.Api` | Web 与外部 API、请求过滤、中间件与认证 | [code_map](PuddingPlatform.Api/code_map.md) |
| `PuddingPlatform` | Session、消息网关、调度与启动编排 | [code_map](PuddingPlatform/code_map.md) |
| 平台应用模块 | 编排、子代理管理、存储与索引、渠道工具 | [Orchestration](PuddingPlatform.Orchestration/code_map.md) · [SubAgents](PuddingPlatform.SubAgents/code_map.md) · [Maintenance](PuddingPlatform.Maintenance/code_map.md) · [ChannelTools](PuddingPlatform.ChannelTools/code_map.md) |
| `PuddingPlatform.Persistence` | 平台库 EF Core 模型、迁移、SQLite 存储与诊断 | [code_map](PuddingPlatform.Persistence/code_map.md) |
| `PuddingCore` | 跨层抽象接口、领域模型与公共契约 | [code_map](PuddingCore/code_map.md) |
| `PuddingPlatformAdmin` | React 19 + Ant Design Pro 管理与 Chat 前端 | [code_map](PuddingPlatformAdmin/code_map.md) |
| `PuddingController` / `HarnessAgent.Core` | 代理控制层 · 并列 Harness 核心库 | [Controller](PuddingController/code_map.md) · [Harness](HarnessAgent.Core/code_map.md) |

## 2. 记忆、上下文与 LLM 基础设施

| 组件 | 职责 | 入口 |
|------|------|------|
| `PuddingMemoryEngine` | Library/Book/Chapter 记忆库 + FTS5 | [MemoryEngine](PuddingMemoryEngine/code_map.md) |
| `PuddingGateway` · `PuddingTokenization` | 三协议 LLM 网关 · 按模型词表精确 Token 计数叶子组件 | [Gateway](PuddingGateway/code_map.md) · [Tokenization](PuddingTokenization/code_map.md) |
| `PuddingLlmUsage` · `.Storage` | 余额消耗状态机与 SQLite 采样存储 | [LlmUsage](PuddingLlmUsage/code_map.md) · [Storage](PuddingLlmUsage.Storage/code_map.md) |
| `PuddingCliQuota` | 本机 CLI（`agy`）额度查询、解析与 60–300s 内存缓存零依赖叶子 | [CliQuota](PuddingCliQuota/code_map.md) |
| `PuddingContextPolicy` · `Pruning` · `Handoff` | 上下文容量策略、确定性剪枝、交接摘要 | [Policy](PuddingContextPolicy/code_map.md) |
| ↳ | — | [Pruning](PuddingContextPruning/code_map.md) · [Handoff](PuddingContextHandoff/code_map.md) |
| `PuddingConversationReadModel` | 会话首屏读模型归约、预算与游标纯组件 | [code_map](PuddingConversationReadModel/code_map.md) |
| `PuddingScheduling` · `PuddingGoalPolicy` | 定时触发规划 · Goal 续跑准入、评审与防空转策略 | [Scheduling](PuddingScheduling/code_map.md) · [GoalPolicy](PuddingGoalPolicy/code_map.md) · [Contracts](PuddingGoalPolicy.Contracts/code_map.md) |
| `PuddingDiagnostics` · `PuddingSecretReferences` | 可诊断因果/脱敏叶子组件 · 凭据引用与 DPAPI 缓存 | [Diagnostics](PuddingDiagnostics/code_map.md) · [Secrets](PuddingSecretReferences/code_map.md) |

## 3. 组件化公共 API 与插件生态

| 组件族 | 职责 | 入口 |
|--------|------|------|
| `Pudding.Api.*` | 公共契约（BCL-only）与有类型 SDK 门面 | [Contracts](Pudding.Api.Contracts/code_map.md) · [Sdk](Pudding.Api.Sdk/code_map.md) |
| `Pudding.ToolPlugins.*` | 运行时工具插件体系（Contracts / Sdk / AgentSdk / Protocol / Runtime / Windows / Worker） | [Contracts](Pudding.ToolPlugins.Contracts/code_map.md) · [Runtime](Pudding.ToolPlugins.Runtime/code_map.md) · [Worker](Pudding.ToolPlugins.Worker/code_map.md) |
| ↳ | — | [Sdk](Pudding.ToolPlugins.Sdk/code_map.md) · [AgentSdk](Pudding.ToolPlugins.AgentSdk/code_map.md) |
| Agent 与执行领域组件 | 配置、委派、目录、单轮 Work、评审与算子 | [Configuration](PuddingAgentConfiguration/code_map.md) · [Delegation](PuddingAgentDelegation/code_map.md) · [Agents](PuddingAgents/code_map.md) · [Work](PuddingAgentWork/code_map.md) |
| ↳ | — | [Reviews](PuddingReviews/code_map.md) · [OperatorAccess](PuddingOperatorAccess/code_map.md) |
| 分布式执行 | 七个执行端口、节点双向流、令牌与可选证书认证 | [Execution.Contracts](PuddingExecution.Contracts/code_map.md) · [Protocol](PuddingNode.Protocol/code_map.md) · [CA](PuddingNode.CA/code_map.md) |
| ↳ | 连接、操作回执与节点选择 | [Broker](PuddingNode.Broker/code_map.md) · [Scheduler](PuddingNode.Scheduler/code_map.md) · [控制面](PuddingNode.Control/code_map.md) |
| ↳ | 工作区工具参数与审批后路由 | [工具契约](PuddingTools.Contracts/code_map.md) · [远程路由](PuddingTools.Routing/code_map.md) |
| ↳ | 独立工作节点、反向连接与执行 | [pudding-noded](PuddingNode.Agent/code_map.md) |
| 资源、模型与治理组件 | 预算资源、模型策略/评审、事件、管道、工作区与工具 | [ExecutionResources](PuddingExecutionResources/code_map.md) · [Models](PuddingModels/code_map.md) · [ModelEvaluation](PuddingModelEvaluation/code_map.md) |
| ↳ | — | [Eventing](PuddingEventing/code_map.md) |
| ↳ | — | [InvocationPipeline](PuddingInvocationPipeline/code_map.md) · [Workspace](PuddingWorkspace/code_map.md) · [ToolGuidance](PuddingToolGuidance/code_map.md) |
| 只读 Git | 仓库归属、工作树、状态、历史、差异与 GitHub 只读查询 | [PuddingGit](PuddingGit/code_map.md) |
| 静态代码门禁 | 隔离工作树检查、失败诊断与提交存证 | [PuddingMechanicalGates](PuddingMechanicalGates/code_map.md) |
| 交付物 | 文件分类、Office 文本提取、候选路径和流式 ZIP | [Deliverables](PuddingDeliverables/code_map.md) |
| 工作区隔离与流水线策略 | 隔离边界、完成门禁策略、工作流编译器与节点路由 | [WorkspaceIsolation.Contracts](PuddingWorkspaceIsolation.Contracts/code_map.md) · [WorkspaceIsolation](PuddingWorkspaceIsolation/code_map.md) |
| ↳ | — | [PipelinePolicy.Contracts](PuddingPipelinePolicy.Contracts/code_map.md) · [PipelinePolicy](PuddingPipelinePolicy/code_map.md) · [PipelineDsl](PuddingPipelineDsl/code_map.md) · [PipelineRouting](PuddingPipelineRouting/code_map.md) |

## 4. Desktop ↔ Core 能力通道与浏览器 / 桌面自动化

| 组件族 | 职责 | 入口 |
|--------|------|------|
| 能力通道（gRPC/Contracts） | 契约 DTO、wire 协议、Core Broker、Desktop 连接与服务、交付清单 CLI | [Contracts](Pudding.Contracts/code_map.md) · [Rpc.Protocol](Pudding.Rpc.Protocol/code_map.md) · [CapabilityBroker](Pudding.CapabilityBroker/code_map.md) |
| ↳ | — | [AspNetCore](Pudding.CapabilityBroker.AspNetCore/code_map.md) · [DesktopConnection](Pudding.DesktopConnection/code_map.md) · [DesktopService](Pudding.DesktopService/code_map.md) |
| ↳ | — | [Surface.Browser](Pudding.DesktopSurface.Browser/code_map.md) · [DeliveryManifest.Cli](Pudding.DeliveryManifest.Cli/code_map.md) |
| `PuddingBrowser.*` | 浏览器抽象、Bridge 协议、WebView2 驱动、Agent 工具、WinUI 宿主、授权与可靠性 | [Abstractions](PuddingBrowser.Abstractions/code_map.md) · [Protocol](PuddingBrowser.Protocol/code_map.md) · [WebView2](PuddingBrowser.WebView2/code_map.md) · [AgentTools](PuddingBrowser.AgentTools/code_map.md) |
| ↳ | — | [WinUI](PuddingBrowser.WinUI/code_map.md) · [Authorization](PuddingBrowser.Authorization/code_map.md) · [Automation](PuddingBrowser.Automation/code_map.md) |
| [PuddingBrowser.Extension](PuddingBrowser.Extension/code_map.md) | Chrome 与 Edge 手动共享的标签页 | 本机限时连接，绑定主对话与账号 |
| `PuddingEverything.Windows` | Everything 文件名索引的原生 SDK 适配 | [code_map](PuddingEverything.Windows/code_map.md) |
| `PuddingComputer.*` | Windows 截屏/键鼠、UIA 观察写入、自动化编排与 Benchmark | [Windows](PuddingComputer.Windows/code_map.md) · [UIAutomation](PuddingComputer.UIAutomation/code_map.md) · [Automation](PuddingComputer.Automation/code_map.md) |
| ↳ | — | [Benchmark](PuddingComputer.Benchmark/code_map.md) · [Runner](PuddingComputer.BenchmarkRunner/code_map.md) |
| `PuddingRealtimeAgent` | 单窗口实时桌面助手纯 BCL 状态机、意图版本、串行派发闸门与 M0 判分基线（S5 已接入 `PuddingHost`，默认关闭） | [code_map](PuddingRealtimeAgent/code_map.md) |

## 5. 代码索引与统一检索组件族

| 组件 | 职责 | 入口 |
|------|------|------|
| `PuddingDomain.Contracts` · `PuddingRetrieval.Contracts` | 跨层值类型与统一检索契约 | [Domain](PuddingDomain.Contracts/code_map.md) · [Retrieval.Contracts](PuddingRetrieval.Contracts/code_map.md) |
| `PuddingCodeIndex` · `PuddingCodeIntelligence` | 变更捕获/调度/存储（不反向引用 Intelligence）· Roslyn/TS 语言智能 | [CodeIndex](PuddingCodeIndex/code_map.md) · [CodeIntelligence](PuddingCodeIntelligence/code_map.md) · [Indexer.Cli](PuddingCodeIndexer.Cli/code_map.md) |
| `PuddingFullTextIndex` · `PuddingVectorIndex` · `PuddingIndexChunking` | Lucene 全文索引 · 内存向量索引 · 源文件分块 | [FullText](PuddingFullTextIndex/code_map.md) · [FullText.Cli](PuddingFullTextIndex.Cli/code_map.md) · [Vector](PuddingVectorIndex/code_map.md) · [Chunking](PuddingIndexChunking/code_map.md) |
| `PuddingRetrieval` · `.Adapters` · `Eval` · `PuddingPathFiltering` · `PuddingGrep` | 检索门面与适配、评测与探针、路径忽略、grep 内核 | [Retrieval](PuddingRetrieval/code_map.md) · [Adapters](PuddingRetrieval.Adapters/code_map.md) · [Eval](PuddingRetrievalEval/code_map.md) |
| ↳ | — | [EvalProbe](PuddingRetrievalEvalProbe/code_map.md) · [PathFiltering](PuddingPathFiltering/code_map.md) · [Grep](PuddingGrep/code_map.md) · [文本补丁](PuddingTools.TextPatch/code_map.md) |

## 6. 渠道、外部协议与专用工具组件

| 组件 | 职责 | 入口 |
|------|------|------|
| 渠道与语音 | Slack、钉钉企业群、ASR/TTS 统一语音协议 | [Slack](PuddingSlack/code_map.md) · [DingTalk](PuddingDingTalk/code_map.md) · [Speech](PuddingSpeech/code_map.md) |
| 本机外部协作 | 默认回环、可选 IPv4 全网卡传输、外部绑定与 Hub 工具 | [MCP Server](PuddingMcpServer/code_map.md) · [MCP Hub](PuddingMcpHub/code_map.md) · [契约](PuddingMcpHub.Contracts/code_map.md) · [存储](PuddingAgentHub.Persistence/code_map.md) |
| 开发工具与协议叶子 | dev-up 的 Codex 侧车、DeepSeek 网页搜索、HTML 抽取 | [CodexService](PuddingCodexService/code_map.md) · [DeepSeekWeb](PuddingDeepSeekWeb/code_map.md) · [Html](PuddingHtml/code_map.md) |
| 运维与垂直工具 | Home Assistant、金融、历史修复 CLI | [HomeAssistant](PuddingHomeAssistant/code_map.md) · [Finance](PuddingFinance/code_map.md) · [TaskRecall.Cli](PuddingTaskRecall.Cli/code_map.md) |
| 独立探针 | IPC / SSH / HomeAssistant 无宿主探针 | [Rpc.IpcProbe](Pudding.Rpc.IpcProbe/code_map.md) · [SSH 库](PuddingSsh/code_map.md) · [Ssh.Probe](PuddingSsh.Probe/code_map.md) · [HA.Probe](PuddingHomeAssistant.Probe/code_map.md) |
