# PuddingHost / Hosting 代码地图

> 上级索引：[PuddingHost](../code_map.md) · 定位：Core 应用宿主构建、数据目录租约、桌面子进程控制面与后台索引维护服务。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [PuddingApplicationHost.cs](PuddingApplicationHost.cs) · [PuddingApplicationInitializer.cs](PuddingApplicationInitializer.cs) | Core 应用组合根与初始化流程 | 统一承载 Console / DesktopChild 两种模式。默认 Bearer，仅带下载票据的指定 GET 切换认证方案 |
| [资源哨兵](WorktreeGarbageCollectorWorker.cs) · [桌面预演](DesktopLifecycleEndpointExtensions.cs) | 工作树、CLI 会话、PTC 旧包与缓存后台维护 | 桌面认证后只能预演。定时服务在进入硬告警时提前巡检，保留期和锁检查不变 |
| [模型出站策略](ModelOutboundRuntime.cs) | 配置预检与模型连接池共用宿主网络信息 | 合并 Core、Bootstrap、Guardian 与可重绑的 MCP 监听端口，内网及本机模型强制直连。仅 Development 允许本机 Fake LLM 端口例外 |
| [本机 MCP](LocalMcpService.cs) · [监听设置写盘](LocalMcpSettingsStore.cs) | 独立 IPv4 服务与 [Hub 组件](../../PuddingMcpHub/code_map.md) 装配 | `Pudding:LocalMcp` 默认监听 127.0.0.1:10596。仅运行中可经 `ILocalHubSettings.UpdateEndpointAsync` 一起重绑并保存 BindAddress、Port，失败时恢复原监听 |
| [PuddingHostOptions.cs](PuddingHostOptions.cs) · [PuddingHostOptionsFactory.cs](PuddingHostOptionsFactory.cs) · [PuddingHostMode.cs](PuddingHostMode.cs) | 宿主启动参数、模式枚举与选项工厂 | — |
| [PuddingHostProfile.cs](PuddingHostProfile.cs) | `Pudding:Profile` 控制应用后台服务，默认 `FullDesktopChild` 保留模块开关 | `CoreApiOnly` 仅保留凭据启动校验，`HeadlessLinux` 关闭开发态信号文件监听。均保留 HTTP 宿主与父进程监督 |
| [PuddingServerAddressAccessor.cs](PuddingServerAddressAccessor.cs) · [PuddingControllerAddressRewriteHandler.cs](PuddingControllerAddressRewriteHandler.cs) | 捕获 Core 本机监听地址，路由工作台内部请求 | 只向当前 Core 已绑定的回环源逐请求转交已验证的登录身份 |
| [PuddingDataRootBootstrapper.cs](PuddingDataRootBootstrapper.cs) · [PuddingDataRootLease.cs](PuddingDataRootLease.cs) | DataRoot 引导与 `.pudding-host.lock` 文件句柄租约 | 防止两个 Core 同时写同一 SQLite 库 |
| [控制端点](DesktopLifecycleEndpointExtensions.cs) · [令牌校验](../../PuddingStudio.Api/BrowserBridge/DesktopControlTokenValidator.cs) · [父进程](DesktopParentProcessMonitor.cs) | 本机控制面与父进程监控 | 令牌仅读配置文件，不进环境变量或回显 |
| [DesktopCapabilityChannelWiring.cs](DesktopCapabilityChannelWiring.cs) · [ConnectedDesktopCallContextFactory.cs](../../PuddingBrowser.Bridge/ConnectedDesktopCallContextFactory.cs) | Desktop ↔ Core gRPC 能力通道装配 | 启用前须通过 preflight 校验 |
| [StartupPhaseTracker.cs](StartupPhaseTracker.cs) · [StartupConfigurationAudit.cs](StartupConfigurationAudit.cs) | 启动阶段 `[StartupPhase]` 追踪与配置审计 | Desktop 启动状态面板直接消费其阶段日志 |
| [CodeIndexMaintenanceHostedService.cs](CodeIndexMaintenanceHostedService.cs) · [FullTextIndexMaintenanceHostedService.cs](FullTextIndexMaintenanceHostedService.cs) | 代码索引与全文索引后台供给及维护 | 配合 `LuceneFullTextIndexSupplyCompositionFactory` |
| [ConnectorHostLifecycleService.cs](ConnectorHostLifecycleService.cs) · [BackgroundMaintenanceShutdownHostedService.cs](BackgroundMaintenanceShutdownHostedService.cs) | 连接器与后台维护的受控启停生命周期 | — |
