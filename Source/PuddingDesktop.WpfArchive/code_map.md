# PuddingDesktop.WpfArchive 代码地图

> 上级索引：[Source](../code_map.md) · 定位：旧 WPF 桌面验证基线；**不进入 WinUI 产品进程**，其中无 UI 的启动器、进程监督、引导控制面与浏览器桥接源文件由 [`PuddingDesktop`](../PuddingDesktop/code_map.md) 链接编译复用。

## 目录结构

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| [Hosting/](Hosting/) | Desktop ↔ Core 应用协调状态机（供 WinUI 链接复用） | [DesktopApplicationCoordinator.cs](Hosting/DesktopApplicationCoordinator.cs) |
| [Core/](Core/) | Core 可执行文件解析、子进程监督、健康检查与 `PUDDING_DESKTOP_STARTING` 进度租约 | [CoreProcessSupervisor.cs](Core/CoreProcessSupervisor.cs) · [CoreExecutableResolver.cs](Core/CoreExecutableResolver.cs) |
| [Runtime/](Runtime/) | 异常退出恢复、退避熔断与重启策略 | [DesktopRuntimeOrchestrator.cs](Runtime/DesktopRuntimeOrchestrator.cs) · [CoreRestartPolicy.cs](Runtime/CoreRestartPolicy.cs) |
| [Bootstrap/](Bootstrap/) | 本机回环 ControlToken 控制面与旧部署信号协议、[部署文件同步](Bootstrap/PuddingBuildOutputSync.cs) | [DesktopBootstrapHttpEndpoint.cs](Bootstrap/DesktopBootstrapHttpEndpoint.cs) · [DesktopBootstrapSignalService.cs](Bootstrap/DesktopBootstrapSignalService.cs) |
| [Browser/](Browser/) | 浏览器桥接命令适配、执行路由与工作区控制器 | [BrowserWorkspaceController.cs](Browser/BrowserWorkspaceController.cs) · [BrowserBridgeCommandAdapter.cs](Browser/BrowserBridgeCommandAdapter.cs) |
| [Configuration/](Configuration/) · [Storage/](Storage/) · [Diagnostics/](Diagnostics/) · [Debug/](Debug/) | `desktop.json` 配置、本地存储、诊断与开发调试路由 | [系统配置](../Pudding.Config.Contracts/code_map.md) · [存储维护 DTO](../Pudding.Storage.Contracts/code_map.md) |
| [Views/](Views/) · [ViewModels/](ViewModels/) · [Theming/](Theming/) | 旧 WPF UI 视图与主题（仅基线留存，不迁入 WinUI） | — |
