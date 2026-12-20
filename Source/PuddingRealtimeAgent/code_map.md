# PuddingRealtimeAgent — code map

> 上级索引：[Source 代码地图](../code_map.md) · 设计方案：[Pudding 实时桌面助手目标与分阶段设计方案](../../Docs/12_features/Pudding实时桌面助手目标与分阶段设计方案-2026-12-19.md) · 组件测试：[PuddingRealtimeAgentTests](../../Tests/Pudding.Components.Tests/PuddingRealtimeAgent/)

## 定位与边界

纯 .NET 基础库（BCL-only）叶子组件，承接实时单窗口桌面助手的**意图版本、动作校验、串行提交闸门、中断接管、预算护栏与结果核对**。

- `ProjectReference = 0`、`PackageReference = 0`，不依赖宿主、Windows Worker、语音 SDK、模型网关或真实键鼠。
- 时间、观察、规划、执行、审批与窗口写锁均由组件自建端口注入；S5 宿主适配器见 [PuddingHost/RealtimeDesktop](../PuddingHost/RealtimeDesktop/code_map.md)。
- `InternalsVisibleTo` 仅开放给 `Pudding.Components.Tests`，边界由 `PuddingRealtimeAgentBoundaryTests` 机械断言。

## 核心骨架

| 文件 | 职责 |
|------|------|
| [RealtimeContracts.cs](RealtimeContracts.cs) | 虚拟时钟 `IRealtimeClock`、窗口与运行身份 `WindowIdentity`/`SessionBinding`、细粒度能力授权 `CapabilityGrant`、快照与观察端口 `IWindowObserver`、窗口写互斥锁 `IWindowWriteLock` |
| [SpeechAndIntent.cs](SpeechAndIntent.cs) | 按 `SentenceId` 替换的语音归约器 `SpeechTranscriptReducer`、目标预期 `GoalExpectation`、动作提议 `ActionProposal`、规划流端口 `IRealtimePlanner`、执行器与审批端口 `IWindowActionExecutor`/`IActionApprovalGate` |
| [PolicyAndBudget.cs](PolicyAndBudget.cs) | 预算护栏 `SessionBudget`/`BudgetUsage`（含估算费用上限与 Token 统计）、确定性本地规则匹配 `LocalIntentMatcher`（滚动/展开/普通文本写入，拦截高风险与歧义）、提交前结构与越界校验 `ProposalValidator` |
| [LocalIntentModel.cs](LocalIntentModel.cs) | M4-3 默认关闭的本地意图实验。规则未命中后，`ILocalIntentModel` 仅从定稿短句给出滚动方向和分数。`LocalIntentRouting` 复核方向、唯一控件和风险，复用规则生成提议。本地与云端共享请求限额，分别计数。 |
| [GoalVerificationOracle.cs](GoalVerificationOracle.cs) | 失败分类 `FailureClassification` 与状态核对判分器 `GoalVerificationOracle`（执行前后快照比对，禁止仅凭回执判成功） |
| [VoiceTakeoverAndCost.cs](VoiceTakeoverAndCost.cs) | M3 纯 BCL 语音与接管模型：三类来源接管分类器 `TakeoverActivityClassifier`（目标窗/Pudding 自身窗/无关窗/注入输入）、串行停止回执 `StopAckResult`、PTT 与 `DesktopInputGap` 500ms 量测模型 `PttDesktopInputGapAnalyzer`、费用估算与上限 `CostEstimator`、§5 数据流向披露 `DataFlowDisclosure` 与双向会话事件 `RealtimeSessionEvent` |
| [ChangeDetection.cs](ChangeDetection.cs) | M4 实验一纯 BCL 缩略图差分变化检测：`ChangeDetectionOptions`（默认关闭）、`ThumbnailFrame`（含 BGRA32 整数盒式降采样）、单槽仅留最新一张 `LatestCandidateFrameSlot`、`ThumbnailChangeDetector`（过滤光标闪烁与目标区外局部动画，识别目标区变化/窗口身份变化/全局显著变化）与 M0/M4 瓶颈及 A/B 对照模型 |
| [ReadOnlyWindowSampler.cs](ReadOnlyWindowSampler.cs) | M4-2 实验二纯 BCL 按窗口授权独立只读采样：`ReadOnlySamplerOptions`（默认关闭）、`IReadOnlyWindowFrameSource` 只读帧源端口（绝不自动切前台/绝不签发控制凭据/绝不刷新授权）、`ReadOnlyWindowSampler`（复用 `ChangeDetection.cs` 差分仅报告真实变化、仅按 `CaptureWindowImage` 单窗授权、跨窗/切前台/授权过期/捕获异常即停）与三向对照指标模型 |
| [RealtimeSessionCoordinator.cs](RealtimeSessionCoordinator.cs) | 单窗口实时会话状态机、串行派发入口（`TryCommitAndExecuteAsync` / `InterruptWithAckAsync` / `SupersedeWithCorrectionAsync` / `NotifyWindowInputActivityAsync`）、M4-1 默认关闭变化检测实验入口与 M4-2 默认关闭独立只读采样入口（`RunReadOnlySamplerStepAsync` / `StopReadOnlySampler` / `ResetReadOnlySamplerBaseline`）、五种回执处置、费用上限停止与单调时钟时间线 `RealtimeTurnTimeline` |
| [M0BenchmarkCatalog.cs](M0BenchmarkCatalog.cs) | M0 冻结的五类对照任务规格（滚动/展开/文本更正/视觉定位/接管）与合成搜索窗口样本工厂 |

## 关键不变量

- **M4-4 离线组合**（默认关闭）由 `RealtimeSessionCoordinator(offlineCombo: true)` 固定在会话级。用 `RunReadOnlySamplerStepAsync` 从已授权单窗取帧并执行一次 M4-1 差分，拒绝额外推帧。控件观察开始后如有显著变化，废弃旧提议，重取快照并重新审批。采样异常关闭派发。仅用本地规则，禁用小模型及云端规划、发图和转写，无法完成时暂停。

- **最多写入一次**：提交前在同一串行入口原子核对 `intentVersion`、授权、单次可控快照（45s）与窗口写锁，先标为已消费并记入已提交台账再调用执行器；重复 `actionId` 只读原结果，不二次派发。
- **停止与提交竞态**：停止先入串行入口则后续新增派发为 0；提交先入串行入口则后到停止信号仅取消等待，结果记为 `PendingVerification`（效果待核对），绝不记为“未执行”且禁止重放。
- **转写边界**：单句 `IsFinal` 不触发副作用；仅 `Completed` 或 `TextSubmitted` 定稿后允许写入；`Canceled` 丢弃全部转写；`Failed` 仅保留已确认文本为草稿不自动执行；停止词在增量期即可中断。
- **零未授权外发与互斥**：控件树不足需看图时须同时具备图像采集与云端发图授权；敏感区域阻断外发；高风险动作（发送/提交/付款/删除/密码）与受保护控件拒绝自动派发；执行器自身输入不误报用户接管；子代理不得继承窗口会话。
- **预算与人工等待分离**：人工授权/审批等待时间单列，不计入自动处理时长上限（60s），但授权（3m）与控制快照（45s）仍按时钟真实过期。
- **M4 变化检测控制流量边界（默认关闭）**：候选缩略图仅保留最新一张（`LatestCandidateFrameSlot` 覆盖旧帧）；差分仅辅助「何时重看」与在提交前取消目标区/窗口身份失效的旧提议并重取可控快照；绝不签发控制凭据、绝不调用快照接口刷新授权；实际输入仍由 `WindowDriver` 复核；动作、回执与停止信号走独立串行通路，绝不按画面丢弃。
- **M4-2 按窗口授权独立只读采样边界（默认关闭）**：仅在显式开启 `ReadOnlySamplerOptions.Enabled` 且单窗未过期授权具备 `CaptureWindowImage` 时工作（不要求 `ControlWindow` 或云端外发）；复用 `ThumbnailChangeDetector` 只报告真实变化；绝不调用 `IWindowObserver`、绝不签发控制凭据、绝不刷新当前授权；拒绝跨窗/子代理/自动切前台；任何授权/窗口/捕获异常立即停机（`StoppedOnError`）且不自动重试；动作/回执/停止信号绝不按画面丢弃。
