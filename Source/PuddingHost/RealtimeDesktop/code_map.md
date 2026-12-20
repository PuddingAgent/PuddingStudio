# PuddingHost / RealtimeDesktop — code map

> 上级索引：[PuddingHost](../code_map.md) · 纯 BCL 叶子组件：[PuddingRealtimeAgent](../../PuddingRealtimeAgent/code_map.md) · 设计方案：[Pudding 实时桌面助手目标与分阶段设计方案](../../../Docs/12_features/Pudding实时桌面助手目标与分阶段设计方案-2026-12-19.md)

## 定位与边界

`PuddingRealtimeAgent` 的 S5/M2/M3/M4 宿主接入层。只承担配置开关（含默认关闭的 M4 变化检测实验开关）、既有工具/审批/模型网关/语音识别适配、双向实时会话通道与会话生命周期管理；状态机、意图版本、串行提交闸门、接管分类、缩略图差分变化检测、PTT 延迟模型与费用预算护栏仍留在纯 BCL 组件 `PuddingRealtimeAgent` 内。

## 核心骨架

| 文件 | 职责 |
|------|------|
| [RealtimeDesktopAgentOptions.cs](RealtimeDesktopAgentOptions.cs) | `RealtimeDesktopAgent` 配置项（默认 `Enabled=false`、`DefaultPreviewMode=true`、M4-1 `EnableChangeDetectionExperiment=false`、M4-2 `EnableReadOnlySamplerExperiment=false`、首选 `deepseek/deepseek-flash`、§5 预算/估算单价/费用上限与全局停止快捷键 `GlobalStopHotkey`）与请求/响应契约 |
| [RealtimeWindowAdapters.cs](RealtimeWindowAdapters.cs) | `SystemRealtimeClock`、`WindowWriteLockRegistry`（单窗口写互斥）、`RealtimeSnapshotArtifactStore`、`ComputerWindowToolObserverAdapter`（`computer_snapshot`）与 `ComputerWindowToolActionExecutorAdapter`（`computer_act`） |
| [RealtimeReadOnlySamplerAdapter.cs](RealtimeReadOnlySamplerAdapter.cs) | M4-2 宿主侧只读采样适配：`IRealtimeReadOnlyFrameSourceFactory`、`ProcessReadOnlyWindowFrameSourceFactory` 与 `ChannelReadOnlyWindowFrameSource`，将 `ReadOnlyWindowSamplerProcess` 适配为纯 BCL `IReadOnlyWindowFrameSource`（不调 `ComputerWindowSession.ObserveAsync`、不刷新授权、不签发控制凭据） |
| [ToolApprovalActionGateAdapter.cs](ToolApprovalActionGateAdapter.cs) | 复用 `IToolApprovalService` 的动作审批与预览优先闸门（对 `Denied`/`NeedHuman`/`DeferredDependency` 严格 fail closed） |
| [ResponsesRealtimePlannerAdapter.cs](ResponsesRealtimePlannerAdapter.cs) | `ConfiguredResponsesLlmGatewayFactory` 与 `ResponsesRealtimePlannerAdapter`：经 `ResponsesLlmGateway` 发送最小上下文与 `function_call_output` 工具图像，透传 `Usage` Token 供费用估算，只接收单步完整动作，禁止静默切云服务商 |
| [RealtimeDesktopPrototypeService.cs](RealtimeDesktopPrototypeService.cs) | M2 `IRealtimeDesktopPrototypeService` 门面：默认关闭门控、单窗口文字轮执行、合成窗口视觉能力探针（`image.attached` + `visual.canPoint` + 动作后复核）与紧急停用 |
| [RealtimeDesktopSpeechAdapter.cs](RealtimeDesktopSpeechAdapter.cs) | M3 `IRealtimeDesktopSpeechRecognizerFactory` 与 `RealtimeDesktopSpeechBridge`：复用既有 `PuddingSpeech.RealtimeAsrSession` + `RealtimeAudioTranscriptionService`，不修改普通聊天语音端点 |
| [RealtimeDesktopSessionHub.cs](RealtimeDesktopSessionHub.cs) | M3/M4 `IRealtimeDesktopSessionHub`：长生命周期双向会话管理、单次票据、PTT 转写桥接、改口原子覆盖、全局快捷键停止、Shell 轻量只读接管上报受理、实时费用提示/上限、默认关闭的 M4-1 缩略图差分实验入口与默认关闭的 M4-2 独立只读采样入口（`RunReadOnlySamplerStepAsync` / `GetReadOnlySamplerState`，异常/停止即销毁通道） |
| [RealtimeDesktopSessionController.cs](../Controllers/RealtimeDesktopSessionController.cs) | M3 REST 与 WebSocket 双向实时会话通道（`/api/realtime-desktop/status`、`POST /sessions`、WebSocket `/sessions/{id}/stream`、`/stop`、`/resume`、`/cost`），默认关闭返回 403 |
| [DesktopLifecycleEndpointExtensions.cs](../Hosting/DesktopLifecycleEndpointExtensions.cs) | DesktopChild 内部 loopback + `X-Pudding-Desktop-Token` 端点：新增 `POST /internal/desktop/realtime/stop` 与 `POST /internal/desktop/realtime/takeover` |

## 关键不变量

- **离线组合**（M4-4）由 `RealtimeDesktopAgent:EnableOfflineComboExperiment` 控制，默认关闭。文字原型与新会话只使用本地规则，禁用小模型、云端规划、视觉探针和按住说话转写。仅实时会话可通过 `RunReadOnlySamplerStepAsync` 驱动单窗只读差分，首次采样才启动进程，停止时释放通道。

- **本地意图实验**（M4-3）：`EnableLocalModelExperiment=false`。文字原型和实时会话在创建协调器时分别传入开关。分类、回退与预算由[叶子组件](../../PuddingRealtimeAgent/LocalIntentModel.cs)和会话协调器处理，宿主不加载额外推理服务。

- **默认关闭**：`RealtimeDesktopAgent:Enabled` 缺省 `false`，关闭状态下立即返回 `FeatureDisabled` / HTTP 403，零窗口观察、语音采集、审批或模型调用。
- **普通聊天语音零变更**：`Source/PuddingSpeech/RealtimeAsrSession.cs` 与 `Source/PuddingPlatform/Controllers/Api/RealtimeVoiceController.cs` 零修改，仅复用底层流式转写能力。
- **预览优先与审批不可绕过**：默认 `DefaultPreviewMode=true` 仅生成提议不派发；显式执行须通过 `IToolApprovalService` 检查/票据且与真实 `computer_act` 参数哈希一致。
- **冻结路由与零静默切换**：视觉规划只消费冻结的 `LlmRouteSnapshot`（要求 `Protocol=responses` 且 `SupportsVision=true`），错误或限流时暂停报错，绝不静默切换他家云服务。
- **改口/停止/接管串行一致性**：改口、全局快捷键停止与目标窗接管共用同一串行提交闸门；Pudding 自身窗口与注入输入绝不误报接管；已提交在途动作绝不声称已撤销。
