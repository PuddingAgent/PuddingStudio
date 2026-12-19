# PuddingHost / RealtimeDesktop — code map

> 上级索引：[PuddingHost](../code_map.md) · 纯 BCL 叶子组件：[PuddingRealtimeAgent](../../PuddingRealtimeAgent/code_map.md) · 设计方案：[Pudding 实时桌面助手目标与分阶段设计方案](../../../Docs/12_features/Pudding实时桌面助手目标与分阶段设计方案-2026-12-19.md)

## 定位与边界

`PuddingRealtimeAgent` 的 S5 宿主接入层与 M2 单窗口文字原型。只承担配置开关、既有工具/审批/模型网关适配与会话生命周期管理；状态机、意图版本、串行提交闸门和预算护栏仍留在纯 BCL 组件 `PuddingRealtimeAgent` 内。

## 核心骨架

| 文件 | 职责 |
|------|------|
| [RealtimeDesktopAgentOptions.cs](RealtimeDesktopAgentOptions.cs) | `RealtimeDesktopAgent` 配置项（默认 `Enabled=false`、`DefaultPreviewMode=true`、首选 `deepseek/deepseek-flash`）与文字原型请求/响应契约 |
| [RealtimeWindowAdapters.cs](RealtimeWindowAdapters.cs) | `SystemRealtimeClock`、`WindowWriteLockRegistry`（单窗口写互斥）、`RealtimeSnapshotArtifactStore`、`ComputerWindowToolObserverAdapter`（`computer_snapshot`）与 `ComputerWindowToolActionExecutorAdapter`（`computer_act`） |
| [ToolApprovalActionGateAdapter.cs](ToolApprovalActionGateAdapter.cs) | 复用 `IToolApprovalService` 的动作审批与预览优先闸门（对 `Denied`/`NeedHuman`/`DeferredDependency` 严格 fail closed） |
| [ResponsesRealtimePlannerAdapter.cs](ResponsesRealtimePlannerAdapter.cs) | `ConfiguredResponsesLlmGatewayFactory` 与 `ResponsesRealtimePlannerAdapter`：经 `ResponsesLlmGateway` 发送最小上下文与 `function_call_output` 工具图像，只接收单步完整动作，禁止静默切云服务商 |
| [RealtimeDesktopPrototypeService.cs](RealtimeDesktopPrototypeService.cs) | `IRealtimeDesktopPrototypeService` 门面：默认关闭门控、单窗口文字轮执行、合成窗口视觉能力探针（`image.attached` + `visual.canPoint` + 动作后复核）与紧急停用 |

## 关键不变量

- **默认关闭**：`RealtimeDesktopAgent:Enabled` 缺省 `false`，关闭状态下立即返回 `FeatureDisabled`，零窗口观察、审批或模型调用。
- **预览优先与审批不可绕过**：默认 `DefaultPreviewMode=true` 仅生成提议不派发；显式执行须通过 `IToolApprovalService` 检查/票据且与真实 `computer_act` 参数哈希一致。
- **冻结路由与零静默切换**：视觉规划只消费冻结的 `LlmRouteSnapshot`（要求 `Protocol=responses` 且 `SupportsVision=true`），错误或限流时暂停报错，绝不静默切换他家云服务。
- **子代理禁继承与窗口写互斥**：拒绝 `IsSubAgent=true`，并通过 `IWindowWriteLock` 禁止同一窗口句柄并发写入。
