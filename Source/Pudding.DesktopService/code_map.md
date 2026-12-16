# Pudding.DesktopService 代码地图

> 上级索引：[Source](../code_map.md) · 定位：Desktop 侧能力服务层，负责目标/可信级别/版本准入、UI 调度边界、幂等执行账本与交付验收清单（仅依赖 `Pudding.Contracts` 与 `Pudding.DesktopConnection`，不含 WinUI/WebView2）。

## 核心入口

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [DesktopService.cs](DesktopService.cs) | 能力执行主服务（入队前+UI 线程后二次准入 → `IDesktopUiDispatcher` → 执行） | 唯一回写观察页面版本的出口 |
| [DesktopTargetRegistry.cs](DesktopTargetRegistry.cs) · [BrowserTargetRegistry.cs](BrowserTargetRegistry.cs) · [BrowserPageLifecycle.cs](BrowserPageLifecycle.cs) | 页面/上下文登记表与生命周期唯一所有者 | 页面版本只允许前进，禁止回退 |
| [DesktopCapabilityPolicy.cs](DesktopCapabilityPolicy.cs) · [DesktopInteractionState.cs](DesktopInteractionState.cs) | 能力×可信级别准入表与暂停/用户接管状态投影 | `Workbench` 永不允许脚本注入；状态权威来自 `BrowserAutomationAuthority` |
| [BrowserOperationLedger.cs](BrowserOperationLedger.cs) | 按 `(实例, 连接世代, operationId)` 的原子幂等账本 | 在途与结果未知记录永不被驱逐 |
| [BrowserAdmissionAdapter.cs](BrowserAdmissionAdapter.cs) · [BrowserSessionAdmission.cs](BrowserSessionAdmission.cs) · [BrowserGrantIssuer.cs](BrowserGrantIssuer.cs) · [BrowserTaskBindingService.cs](BrowserTaskBindingService.cs) | 两传输共用准入适配、任务绑定与授权签发 | 写操作必须持有有效租约 |
| [DesktopCapabilityHost.cs](DesktopCapabilityHost.cs) · [DesktopCapabilityChannelPreflight.cs](DesktopCapabilityChannelPreflight.cs) · [DesktopCapabilityChannelComposition.cs](DesktopCapabilityChannelComposition.cs) · [DesktopBrowserExecutorComposition.cs](DesktopBrowserExecutorComposition.cs) | 能力通道预检、二选一传输宿主与组合根 | 同一 `DesktopId` 只允许一个活动传输，不做跨传输隐式回退 |
| [DesktopAcceptance.cs](DesktopAcceptance.cs) · [DeliveryManifest.cs](DeliveryManifest.cs) · [DeliveryManifestBuilder.cs](DeliveryManifestBuilder.cs) · [DeliveryFactCollector.cs](DeliveryFactCollector.cs) | 两段式验收判定与交付清单采集/自检链 | 拒绝旧进程宣称新构建完成 |
| [Browser/](Browser/) | 外部 smoke 计划（`BrowserSmokePlan`）、外部验收会话与驱动策略适配 | 未执行 ≠ 通过 |
