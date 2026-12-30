# PuddingHost 代码地图

> 上级索引：[Source](../code_map.md) · 定位：Core 组合根，装配 ASP.NET Core 宿主、桌面子进程协议、Browser Bridge、外部渠道连接器与存储维护服务。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `Hosting/` | 宿主启动初始化、DataRoot 租约、就绪探针、能力通道接线与维护后台服务 | [Hosting/code_map.md](Hosting/code_map.md) |
| 浏览器桥接 | Core ↔ Desktop 浏览器桥接、命令代理与传输路由 | [BrowserBridge/code_map.md](../PuddingStudio.Api/BrowserBridge/code_map.md) |
| `Services/` | 渠道接线、定时调度、配置热重载与插件订阅源 | [Services/code_map.md](Services/code_map.md) |
| 实时桌面 | 单窗口实时桌面助手 S5/M2/M3 宿主适配器（`computer_snapshot`/`computer_act`、ToolApproval、`ResponsesLlmGateway`、复用 `RealtimeAsrSession` 的双向会话通道、Shell 接管/全局快捷键上报、费用上限与默认关闭开关） | [RealtimeDesktop/code_map.md](../PuddingStudio.Api/RealtimeDesktop/code_map.md) |

[金融工具](Tools/Finance/) 由宿主扫描，整组共享[必盈客户端](../PuddingFinance/Biying/BiyingFinanceRuntime.cs)。桌面输入、文件索引和插件进程工厂在[工具装配](Extensions/PuddingServiceCollectionExtensions.Runtime.cs)中注册。

[Linux 字面量筛选](Tools/LinuxLiteralFileFilter.cs) 由 [Runtime 装配入口](Extensions/PuddingServiceCollectionExtensions.Runtime.cs) 按平台注册，托管匹配保留在 Runtime。

## 分布式执行

- [注册](../PuddingNode.Application/DistributedNodeServices.cs) 按启动开关装配独立节点监听。[CLI 运行桥](../PuddingPlatform/Services/Studio/StudioCliRuntime.cs) 解析任务覆盖和智能体绑定，未绑定时使用本机驱动。[工具路由](../PuddingTools.Routing/code_map.md) 在审批通过后按[执行位置表](../PuddingCore/Tools/ToolExecutionLocality.cs)处理工作区操作。选中远端后不回退本机。
- [管理 API](../PuddingStudio.Api/Controllers/DistributedNodesController.cs) 校验工作区成员与管理员身份，按角色返回节点清单并审计写操作。节点详情、探测、操作查询与取消、审计查询和节点 SSE 限管理员使用。见[运行手册](../../Docs/13_runbooks/分布式执行节点控制面.md)。

## 其他目录入口

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| [Connectors/](../Pudding.Connectors/) | 通用连接器与渠道接入 | [FeishuConnector.cs](../PuddingStudio.Api/Connectors/FeishuConnector.cs) · [SlackConnector.cs](../Pudding.DeviceIntegration/Slack/SlackConnector.cs) |
| [平台 API](../PuddingPlatform.Api/code_map.md) | 管理端和外部接口、认证、中间件 | [应用部件注册](Hosting/PuddingApplicationHost.cs) |
| [Controllers/](../PuddingStudio.Api/Controllers/) | Studio 控制与桥接 HTTP 端点 | 旧局域网直连另见 [独立适配器](../Pudding.Legacy.P2P/code_map.md) |
| [Extensions/](Extensions/) | [组合根](Extensions/PuddingServiceCollectionExtensions.cs) · [平台](Extensions/PuddingServiceCollectionExtensions.Platform.cs) · [运行时](Extensions/PuddingServiceCollectionExtensions.Runtime.cs) | 各域自注册，按启动配置筛选应用托管服务 |
| [Storage/](../PuddingPlatform.Maintenance/Services/StorageManagement/) | Core 在线存储维护服务与派生目标清理（ADR-076） | [StorageMaintenanceService.cs](../PuddingPlatform.Maintenance/Services/StorageManagement/StorageMaintenanceService.cs) |
| [ToolPackages/](ToolPackages/) | 产品内置工具包与预设清单 | 目录内清单 |
| [工具](Tools/) · [凭据](Secrets/) · [设备适配](../Pudding.DeviceIntegration/code_map.md) | 专用工具与凭据加载，装配截屏与家居适配器 | [桌面工具包](ToolPackages/computer.json) 通过 [ComputerStepTool](Tools/ComputerStepTool.cs) 复用观察结果发布路径 |
| [Config/](Config/) · [default-data/](default-data/) · [Prompts/](Prompts/) | 默认配置与预置模板资源 | — |

## 关键不变量

- [HTTP 管道](Extensions/PuddingWebApplicationExtensions.cs) 对成功与错误响应统一设置安全头。管理端生产环境默认同源，跨域只接受显式配置的来源。仅 Development 可使用 [Fake LLM](../PuddingStudio.Api/Controllers/FakeLlmController.cs)。
- **就绪契约**：DesktopChild 模式下每 5 秒发送 `PUDDING_DESKTOP_STARTING`，全部 `IHostedService.StartAsync` 返回后才发 `PUDDING_DESKTOP_READY`；`/health/ready` 不可省。
- **单实例租约**：Console 与 DesktopChild 共用 `PuddingDataRootLease`（`.pudding-host.lock`），禁止删锁绕过互斥。
- **实时桌面默认关闭**：`RealtimeDesktopAgent:Enabled` 缺省 `false`，未显式开启时零窗口观察、审批或模型调用。
