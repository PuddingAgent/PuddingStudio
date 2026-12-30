---
title: PuddingStudio 产品终局与分期路线规划（#499）
author: default.global_general-assistant.87f0a1726cb543f7a969d3448fcd6c59
date: 2026-12-29
last_reviewed: 2026-12-30
status: active
description: "确立 PuddingStudio 的产品终局目标与分期演进路线（U1-U8 已由用户 2026-12-29 22:00 拍板定稿，待终审规划正文后再拆实施卡）：Core 为唯一业务与数据真源，Web UI 为全端统一业务界面，桌面壳严格收敛为「Windows 专属启动器 + 浏览器模块」；同步界定基于浏览器扩展的两条远期分叉、远期独立 VM 与可选 Docker 容器执行环境（衔接 #500）、Linux 开发测试路线，以及六项跨期产品体验与可持续性设计原则（2026-12-30 补充）。"
categories: [docs, features]
tags: [pudding-studio, product-roadmap, desktop-shell, web-first, browser-module, browser-extension, multi-client, linux-dev, execution-vm, architecture, product-ux]
related_docs:
  - Docs/12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md
  - Docs/07_architecture/PuddingAgent产品定位与架构基线-2026-11-30.md
  - Docs/00_changelog/2026Year/11/2026-11-30-产品定位基线文档与工程盘点.md
  - Docs/00_changelog/2026Year/12/2026-12-11-PuddingStudio产品架构演进方案.md
  - Docs/12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md
  - Docs/12_features/2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md
  - Docs/12_features/2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md
  - Docs/12_features/2026-12-28-任务管理体验全面改进方案-v7.5.0实测.md
  - Docs/12_features/2026-12-29-Git控制台增强方案.md
  - Docs/12_features/2026-12-29-Worktree复用池-构建缓存与SSD写放大治理方案.md
  - Docs/12_features/2026-12-30-单机产品体验打磨与富媒体协作规划方案.md
  - Docs/12_features/2026-12-29-制品库上移Web端方案.md
  - Docs/12_features/2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md
  - Docs/12_features/2026-12-29-出站地址安全策略改造方案.md
related_files:
  - Source/PuddingDesktop/PuddingDesktop.csproj
  - Source/PuddingDesktop/MainWindow.xaml
  - Source/PuddingDesktop/MainWindow.xaml.cs
  - Source/PuddingDesktop/Hosting/DesktopApplicationCoordinator.cs
  - Source/PuddingDesktop/Hosting/DesktopApplicationCoordinator.Capability.cs
  - Source/PuddingDesktop/Hosting/DesktopApplicationCoordinator.Guardian.cs
  - Source/PuddingDesktop/Hosting/RealtimeDesktopShellMonitor.cs
  - Source/PuddingDesktop/PanelImageBridge.cs
  - Source/PuddingDesktop.Foundation/PanelCraftStore.cs
  - Source/PuddingDesktop.Foundation/PanelAnnotation.cs
  - Source/PuddingDesktop.Foundation/PanelCanvasDocument.cs
  - Source/PuddingDesktop.Foundation/PanelCanvasFeed.cs
  - Source/PuddingDesktop.Foundation/PanelImageSource.cs
  - Source/PuddingDesktop.Foundation/PanelMarkRetention.cs
  - Source/PuddingDesktop.Foundation/PanelAnnotationSnapshotWriter.cs
  - Source/PuddingDesktop.Foundation/StartupPanelPresenter.cs
  - Source/PuddingDesktop.Foundation/ToolWorkspaceTabs.cs
  - Source/PuddingDesktop.Foundation/ToolAvailabilityCatalog.cs
  - Source/PuddingDesktop.Foundation/ShellFolderPickerProtocol.cs
  - Source/PuddingDesktop.Foundation/ShellFileLaunch.cs
  - Source/PuddingDesktop.CapabilityHost/WinUiShellFacilities.cs
  - Source/PuddingDesktop.Guardian/GuardianController.cs
  - Source/PuddingBrowser.AgentTools/RenderPanelTool.cs
  - Source/PuddingBrowser.AgentTools/PanelInspectTools.cs
  - Source/PuddingBrowser.AgentTools/BrowserExtensionTool.cs
  - Source/PuddingBrowser.Extension/ExtensionBridge.cs
  - Source/PuddingBrowser.Extension/SharedTab.cs
  - Source/PuddingBrowser.Extension/chromium/manifest.json
  - Source/PuddingBrowser.Extension/chromium/worker.js
  - Source/PuddingBrowser.Extension/chromium/page.js
  - Source/PuddingStudio.Api/BrowserBridge/DesktopBrowserBridgeEndpointExtensions.cs
  - Source/PuddingPlatform.Api/Controllers/Api/PanelCanvasApiController.cs
  - Source/Pudding.Config.Contracts/PuddingDataPaths.cs
  - Source/PuddingPlatformAdmin/src/pages/chat/integration/shellBridge.ts
  - Source/PuddingPlatformAdmin/src/pages/chat/integration/folderPicker.ts
  - Source/PuddingPlatformAdmin/src/pages/chat/panel/AnnotationEditor.tsx
slug: features-puddingstudio-product-endgame-and-roadmap-499-2026-12-29
draft: false
---

# PuddingStudio 产品终局与分期路线规划（#499）

> **关联任务卡**：**#499**（`47859d4d7776478da885aba9fcfba1b5`，P1 · 规划）
> **定稿状态**：**U1–U8（2026-12-29 22:00）与 U9（2026-12-30 23:05 战略优先级校准）已全部由用户拍板定稿**：单机一键启动愉悦体验优先，近期聚焦产品打磨与代码层低耦合重构；多设备控制面/工作节点分离开发与 Docker 容器沙箱降为低优远期储备（并非否决）。顶层总入口见 [PuddingStudio 总体规划总纲（#554）](2026-12-30-PuddingStudio总体规划-总纲.md)。
>
> **用户关键原话与口径基线**（2026-12-29 21:35–22:00）：
> - 「把制品库移动到 Web 端实现，这样远程访问的时候也可以正常工作。」
> - 「这样，shell 就是一个纯粹的启动器了，除了浏览器模块。」
> - 「shell 可以继续保留，因为目前的浏览器模块还需要。后续，我们已经实现了基于浏览器扩展的浏览器控制，后续我们可以抛弃 WPF 的 shell 壳子。或者将浏览器模块单独剥离出来，作为一个独立的启动程序。」
> - 「远期的方向是：会将你们放到一个虚拟机（Windows 或 Linux）上跑，你们会有一个独立的开发环境。同时，我们还需要规划是否支持 docker 容器（作为每个智能体的 sandbox），虽然感觉，这种摩擦会很大，这是可选的。」
> - 「桌面壳只承载 Windows 下的启动器的角色」「后期，我们要增加 Linux 环境下的测试和开发」「8（存量数据迁移）直接丢弃即可」。

---

## 一、产品终局形态定义（近期终局 + 远期演进方向）

### 1.1 一句话近期终局原则（本期路线 P0–P4 终点）

**Core 是唯一业务与数据真源，Web UI 是全端唯一业务交互工作台，桌面壳（`PuddingDesktop.exe`）严格收敛为「Windows 专属启动器 + 浏览器模块」，零本地业务 UI、零本地业务存储。**

```mermaid
flowchart TB
    subgraph Clients["多端统一业务入口（Web-First，零本地业务孤岛）"]
        W1["本机桌面主工作台\n(PuddingDesktop 内嵌 WebView2)"]
        W2["局域网 / 远程桌面浏览器\n(Chrome / Edge / Safari)"]
        W3["手机浏览器\n(响应式移动端 Web UI)"]
    end

    subgraph Shell["Windows 专属桌面壳：PuddingDesktop.exe（只保留两件事）"]
        L["1. Windows 专属启动器\n单实例 / 托盘 / Core 子进程监督\nGuardian 守护交接 / 启动状态与最小自救面板"]
        B["2. 浏览器模块（当前必需）\n人机共视 WebView2 浏览器容器\n人工接管 / PageVersion 权威 / 能力通道桥接"]
    end

    subgraph Core["独立 ASP.NET Core 后端：PuddingAgent（跨平台唯一真源）"]
        API["统一鉴权 API + 多用户 RBAC\n(零匿名接口)"]
        BIZ["全部业务域\nChat / 任务 / 工作流 / 事件 / 记忆\nGit & GitHub / 文件 / 交付物 / 制品库 / 交互画布"]
        BR["BrowserBridge / 扩展桥接\n驱动本机桌面浏览器或 Chrome/Edge 扩展"]
        DB["SQLite + 工作区文件存储\n(唯一持久化真源)"]
    end

    W1 -->|"Loopback HTTP/HTTPS + JWT"| API
    W2 -->|"LAN/Remote HTTPS + JWT"| API
    W3 -->|"Mobile HTTPS + JWT"| API
    L -->|"--desktop-child 进程监督 + 内部控制面"| Core
    B <-->|"认证 WebSocket / gRPC 能力通道"| BR
    API --> BIZ --> DB
```

### 1.2 三层不可突破的近期终局边界

| 层级 | 终局必须承担 | 终局严禁承担 |
|---|---|---|
| **Core（`PuddingAgent` / `PuddingHost` / `PuddingPlatform` / `PuddingRuntime`）** | 全部业务状态机、数据持久化、文件/Git/知识库/制品库/画布真相、多用户 RBAC、事件与工作流调度、LLM 与外部 CLI 编排、Web UI 静态资源托管（`wwwroot/admin`）、浏览器工具路由 | 不依赖 WinUI/WPF 控件，不假设 Windows 桌面壳一定存在（无桌面壳时仍可作为 7×24 Linux/Windows Headless 服务运行） |
| **Web UI（`PuddingPlatformAdmin`）** | **100% 业务界面**：对话、任务、工作流、文件、Git/GitHub、知识库、交付物、**制品库**、**交互画布与标注**、终端/运行日志与诊断视图、权限与多用户管理；通过响应式与能力检测自动适配本机桌面、远程桌面浏览器与手机 | 不复制 Core 业务状态机；不把只有 Windows 壳才有的能力当成主路径前提 |
| **Windows 桌面壳（`PuddingDesktop.exe` + `Guardian` + `ExitObserver`）** | ① **Windows 专属启动器**：单实例激活、系统托盘与关闭策略、拉起/监督独立 Core 子进程、与独立 `Guardian` 交接部署与回滚、Core 未就绪/故障时的本地最小自救界面（启动面板 + 最小运行中心 + 启动设置）；② **主工作台 WebView2 宿主**：承载 Web UI；③ **浏览器模块**：独立的第三方网页 WebView2 浏览器容器、人工接管开关、Cookie 隔离及与 Core 的跨进程能力通道 | **不再持有任何业务数据存储**（如本地 `{DataRoot}/crafts`、`{DataRoot}/panels/*.annotations.json`）；**不再维护第二套原生业务 UI**（制品库列表、交互画布工具栏、本地文件预览、文档预览外包装、通用多工具工作区容器）；**不将实时桌面助手 / Computer 自动化纳入正式模块（见 U4）** |

### 1.3 远期双维演进方向（候选分叉与方向，不作本期实现承诺）

为避免本期过度设计、又确保本期架构不给远期设路障，将远期演进拆为两个正交维度明确定义：

1. **维度 A · 桌面壳的远期分叉（等浏览器扩展控制成熟后择一）**：
   - **分叉 (a) 抛弃 WinUI/WPF 桌面壳**：业务 100% 在普通浏览器访问 Web UI，浏览器自动化交由 Chrome/Edge 扩展承担，Core 以系统服务（Windows Service / Linux systemd）+ 无 UI Guardian 运行；
   - **分叉 (b) 将浏览器模块剥离为独立启动程序（独立 exe，如 `PuddingBrowserHost.exe`）**：Windows 壳不再承重主工作台和复杂外壳，浏览器自动化模块作为独立按需启动的可执行程序向 Core 注册能力节点。
   - *详细前置条件、现有扩展源码核盘与本期预留解耦口子见第三节 §3.5–§3.6。*
2. **维度 B · 执行环境的远期方向（智能体上独立 VM + Linux 开发测试 + 可选容器沙箱）**：
   - **主方向**：将智能体迁移至**独立虚拟机（Windows 或 Linux VM）**运行，拥有独立开发环境（自己的仓库克隆/worktree、构建、测试、工具链），与用户日常本机彻底解耦；
   - **中期铺垫（U3 拍板补充）**：增加 **Linux 环境下的测试和开发**能力（Core、后端/前端测试、CLI 代理在 Linux 稳定运行）；
   - **可选评估项**：**Docker 容器作为每智能体 sandbox**（摩擦较大，作可选评估，深度设计见独立专项 [#500 方案](2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md)）。
   - *详细评估依据、轻量替代、本期预留口子与 U9 待拍板项见第五节。*

### 1.4 为什么必须立刻收口（基于当前仓库代码实证）

虽然 2026-09-29 的 [Shell / Web / Core ADR](ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md) 已裁定「WinUI 只承当 Shell，业务界面保留 Web」，但 2026-10 月期间为快速交付交互画布、标注、制品库与右侧工具区，桌面侧再次长出大量本地业务代码与独立存储：

- `Source/PuddingDesktop/MainWindow.xaml.cs` 已膨胀至 **3,697 行**（物理行，含空行与注释；不含空行约 3,373 行），其中**超过 60%（~2,250 行）属于业务 UI 与本地业务状态**（交互画布、标注轮询、制品库 XAML 卡片、本地文件预览、通用多品类工具工作区），而非启动器或浏览器。
- `Source/PuddingDesktop.Foundation`（26 个文件，物理行 **5,202 行** / 有效行 4,744 行）中，**约 65%（11 个文件，~3,384 行）属于本地制品库与交互画布/标注业务**。
- 这些本地模块直接读写本机 `{DataRoot}/crafts` 与 `{DataRoot}/panels`，**绕过了工作区边界、多用户 RBAC 与 HTTP API**，不仅使远程浏览器和手机成为残缺端，也直接阻塞了后续 Core 上 Linux/独立 VM 的演进路径。

---

## 二、桌面壳现有模块逐项归属核盘

> **统计口径说明**：以下行数均基于 2026-12-29 当前 `master` 分支实测**物理总行数**。

### 2.1 `MainWindow.xaml`（776 行）与 `MainWindow.xaml.cs`（3,697 行）内部解剖

| 功能区块 | 代码位置（实测行段） | 约占行数 | 终局归属 | 处置路径（按 U1–U8 已拍板） |
|---|---|---:|---|---|
| 启动状态面板（13 阶段状态机呈现、重试/取消/看原始报错） | `xaml` L277–L398；`cs` L184–L598 | ~540 | **留本地（启动器）** | 保留；Core 未就绪或故障时不可替代 |
| 最小运行中心（Core 启停/重启/原始日志）与启动设置（DataRoot/CorePath/Port/Tray/Theme） | `xaml` L572–L648；`cs` L599–L633, L3067–L3087, L3189–L3476 | ~560 | **留本地（启动器，精简）** | **U7=A**：仅保留故障自救必需项；CPU/内存曲线与高级诊断收口至 Web `/diagnostics` 与 `/runtime-management` |
| 主工作台 WebView2 宿主、外观同步与窗口关闭/托盘生命周期 | `cs` L1–L183, L2852–L2942, L3313–L3476 | ~450 | **留本地（启动器）** | 保留；移除 `pudding.docPanel.opened` / `pudding.composer.insert` 等退场桥接 |
| Agent 浏览器工具栏、WebView2 表面宿主与多页签同步 | `xaml` L465–L515, L558；`cs` L2943–L3188 | ~350 | **留本地（浏览器模块）** | **U1=A**：解耦为独立「Agent 浏览器」滑出/停靠面板控件，脱离多品类工具区框架 |
| 交互画布（`Panel`）渲染、2 秒轮询、5 图元标注工具栏、烧录入聊、导出 HTML | `cs` L990–L1931 | **~940** | **上 Web（P2）→ 退场** | 全部迁至 Web 端画布/标注视图；彻底拆除桌面轮询与本地文件侧信道（**U8：不迁历史**） |
| 制品库（`Artifact`）原生 XAML 列表、卡片、保存、重命名、删除、再加工、资源管理器定位 | `cs` L1932–L2415 | **~485** | **上 Web（P1 / #498）→ 退场** | 迁至服务端存储 + Web `/crafts` 页面；**U8：不迁历史，直接启用新库**；P3 彻底移除壳入口 |
| 通用多品类工具工作区外壳（Home 入口卡、6 类 Tab 管理、拆分/遮罩/自动展开/Deferred 占位） | `xaml` L400–L464, L516–L571；`cs` L634–L929, L2524–L2851 | **~660** | **彻底退场（P3）** | **U1=A**：右侧只剩纯浏览器面板，拆除全部多品类 Tab 注册与 Home 卡片 |
| 本地文件预览（`Output`）与文档预览壳层（`Document` 加载 `/doc-preview`） | `cs` L930–L989, L2416–L2523, L2629–L2697 | **~240** | **上 Web / 退场（P3）** | 文档阅读归 Web 中央并排副栏；本地文件预览归 Web 文件抽屉/交付物预览 |

> **量化结论**：完成 P1–P3 收口后，`MainWindow.xaml.cs` 可从 **3,697 行压减至约 1,250–1,450 行**（并拆分为 `StartupView` + `BrowserDrawer`），缩减 **>60%** 维护面，且不再持有任何业务数据读写逻辑。

### 2.2 `Source/PuddingDesktop*` 全工程逐项归属判定表

#### A. `Source/PuddingDesktop`（WinUI 3 主进程，18 文件）

| 模块 / 文件 | 物理行数 | 当前职责 | 终局归属 | 说明与演进阶段 |
|---|---:|---|---|---|
| `App.xaml` / `App.xaml.cs` / `app.manifest` | 170 | 单实例激活、UI 线程调度、DPI/长路径声明、诊断心跳 | **留本地（启动器）** | 长期保留（Windows 专属） |
| `DesktopIcon.cs` / `DesktopTrayIcon.cs` | 156 | 系统托盘图标、气泡通知、右键菜单、Windows 注销退出 | **留本地（启动器）** | 长期保留 |
| `Hosting/DesktopApplicationCoordinator.cs` | 1,067 | Core 子进程启动/健康检测/监督与运行状态机 | **留本地（启动器）** | 长期保留；P4 剥离 `WpfArchive\Debug` 开发代理依赖 |
| `Hosting/DesktopApplicationCoordinator.Guardian.cs` + `GuardianAdoptionPlan.cs` + `GuardianLaunchPlan.cs` | 345 | Guardian 所有权交接、安装身份校验与受控退出转发 | **留本地（启动器）** | 长期保留 |
| `Hosting/DesktopApplicationCoordinator.Capability.cs` | 426 | 浏览器能力通道接线与页面生命周期桥 | **留本地（浏览器模块）** | 保留浏览器部分；P2–P3 移除文档/画布推送旧分支 |
| `Hosting/RealtimeDesktopShellMonitor.cs` | 311 | M3 单窗口实时桌面助手只读接管上报 + `Ctrl+Shift+S` 全局停止热键（默认关闭） | **不纳入壳正式模块（U4 拍板）** | 保持默认关闭的可选本机扩展边界，远期独立进程化，不得向壳核心反向耦合 |
| `PanelImageBridge.cs` | 88 | 为画布 WebView2 提供 `pudding-image://` 本地图片通道 | **退场（P2）** | 改走鉴权 HTTP API + `usePrivateImage`，彻底移除 |
| `ToolTabItem.cs` | 58 | 多品类工具区标签条 VM | **退场/改写（P3）** | 拆除多品类 Tab，改为极简浏览器页签条 VM |
| `SplitterHandle.cs` | 30 | 主工作台与右侧面板拖拽分隔条 | **留本地（浏览器模块）** | 保留用于调节主工作台与 Agent 浏览器分栏宽度 |
| `GuardianTestAssembly.cs` / `PuddingDesktop.csproj` | 116 | 测试可见性与 `EnforceShellBoundary` 构建期护栏 + 打包 | **留本地（启动器）** | P4 收紧 `EnforceShellBoundary` 并解除 `WpfArchive` 链接 |

#### B. `Source/PuddingDesktop.Foundation`（纯 BCL 桌面基础层，26 文件）

| 模块 / 文件 | 物理行数 | 当前职责 | 终局归属 | 说明与演进阶段 |
|---|---:|---|---|---|
| `PanelCraftStore.cs` | 741 | 本地 `{DataRoot}/crafts` 制品存储、血缘与回收站 | **上 Web（P1 / #498）→ 退场** | 纯模型/血缘抽至 `PuddingCrafts.Contracts`；**U8 不做存量迁移**，本地读写随 P1 直接退场 |
| `PanelAnnotation.cs` | 897 | 5 图元标注校验、0–999 坐标归一化与 Seedream 提示词生成 | **上 Web（P1–P2）→ 退场** | 契约移入共享组件，前端 TS 统一实现 5 图元标注层 |
| `PanelCanvasDocument.cs` | 574 | 嵌入式 HTML 画布包装器与注入式 JS 标注脚本 | **上 Web（P2）→ 退场** | Web 端 `SandboxedHtml` + React 标注层替代 |
| `PanelCanvasFeed.cs` | 229 | 轮询 Core `GET /api/panels/{id}` 快照解析 | **退场（P2）** | Web 端直连服务端 API / SSE 实时推送 |
| `PanelImageSource.cs` | 210 | `pudding-image://` 本地图片路径白名单与安全校验 | **退场（P2）** | 随 `PanelImageBridge` 一并退场 |
| `PanelMarkRetention.cs` | 194 | 本机烧录标注图 JPEG 留存与 `.used` sidecar 清理 | **上 Web（P2）→ 退场** | 标注烧录图改由 Web 上传 `vision-artifacts` 统一管理 |
| `PanelAnnotationSnapshotWriter.cs` | 165 | 桌面→Core 落盘 `{DataRoot}/panels/panel-{id}.annotations.json` 侧信道 | **上 Web（P2）→ 退场** | 改为受鉴权 HTTP API 写回服务端 `IPanelCanvasStore` |
| `PanelCanvasRestore.cs` / `PanelCanvasState.cs` / `PanelCanvasTheme.cs` | 286 | 画布回放脚本、轮询状态解析、画布主题变量 | **上 Web（P2）→ 退场** | 全部由 Web React 组件与主题变量原生承接 |
| `ToolWorkspaceTabs.cs` / `ToolWorkspaceLayout.cs` / `ToolAvailabilityCatalog.cs` | 493 | 多品类工具区 Tab 注册表、布局持久化、6 类工具可用性目录 | **彻底退场（P3）** | **U1=A**：移除多品类工作区外壳与 `Terminal=Deferred` 占位目录 |
| `ShellFileLaunch.cs` | 68 | `SelectCraft`（资源管理器定位制品）+ `OpenPickedFile`（本地打开选中文件，#466 N-M02） | **分期退场（P1 + P3）** | **U3=A**：`SelectCraft` 随 P1 退场；`OpenPickedFile` 在 P3 移除 Output Tab 前保留安全防线，P3 整体退场 |
| `ShellFolderPickerProtocol.cs` / `ShellFolderPickerBridge.cs` | 204 | 主工作台 WebView2 ↔ 原生 Windows 文件夹选择框安全桥 | **留本地（极薄增强，U3=A）** | 仅保留此极薄桥接；远程/非 Windows 自动降级服务端目录树 |
| `StartupPanelPresenter.cs` / `StartupPhaseActivity.cs` | 627 | 13 阶段启动面板文案/步骤条/错误翻译与 Core 日志阶段解析 | **留本地（启动器）** | 长期保留 |
| `SkeletonSettingsStore.cs` / `WorkbenchAppearance.cs` / `ShellLayout.cs` | 192 | 壳外观持久化、明暗主题映射与窗口尺寸护栏 | **留本地（启动器）** | 长期保留 |
| `Design/DesignTokens.cs` / `ThemeResourceAudit.cs` / `XamlLiteralLint.cs` | 352 | WinUI 壳字体/圆角/主题色编译测试门禁 | **留本地（启动器）** | 长期保留 |
| `RealtimeShellGuard.cs` | 100 | 实时桌面助手防误报接管纯规则过滤器 | **不纳入壳正式模块（U4）** | 与 `RealtimeDesktopShellMonitor.cs` 同归可选外挂边界 |

#### C. 其他 `PuddingDesktop.*` 配套组件与 `WpfArchive` 链接文件

| 工程 / 目录 | 文件数 / 行数 | 当前职责 | 终局归属 | 说明与演进阶段 |
|---|---:|---|---|---|
| `PuddingDesktop.Guardian` | 10 文件 / 1,268 行 | 独立 BCL 守护进程：隔离构建、健康探针、程序集回滚 | **留本地（启动器守护）** | 长期保留；P4b/P5 扩展无 UI Headless Core-Only 模式以支持 Linux |
| `PuddingDesktop.ExitObserver` | 2 文件 / 40 行 | 独立进程退出观测器 | **留本地（启动器观测）** | 长期保留 |
| `PuddingDesktop.Diagnostics` | 2 文件 / 184 行 | 零依赖运行现场日志（`DesktopRunJournal`） | **留本地（启动器观测）** | 长期保留 |
| `PuddingDesktop.CapabilityHost` | 4 文件 / 337 行 | WinUI `DispatcherQueue`、托盘通知、系统对话框/剪贴板包装 | **留本地（浏览器与壳设施）** | 长期保留，P3–P4 精简冗余包装 |
| `PuddingDesktop.WpfArchive`（**被 WinUI 链接编译部分**） | 66 文件 / 10,716 行 | `Core`(1,054) / `Configuration`(386) / `Bootstrap`(2,215) / `Runtime`(941) / `Diagnostics`(34) / `Hosting`(68) / `Browser`(4,730) / `Debug`(1,288) | **P4 拆分扶正 + 清理** | 拆为独立无 UI 工程 **`PuddingDesktop.Launcher`** 与 **`PuddingDesktop.BrowserBridge`**（为远期浏览器独立启动程序打好编译期解耦口子），清理 `Debug` 旧代理与 ~7,484 行旧 WPF XAML/VM 残骸 |

---

## 三、「浏览器模块」的准确边界、扩展实证核盘与远期分叉

### 3.1 浏览器生态全景分层图

```mermaid
flowchart LR
    subgraph CoreSide["Core 侧（跨平台，留在后端）"]
        AT["PuddingBrowser.AgentTools\n8项浏览器工具 + browser_extension\n(注: RenderPanel/Inspect 须在 P2 迁出)"]
        AUTO["PuddingBrowser.Automation + Authorization\n策略 / 域名准入 / 委派编排"]
        BB["PuddingHost/BrowserBridge\nRemoteBrowserRuntime + 命令路由"]
        EXT["PuddingBrowser.Extension (261行 C#)\nExtensionBridge + SharedTab\nWS: /internal/browser-extension/v1"]
    end

    subgraph DesktopOnly["Windows 桌面壳独有（近期必须留在 PuddingDesktop）"]
        WIN["PuddingBrowser.WinUI (187行)\nWinUI 控件宿主与截图可见性检测"]
        WV2["PuddingBrowser.WebView2 (2,857行)\n持久化 Cookie/登录态 WebView2 驱动"]
        SURF["Pudding.DesktopSurface.Browser (1,573行)\n9项能力映射与 PageVersion 权威投影"]
        SVC["Pudding.DesktopService (6,556行) + DesktopConnection (3,086行)\n目标注册表 / 租约 / 操作账本 / gRPC 通道"]
        BRG["BrowserWorkspaceController + BridgeClient (4,730行)\n页面生命周期 / 人工接管 / WebSocket 桥"]
    end

    subgraph UserChrome["用户本机 Chrome / Edge"]
        CRX["PuddingStudio · 共享标签页 (v1.1.0, MV3)\nmanifest / worker.js / page.js / popup (377行)"]
    end

    subgraph Adjacent["非浏览器模块（不纳入壳正式模块，见 U4）"]
        COMP["PuddingComputer.* (~6,175行)\nOS 截屏 / UIA / 键鼠 Worker"]
        RT["PuddingRealtimeAgent + ShellMonitor\n实时桌面助手（默认关闭）"]
    end

    AT --> AUTO --> BB
    BB <-->|"认证跨进程协议"| BRG
    BB <-->|"能力通道 gRPC"| SVC
    SVC --> SURF --> WIN --> WV2
    AT --> EXT <-->|"ws://127.0.0.1:* 限时邀请码"| CRX
```

### 3.2 近期为什么「浏览器模块」必须留在桌面壳里

Web 前端页面受浏览器同源策略、`X-Frame-Options` 与 `CSP frame-ancestors` 物理限制，以下 5 项能力无法用 Web 页面替代：

1. **绕过 `iframe` 禁嵌限制加载任意第三方网站**（抖音、GitHub、飞书、SaaS 后台等）；
2. **独立于可信 Web 工作台的持久化 WebView2 Cookie/登录态隔离环境**（人机共视操作且不污染带 JWT 的工作台）；
3. **原生 CDP / DOM 级确定性操控与 `PageVersion` 绑定**（8 项 `browser_*` 工具：`context/tabs/navigate/snapshot/locate/interact/wait_for/screenshot`）；
4. **同屏一键「人工接管（Takeover）」**（登录、验证码、滑块、二次确认人工接手后无缝交还）；
5. **真实 DPR 窗口截图捕获**并自动发布为 Core 的 `vision-artifact`。

### 3.3 核盘发现的两处边界污染（须在 P2/P3 清理）

1. **`RenderPanelTool.cs` 与 `PanelInspectTools.cs` 错位寄生在 `PuddingBrowser.AgentTools` 中** → P2 交互画布上 Web 时迁出至独立画布工具模块；
2. **`ChannelDocumentCapabilitySurface.cs` 与 `ChannelPanelCapabilitySurface.cs` 挂在 `PuddingHost/BrowserBridge` 中** → P2/P3 上 Web 后改走 Web SSE/事件推送，能力通道回归纯粹的浏览器与最小壳设施。

### 3.4 实证核盘：「基于浏览器扩展的浏览器控制」现有实现程度

用户提出后续可能基于浏览器扩展抛弃桌面壳。经逐文件核盘 `Source/PuddingBrowser.Extension/`（10 文件，共 ~647 行）、`Source/PuddingBrowser.AgentTools/BrowserExtensionTool.cs`（65 行）及 `Source/PuddingStudio.Api/BrowserBridge/DesktopBrowserBridgeEndpointExtensions.cs`，真实进展如下：

- **已实现并可用的能力（v1.1.0，设计非常干净安全）**：
  - 完整 MV3 Chromium 扩展（`manifest.json` 固定扩展 ID `pkbegdgmamkhnblhfmemblkidgacplkp`，最小权限仅 `activeTab` + `scripting`，禁止无痕模式）；
  - 安全配对握手：`ExtensionBridge.Pair` 生成 2 分钟一次性 `<port>.<ticket>.<proof>` 连接码，双向证明防端口复用劫持，WebSocket 端点 `/internal/browser-extension/v1` 强校验 `127.0.0.1` 与固定 `Origin`；
  - 隔离世界安全交互：`BrowserExtensionTool`（工具 `browser_extension`）支持 `pair / status / snapshot(overview|text|controls, 分页) / click / fill / scroll / stop`，强制校验 `expectedPageVersion`、同 origin、单次在途命令不重放，支持只读/可写授权选择及 10 分钟到期自动撤销。
- **距离「完全替代桌面壳内嵌 WebView2 浏览器模块」尚存的 7 项源码实证缺口**：

| 缺口维度 | `PuddingBrowser.Extension` 现状（源码实证） | 桌面壳 WebView2 浏览器模块现状 | 差距结论 |
|---|---|---|---|
| **1. 多标签与导航** | 仅限用户手动打开并选中的**单个前景标签页**；一旦跳离原 origin、切到后台或关闭立即断开；不支持 `navigate`、新建/切换/关闭标签页 | 完整支持 `browser_context` / `browser_tabs` / `browser_navigate` 多页签编排 | **核心缺口** |
| **2. 视觉截图能力** | **无截图能力**（仅返回文本与可见交互控件快照） | 完整 `browser_screenshot` + `vision-artifact` 闭环 | **核心缺口** |
| **3. 控件与等待能力** | 仅 `a/button/input(基础文本类)/textarea` 的 `click/fill/scroll`；不支持 `select`/复选框/键盘按键/悬停/文件上传/`wait_for`/跨 iframe | 完整 `browser_locate` / `browser_interact` / `browser_wait_for` | **中度缺口** |
| **4. 授权生命周期** | 单次固定 10 分钟强制断开，且每次需人工复制粘贴连接码（适合临时共享个人页） | 常驻受控容器，长程任务期间持续在线 + 一键人工接管 | **自动化体验缺口** |
| **5. 委派与任务流水线** | `BrowserExtensionTool.cs` L39 硬约束 `MainAgentOnly`、`ActiveTask == null`、`ParentRunId == null`（禁止子代理与任务卡调用） | 经 `PuddingBrowser.Authorization` 支持受控任务与子代理委派 | **编排能力缺口** |
| **6. 远程 Core 连通性** | `manifest.json` 写死 `connect-src ws://127.0.0.1:*`，服务端强拦非 `127.0.0.1` 请求（Core 迁至 Linux/独立 VM 后扩展直连不通） | 跨进程能力协议可通过认证隧道/节点注册延伸至远端 Core | **远程/VM 关键缺口** |
| **7. 会话隔离与分发** | 附着用户个人 Chrome 会话（无独立沙箱 Cookie 空间）；需手工开启开发者模式加载未打包扩展 | 独立 `UserDataFolder` 隔离登录态，随安装包一键交付 | **隔离与部署缺口** |

> **可行性判断**：现有扩展是优秀的「**个人标签页临时安全共享**」工具（已可直接使用），但尚处于 **v1 最小安全原型阶段**，**近期（P0–P4 期间）无法替代桌面壳内置的 WebView2 浏览器模块**；必须等扩展演进至 v2/v3（补齐上述 1–6 项关键缺口）后，才具备评估抛弃桌面壳的条件。

### 3.5 远期两条演进分叉（候选方案，不作本期承诺）

等 P4 完成且浏览器扩展控制成熟后，架构上出现两条清晰的远期可选路径：

| 远期分叉 | 形态描述 | 必须满足的前置条件 | 独立程序 / 运行时职责划分 | 大致可行时点与评价 |
|---|---|---|---|---|
| **分叉 (a)：彻底抛弃桌面壳（纯 Web + 浏览器扩展）** | 不再分发 WinUI/WPF 桌面壳；用户在系统原生 Chrome/Edge 直接访问 PuddingStudio Web UI，浏览器操控全走 Chrome/Edge 扩展 | ① 扩展补齐多标签/导航/截图/`wait_for`/可控持久化授权/可选安全 WSS 远端配对（支持 Core 在 Linux/VM）；<br>② Core 具备独立系统服务安装器（Windows Service / Linux systemd）+ 无 UI Guardian 自升级与托盘极简托架（或浏览器直连运维页）；<br>③ 明确放弃“独立沙箱 WebView2 窗口”或改由浏览器独立 Profile 承担 | Core 独立守护运行；扩展负责受控网页操作；零桌面 GUI 维护成本 | **中远期（P5+ / 扩展 v3 成熟后）**；长期运维成本最低，最契合「Core 跑在 Linux/VM」终局 |
| **分叉 (b)：浏览器模块剥离为独立启动程序（`PuddingBrowserHost.exe`）** | 桌面壳主工作台 WebView2 与启动器解耦，浏览器自动化能力独立成一个单职责可执行程序，按需拉起或常驻为浏览器节点 | ① P4 已把 `WpfArchive` 拆分为独立的 `PuddingDesktop.Launcher` 与 `PuddingDesktop.BrowserBridge`；<br>② 能力协议明确支持独立进程以节点身份向本机或远端 Core 注册 | **核心职责**：独立进程只负责 WebView2 第三方浏览器渲染 + `DesktopService`/`DesktopConnection` + 人工接管；<br>**不负责**：Core 生命周期与 Guardian 升级（Core 由独立服务或极简无窗口托盘启动器监管，两者解耦、独立发版） | **中期可渐进落地（P4 清债完成后即具备工程条件）**；可完整保留独立 Cookie 沙箱、无商店审核依赖与同屏人工接管 |

### 3.6 本期（P0–P4）为远期两条分叉预留的 3 个解耦口子（不做多余实现）

1. **壳内 UI 解耦（P3）**：将 `MainWindow` 右侧彻底收敛为独立的 `BrowserPanel` 控件，不与启动器或 Web 主工作台共享任何业务状态；
2. **工程编译期解耦（P4）**：将 `WpfArchive` 66 个链接文件拆迁为 **`PuddingDesktop.Launcher`**（纯启动/监督/Guardian 交接）与 **`PuddingDesktop.BrowserBridge`**（纯浏览器驱动/桥接），使启动器与浏览器模块在编译期即零循环依赖；
3. **Core 侧节点注册解耦（贯穿 P1–P4）**：Core 的 `BrowserBridge` 与 `ExtensionBridge` 保持「能力节点可选在线」模型——无论未来接进来的是桌面壳、独立 `PuddingBrowserHost.exe` 还是升级版浏览器扩展，Core 业务层零感知，无节点时诚实提示。

---

## 四、多端与远程访问能力矩阵及降级策略

面向三类终端：**本机桌面（Windows 启动器）**、**局域网 / 远程桌面浏览器**、**手机浏览器**（复用现网 `viewport.ts` `<768px` 与 `ResponsiveOverlay.tsx`）。

> **核心原则**：**业务能力 100% 三端一致**（受同一套多用户 RBAC 控制）；仅 OS 原生与本机浏览器宿主能力允许按端分级，所有不支持能力**诚实降级或替代，绝不静默失效**。

| 能力域 | 本机桌面（Windows 壳） | 局域网 / 远程桌面浏览器 | 手机浏览器（`<768px`） | 降级 / 替代与安全约束 |
|---|---|---|---|---|
| **核心业务工作台**（Chat、任务看板/审批流、工作流、记忆/Auto-Dream、多用户 RBAC） | 完整（主工作台 WebView2） | **100% 等价** | **完整核心闭环**（单栏/抽屉自适应，高密度表转卡片列表） | 同一套 React 前端与 JWT 鉴权，零功能分叉 |
| **制品库（Crafts）**（浏览、搜索、详情、血缘树、重命名、回收站、5 图元标注再加工） | 完整（Web `/crafts`） | **100% 等价** | **完整**（2 列网格 + 480px WebP 缩略图 + 触控标注） | 网格强制缩略图省流量；原图下载走 60s 一次性签名票据 `download-ticket` |
| **交互画布（Panel）与标注回传** | 完整（Web 沙箱画布） | **100% 等价** | **支持查看 + 基础点/框标注**（窄屏切换查看/标注模式） | 淘汰 `pudding-image://` 与本地 `.annotations.json`；全走鉴权 API + `SandboxedHtml` |
| **工作区文件、Git & GitHub 协作、交付物预览** | 完整（Web 抽屉 + 并排副栏） | **100% 等价** | **只读浏览、行内 Diff、批注与签收**（`<760px` 自动行内 Diff） | 物理路径展示受 `ws:files.physical_path.view` 门控（`#444`） |
| **绑定项目目录（文件夹选择）** | 优先原生 Windows 目录框（`ShellFolderPickerBridge`，U3=A），超时自动降级 | **服务端目录树浏览**（`GET /api/filesystem/directories`）+ 路径校验 | **服务端目录树浏览**（仅限授权管理员/负责人） | 权限由服务端强制判定；非 Windows / 远程 / `no-transport` 无缝降级 |
| **在资源管理器定位 / 本地默认程序打开** | **P1/P3 整体退场（U3=A）**（统一改走 Web 下载/预览；代码路径可复制） | **替代：下载原文件 / 新标签安全预览**（`CSP: sandbox` + `nosniff`） | **替代：系统下载 / 新标签预览** | 彻底消除本地路径泄漏与 `explorer.exe` / `UseShellExecute` 攻击面 |
| **本地图片打开与展示** | 受鉴权 HTTP API + `usePrivateImage`（Bearer → Blob URL） | **100% 等价** | **100% 等价** | 强制魔数校验、防 SVG 内联 XSS、支持 `ETag`/`304` 缓存 |
| **剪贴板（复制代码/路径/链接/日志）** | 完整（Web Clipboard API + 壳兜底） | HTTPS 走 `navigator.clipboard`；局域网 HTTP 降级为 `execCommand('copy')` + 选中提示框 | 一键复制按钮 + Toast；非 HTTPS 回落可长按复制浮层 | 严禁复制明文密钥/Token（MCP 密钥仅创建当次允许） |
| **系统托盘与后台常驻** | **独有**：最小化到托盘保持 Core 常驻，托盘右键打开/退出 | **无需客户端保活**：Core 常驻主机，关页后后台任务继续推进 | **无需客户端保活**：随时重连恢复会话与进度 | 明确区分「关闭窗口」与「停止服务端 Core」 |
| **实时提醒与通知** | 托盘气泡（`DesktopTrayIcon.ShowBalloon`）+ Web 顶栏红点 | HTTPS 下可选 **Web Notification API**；HTTP 下退化为标签未读计数 + 站内 SSE 红点/Toast | 站内红点 + **外部消息渠道兜底推送**（飞书 / 钉钉 / Slack） | 通知失败不中断主流程 |
| **人机共视 Agent 浏览器** | **独有完整体验**：右侧独立 WebView2 同屏浏览 + 一键「人工接管」+ 独立 Cookie | **远端间接驱动（U5=A）**：当主机桌面壳在线时，Chat 调用 `browser_*` 查看截图与回执；无桌面节点时诚实提示 | **同远程浏览器**（看截图与回执卡片） | 本阶段不做远程实时视频流接管；Chrome 扩展当前仅限本机主对话 |
| **Core 启动、故障修复与程序更新** | **独有冷启动与自救（U7=A）**：启动面板、启动设置、最小运行中心、Guardian 接管 | Core 在线时经 `/runtime-management`、`/diagnostics` 与 `bootstrap_reboot` 触发受控重启/升级；宕机无法远程拉起 | 查看状态与告警；高危运维建议桌面端执行 | 严格遵循 `Admin` 权限与 Guardian 本机安全边界 |

---

## 五、执行环境演进方向（Linux 开发测试 · 独立 VM · 可选 Docker Sandbox 评估）

结合用户 21:41 远期执行环境方向与 22:00 U3 补充（「后期，我们要增加 Linux 环境下的测试和开发」），本规划将**执行环境**作为与「UI 上 Web、壳瘦身」同等重要的第二主轴纳入路线图：

### 5.1 远期主方向：智能体运行在独立虚拟机（Windows 或 Linux VM）

- **目标形态**：智能体不再与用户日常宿主机共享文件系统、环境变量和进程空间，而是运行在**独立的 Windows 或 Linux 虚拟机**上，拥有专属开发环境（独立仓库克隆 / `WarmWorktreePool` 热工作树池、独立构建/测试工具链、独立资源配额）；用户本机通过浏览器访问 Web UI（按需通过 Windows 桌面壳或浏览器扩展提供本机浏览器能力）。
- **核心收益**：
  - 彻底隔绝多智能体并发编译/测试对用户日常机器 CPU、内存、文件锁和 SSD 的干扰；
  - 跨平台并行能力：Linux VM 承接 7×24 Core、后端/前端研发与高频自动化测试；Windows VM/物理节点承接 WinUI 3 `PuddingDesktop` 编译与 Windows 专属验证。

### 5.2 Docker 容器作为每智能体 Sandbox 的客观评估依据（可选，不替用户拍板）

用户已敏锐指出「每智能体 Docker 容器 sandbox 摩擦会很大，这是可选的」。以下基于当前仓库源码给出 **6 维实证判断依据**（深度方案已单独立项详述于 [#500 分布式执行环境与每智能体 Docker 容器沙箱架构方案](2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md)）：

| 评估维度 | 引入每智能体 Docker 容器的收益 | 实际工程摩擦与约束（实证核盘） | 轻量替代方案（单 VM 内免容器隔离） |
|---|---|---|---|
| **1. Worktree 隔离与 Git 安全** | 进程/文件系统命名空间强隔离，智能体无法看到同机其他目录 | 宿主机共享 `.git` 元数据挂进容器存在 `.git` 绝对路径失效及 `.git/hooks` 宿主机提权风险（必须启用相对路径 + hooks 只读遮蔽） | 单 Linux/Windows VM 内使用 **独立 OS 低权限账号 + `WarmWorktreePool` 专属槽位目录权限（ACL/`0700`）** |
| **2. 构建缓存与 SSD 写放大** | 根文件系统 `--read-only` + `/tmp` 走 `tmpfs` 可吸收测试临时写 | 若不慎把工作树和 `pnpm-store` 分两次 bind mount，跨 mount 边界会触发 `EXDEV` 导致硬链接退化为全量拷贝（反增 1.24 GB/树写入）；镜像与层管理增加运维面 | 同盘 `WarmWorktreePool` 热复位保留 `node_modules`/`obj`/`bin` + 同分区硬链接共享缓存，零跨 mount 退化风险 |
| **3. Windows 侧工具链** | — | **硬阻塞**：MSBuild WinUI 3（`PuddingDesktop`）、WPF、WebView2 与 Windows UIA 无法在 Linux 容器运行；Windows 下套 Docker Desktop/WSL2 又有 5–10 倍 NTFS 9P I/O 衰减 | Windows 任务直接跑在独立 Windows VM 节点，不强套容器 |
| **4. 外部 CLI 授权与凭据** | 容器天然与宿主机隔离 | Codex / `agy` / `dsh` 等外部 CLI 需额外建设「镜像外只读 CLI 卷 + 免进容器 Web 授权向导（Device Code / Localhost 回调中转 / 代理注入）」整套基建（见 `#500` 第三节） | 单 VM 内按账号独立 `HOME`/`XDG_CONFIG_HOME` 隔离即可，授权流改动小得多 |
| **5. 网络与 `#494/#495` 出站策略** | `--internal` 隔离网 + 宿主机受控出口代理可从内核层堵死直连绕过 | 必须开发并维护宿主机 `PuddingEgressProxy`（经 UDS 桥接）以兼顾 GPT/反重力 CLI 代理出海与 `OutboundUrlSafetyPolicy` 策略不失效；不可用 `--network host` 或默认 bridge | 单 VM 级别配置系统出口代理 + 防火墙/iptables 拦截云元数据与管理端口，复用 Core 既有 `OutboundUrlSafetyPolicy` |
| **6. 物理路径权限（`#444`）** | 隐藏宿主机真实路径拓扑 | 引入「逻辑相对路径 / 容器 `sandboxPath` / 宿主机 `hostPhysicalPath`」三层路径映射与诊断翻译复杂度 | 保持 `#444` 既有「相对路径入参 + `ws:files.physical_path.view` 门控物理路径」两层模型即可 |

> **综合判断**：
> - 如果优先追求**低摩擦快速把智能体搬出本机**，推荐先走 **「独立 Linux/Windows VM + VM 内多账号/热工作树池 + cgroups/JobObject 约束」** 的轻量路线；
> - 如果团队后续确需**单台 Linux 主机高密度隔离运行多个不可信/互不干扰的 CLI 智能体**，再按 `#500` 方案启用 **Docker 容器 sandbox（E0–E4，可按智能体开关回退）**。是否将容器 sandbox 列入正式路线留待 **U9**（及 `#500` S1–S8）由用户拍板。

### 5.3 本期（P0–P4）为「上 VM / Linux 开发测试 / 容器」必须预留的 4 个口子（只留口子、不提前实现）

1. **Web 与 Core 彻底分离部署（P1–P3）**：所有新旧业务 UI（制品库、交互画布、文档/文件预览）100% 走受鉴权 HTTP/SSE API，彻底消灭桌面磁盘侧信道（`{DataRoot}/crafts`、`{DataRoot}/panels/*.annotations.json`、`pudding-image://`）；
2. **桌面壳严格收敛为 Windows 专属启动器 + 浏览器模块（U4）**：Core 与业务测试不得强依赖桌面壳进程或 Windows 桌面会话，确保 Core 可在无头 Linux VM 正常拉起与对外服务；
3. **文件路径与权限按账号分层（`#444` 红线）**：所有新增 API 入参只接受 `workspaceId + rootId/worktreeId + relativePath`，物理路径仅作为受 `ws:files.physical_path.view` 门控的展示字段；
4. **数据根与跨平台路径可迁移性（`PuddingDataPaths`）**：所有新存储统一经 `PuddingDataPaths` 解析，禁止硬编码 `D:\data` 或 Windows 盘符；后续在 P4b/P5 阶段补齐 `HubTurnPipe`（Linux UDS 化）与 `Guardian` 无 UI Headless 模式，即可自然承接 Linux 开发测试与独立 VM 部署。

---

## 六、分期演进路线（P0–P5 垂直薄片，可独立交付与回退）

每期均设计为**端到端可演示、可独立验收、具备明确回退点**的垂直切片。根据 **U8 已拍板（直接丢弃存量本机 crafts/panels 数据，不做迁移）** 与 **U3 补充（后期增加 Linux 环境下的测试和开发）**，分期路线定稿如下：

```mermaid
flowchart LR
    P0["P0 终局规划终审\nU1-U8 已拍板\n确认 U9 & 规划正文"]
    P1["P1 制品库上 Web\n(#498 瘦身版)\n服务端存储 + /crafts\n不做存量迁移 (U8)"]
    P2["P2 画布与标注上 Web\n5图元标注 + Panel API\n拆除本地面板侧信道"]
    P3["P3 桌面工具区收敛\n文档/文件归 Web\n壳右侧仅留浏览器"]
    P4["P4 工程清债与多端收口\n拆 WpfArchive 为启动器/浏览器\nHeadless 与移动端打磨"]
    P5["P5 Linux 开发测试与远期执行面\nLinux 宿主测试/开发闭环\n独立 VM 节点 (+ 可选 #500 容器)"]

    P0 --> P1 --> P2 --> P3 --> P4 --> P5
```

### P0 · 产品终局规划终审与 `#498` 口径收口（前置门禁，无代码改动）

- **范围**：
  - 用户终审本定稿规划正文（U1–U8 已拍板生效）并顺便明确 **U9**（及 `#500` S1–S8 优先级）；
  - 按第九节修订 `#498` 方案文档（删除存量迁移服务/迁移子卡、收口过渡桥），再由总控拆出 P1 实施子卡。
- **依赖**：无。
- **回退点**：纯规划文档，零线上影响。
- **验收标准**：用户确认规划正文通过审阅，准予按 P1 拆卡施工。

---

### P1 · 制品库（`PanelCraftStore`）上移 Web 端（即 `#498` 落地，按 U8 不做存量迁移）

- **范围**：
  - 抽取零依赖纯 BCL 组件 `Source/PuddingCrafts.Contracts`（`PanelCraft`、血缘深度计算、5 图元 `0..999` 归一化标注契约，为 P2 复用铺路）；
  - Core 新增 `workspace_crafts` SQLite 表、`WorkspaceCraftStorageService`（原图/WebP 缩略图/配额/回收站，**按工作区隔离 + 多用户 RBAC，U6=A**）与 `WorkspaceCraftApiController`（全鉴权 + 60s 下载票据）；
  - **按 U8 已拍板，取消存量本机数据迁移服务**：不实现 `import-local` / `import` 迁移接口与 `.migrated.json` 迁移引擎；升级后各工作区 Web `/crafts` 从干净空库启动（详见 §8.2 影响面说明）；
  - Web 前端新增 `/crafts` 页面（响应式网格/详情抽屉/血缘树/回收站/下载与新标签预览）、对话图片一键收藏、独立可复用的 **Web 5 图元标注再加工弹窗**；
  - 桌面壳移除原生 XAML 制品库列表、`PanelCraftStore` 本地磁盘读写与 `ShellFileLaunch.SelectCraft`（**U2=A / U3=A**），工具区「制品库」仅作极轻过渡跳转至 Web `/crafts`（标注 `P3 拆除`）。
- **依赖**：P0 规划终审通过。
- **主要风险与缓释**：
  - *升级后老用户首次打开 `/crafts` 看到空库产生疑惑* → 页面空态文案明确说明「制品库已升级为多端工作区云端库」，且升级过程**绝不自动删除**本机原有 `{DataRoot}/crafts` 目录，用户如需个别旧图可自行手动上传/另存；
  - *P1 期间桌面交互画布尚未上 Web，仍需保存制品* → P1 提供极薄的临时 `ShellBridge` 保存通道交主工作台调服务端 API，标注 `P2 拆除`。
- **回退点**：
  - 新增 `workspace_crafts` 表与 `/api/workspaces/{ws}/crafts` 为纯增量，本机旧目录未删；若桌面壳异常可单独 `git revert` 桌面壳子卡并经 Guardian 回滚程序集。
- **验收标准**：
  - 远程浏览器与手机窄屏可完整跑通：收藏/上传制品 → 查看血缘树 → 5 图元标注再加工 → 生成第 2 版 → 下载原图 / 新标签预览 → 软删与回收站恢复；
  - 匿名请求全 `401`、`ReadOnly` 写请求 `403`、跨工作区访问 `403/404`；`ShellFileLaunch.OpenPickedFile` 单测不退化。

---

### P2 · 交互画布（Panel）、标注与图片通道全面上移 Web 端

- **范围**：
  - 服务端升级 `IPanelCanvasStore` 与 `PanelCanvasApiController`：
    - 补齐**工作区作用域 + 多用户 RBAC 鉴权（U6=A）**；
    - 新增画布快照实时推送（SSE/事件流，替代桌面 2 秒轮询）与受鉴权标注写回 API（`PUT /api/workspaces/{ws}/panels/{id}/annotations`，替代 `{DataRoot}/panels/panel-{id}.annotations.json` 磁盘侧信道）；
    - 将 `RenderPanelTool.cs` 与 `PanelInspectTools.cs` 从 `PuddingBrowser.AgentTools` 迁出至独立画布工具模块；
  - Web 前端将现有 `chat/panel/` 与 P1 沉淀的 **通用 5 图元标注层** 融合为统一的 **Web 交互画布视图**：渲染 Agent 推送的 HTML 画布、5 图元标注同步回服务端供 `read_panel` 读取、前端离屏烧录并上传 `vision-artifacts` 插入对话、一键「保存到制品库」、导出独立 HTML；
  - **按 U8 已拍板，不做 `{DataRoot}/panels` 历史数据迁移**；
  - 桌面壳整组移除 10 个画布/标注/本地图文件（合计 ~2,643 行）与 `MainWindow.xaml.cs` 中 ~940 行画布代码，同步拆除 P1 的临时 `ShellBridge` 保存通道与 `pudding.composer.insert`。
- **依赖**：P1 完成（复用标注契约与 Web 5 图元标注组件）。
- **主要风险与缓释**：
  - *HTML 画布 XSS 风险* → 严格走 `SandboxedHtml`（隔离 `iframe sandbox` + 独立 CSP，不暴露 `localStorage` JWT）；
  - *既有 `render_panel` / `read_panel` 技能兼容性* → 保持工具入参/出参与 `0..999` 归一化标注 JSON 契约 100% 兼容。
- **回退点**：
  - 后端 API 与 Web 画布视图先行双轨验收通过，再在独立子卡中删除桌面侧 10 个文件；删前可切开关，删后可经 Guardian 回滚程序集。
- **验收标准**：
  - 远程浏览器与本机桌面均完整跑通：`render_panel` 实时推画布 → 5 图元标注 → `read_panel` 精准读回 0–999 坐标 → 烧录带入对话或存为制品库第 1 版；
  - 桌面壳不再读写 `{DataRoot}/panels/`，不再注册 `pudding-image://`。

---

### P3 · 桌面右侧工具区彻底收口与启动器极简化

- **范围**：
  - **收口文档与本地文件预览到 Web**：
    - Web 端中央并排副栏与文件抽屉/交付物预览完全覆盖原桌面 `Document`（`/doc-preview` 包装）与 `Output`（本地文件预览）；
    - 拆除 `ChannelDocumentCapabilitySurface` / `ChannelPanelCapabilitySurface` 及跨 WebView2 互斥桥 `pudding.docPanel.opened` / `pudding.toolPanel.opened`；
    - 移除桌面 `Output` 本地文件预览 Tab 及 `ShellFileLaunch.OpenPickedFile`（`ShellFileLaunch.cs` 整体退场，**U3=A**）；
  - **收敛桌面壳右侧为纯粹「Agent 浏览器」面板（U1=A）**：
    - 移除多品类工具工作区注册表与首页卡片（`ToolWorkspaceTabs.cs`、`ToolWorkspaceLayout.cs`、`ToolAvailabilityCatalog.cs`、`ToolTabItem.cs`、`Terminal=Deferred` 占位）；
    - 右侧滑出/停靠面板只保留单一职责的独立 `BrowserPanel` 控件（`Ctrl+T` 开关、地址栏、多页签、人工接管开关、Cookie 清理、分隔条）；
  - **收口最小运行中心与边界门禁（U4 / U7=A）**：
    - 桌面壳运行中心仅保留最小故障自救面板（Core 启停/重启/原始日志/启动设置），CPU/内存曲线与高级诊断归 Web；
    - 确认 `RealtimeDesktopShellMonitor` 保持默认关闭且与壳主干解耦。
- **依赖**：P2 完成；Web 文件抽屉与中央并排副栏可用。
- **主要风险与缓释**：
  - *误伤浏览器能力通道接线* → 拆离文档/画布表面前保证 `DesktopSurface.Browser` 与 `PuddingBrowser.*` 全绿，并由外部控制器完成两段式真机回归。
- **回退点**：
  - 按 `Document` → `Output` → `多工具容器外壳` 分独立提交推进，任一步失败可单提交回滚，不涉及数据库改动。
- **验收标准**：
  - `MainWindow.xaml.cs` 压减至 ≤ 1,500 行，零业务 UI、零本地业务存储；
  - `EnforceShellBoundary` 0 违规；
  - 外部控制器跑通 `test-pudding-guardian.ps1`、`test-pudding-desktop-launcher.ps1` 与 Agent 浏览器 8 工具 + 人工接管回归。

---

### P4 · 桌面壳工程清债、解耦 `WpfArchive` 与 Headless / 移动端打磨

- **范围**：
  - **彻底清债 `PuddingDesktop.WpfArchive`**：
    - 将 66 个链接文件（10,716 行）拆迁为边界清晰的独立纯工程：**`PuddingDesktop.Launcher`**（Core 监督/单实例/配置/Bootstrap）与 **`PuddingDesktop.BrowserBridge`**（WebView2 桥与命令派发）——同步为远期分叉 (b)（浏览器独立启动程序）奠定编译期边界；
    - 清理不再需要的 `WpfArchive\Debug` 旧反向代理与 ~7,484 行旧 WPF XAML/VM 残骸；
  - **无桌面壳 Headless 模式与移动端打磨**：
    - 核验无桌面壳纯 Core 启动下，远程桌面浏览器与手机浏览器全部 Web 业务 100% 正常（浏览器工具按需诚实提示无在线桌面浏览器节点）；
    - 补全远程 HTTPS 剪贴板/通知增强与非 HTTPS 局域网平滑降级体验。
- **依赖**：P3 完成。
- **主要风险与缓释**：
  - *工程拆分引发测试或命名空间回归* → 严格遵循 `AGENTS.md` 组件化交付规程（S1–S4 先独立测试，再 S5 接入 `PuddingDesktop`，保持串行构建）。
- **回退点**：按工程分批 PR 合并，每批全量跑通 `Pudding.CapabilityAndDesktopCore.Tests` 与 Guardian 隔离验证。
- **验收标准**：
  - `PuddingDesktop.csproj` 零 `<Compile Include="../PuddingDesktop.WpfArchive/...">` 链接；
  - 纯 Headless Core + 远程/手机浏览器全业务冒烟 100% 通过。

---

### P5 · Linux 环境测试与开发 + 远期独立 VM / 可选容器沙箱执行面（承接 U3 补充与 `#500`）

- **定位**：**执行面跨平台与分布式纵深阶段**（与 P1–P3 界面迁移互不阻断，P5a 准备项可在独立 Linux 机器上并行验证）。
- **前置条件**：
  1. P1–P3 业务 100% 上 Web（零 Windows 桌面壳业务耦合）；
  2. `PuddingDataPaths` 与存储路径零盘符硬编码；
  3. 跨平台基础补齐：`HubTurnPipe`（目前硬绑定 Windows Named Pipe）扩展 Linux Unix Domain Socket（UDS）支持；`PuddingDesktop.Guardian` 补齐无 UI Headless Core-Only 监管模式；
  4. `WarmWorktreePool` 热工作树复用池可用（控制 Linux 磁盘与 SSD 写放大）。
- **分步子阶段**：
  - **P5a · Linux 环境测试与开发闭环（U3 补充明确纳入）**：
    - Core（`PuddingAgent`）与全部非 WinUI 后端组件在 Linux（Ubuntu/Debian + `.NET 10` + `Node 22/pnpm`）实现一键构建、全量后端/前端测试跑通与 7×24 Headless 启动；
    - 外部 CLI 智能体（Codex / `agy` / `dsh`）经 UDS Hub 通道在 Linux 宿主机完成真实任务卡开发与测试闭环（CI/自动化回归同时覆盖 Linux 与 Windows，Windows 专属 WinUI/Desktop 工程通过 `Condition` 条件过滤隔离）；
    - *回退点*：Linux 测试/开发先作为并行环境验证，不中断 Windows 主开发流，随时可切回 Windows 本机。
  - **P5b · 独立 VM 执行环境（远期主方向）**：
    - 将智能体工作负载部署至独立 Linux VM（常规前后端/Core/CLI 研发）与按需 Windows VM/节点（WinUI 桌面构建与原生浏览器），用户本机通过浏览器连接 Web UI；VM 内优先采用「多账号 + `WarmWorktreePool` + 资源配额」低摩擦隔离；
    - *回退点*：按工作区/节点路由切回本机执行，数据根可按标准备份迁回。
  - **P5c · 可选 Docker 容器沙箱（按 U9 拍板决定是否立项，详细设计见 `#500`）**：
    - 若用户拍板启用每智能体容器隔离，直接按 [#500 方案](2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md) 的 `E0–E4` 分期落地（控制面 + `pudding-sandboxd` + `--internal` 隔离网 + `PuddingEgressProxy` + Web 免进容器 CLI 授权中心）；每智能体均带 `Execution:Sandbox:Enabled` 开关，随时一键回退宿主直跑。
- **验收标准（P5a 阶段）**：
  - Linux 环境下完成 `dotnet build`（非 Windows 解决方案集）+ 核心后端测试 + 前端 `pnpm build/test` + Headless Core 启动 + 远程浏览器全业务冒烟 + 1 张真实 CLI 任务卡闭环；
  - Windows 与 Linux 节点可通过统一控制面与 `#444`/`#494`/`#495` 安全基线一致运行。

---

## 七、与既有产品文档的一致性审查与取代关系

| 既有文档（核实后的仓库真实路径） | 对齐与延续的结论 | 被本规划取代 / 修正的旧结论 |
|---|---|---|
| **[ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md](ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md)** | 全面延续「WinUI 只承当 Shell，业务界面留在 Web，Core 为独立进程」。 | 纠偏 2026-10 月期间桌面侧回流长出的 3,000+ 行本地业务代码，固化「Windows 专属启动器 + 浏览器模块」终局红线，并补入远期扩展替代/浏览器独立程序分叉。 |
| **[PuddingAgent产品定位与架构基线-2026-11-30.md](../07_architecture/PuddingAgent产品定位与架构基线-2026-11-30.md)** 及日志 **[2026-11-30-产品定位基线文档与工程盘点.md](../00_changelog/2026Year/11/2026-11-30-产品定位基线文档与工程盘点.md)**<br>*（路径核盘纠偏：任务卡原引 `Docs/11_design/2026-11-30-产品定位基线文档与工程盘点.md` 不存在，实际位于 `07_architecture/` 与 `00_changelog/2026Year/11/`）* | 延续 Core 6 项不可变硬核、事件驱动、三层 RSI、Guardian 及远期 Linux 7×24 Headless Core 路线。 | ① **取代「纯个人本机单机工作站」默认假设**，确立多用户 RBAC + 多端远程 Web 一等公民；② 将远期 Linux Headless 进一步具化为 **P5a Linux 开发测试闭环 + P5b 独立 VM 执行环境**。 |
| **[2026-12-11-PuddingStudio产品架构演进方案.md](../00_changelog/2026Year/12/2026-12-11-PuddingStudio产品架构演进方案.md)** 及主方案 **[PuddingStudio产品架构与核心能力演进方案-2026-12-11.md](PuddingStudio产品架构与核心能力演进方案-2026-12-11.md)** | 全面延续 PuddingStudio 品牌、四大一等公民、统一执行桥、Auto-Dream 与 Web 工作台演进。 | 补齐 12-11 方案未涵盖的**桌面壳清算空白**，终结双轨工具区割裂。 |
| **[2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md](2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md)** | 延续「默认安静 Chat 首屏 + 右侧 5 抽屉 + 中央并排副栏 + 持久标签页 + 底部 4 面板 + 统一资源引用」布局。 | ① 为收口桌面 2,643 行画布与 741 行制品库资产，将制品库/画布前置为 **P1 + P2**；② 正式取代桌面 `ToolTabKind.Document`（`/doc-preview` 壳包装）；③ 「本地打开」整体退场，统一降级为 Web 下载/在线预览（U3=A）。 |
| **[2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md](2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md)** | 全面延续四层 RBAC、任务审批流、零匿名接口红线及 `ws:files.physical_path.view` 物理路径分级展示。 | 补齐桌面本地模块绕过 RBAC 与工作区隔离的最后盲区（U6=A）。 |
| **[2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md](2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md)**（`#500`） | 双向衔接：本规划确立「远期独立 VM 主方向 + P5a Linux 开发测试 + 容器 sandbox 可选评估」总纲，`#500` 作为 P5c 深度执行专项承接全部容器拓扑/授权/网络/缓存设计。 | 无冲突；`#500` 是否进入正式施工取决于本规划 **U9** 与 `#500` **S1–S8** 的用户拍板。 |

---

## 八、已拍板记录（U1–U8）与剩余待拍板项（U9）

### 8.1 用户 2026-12-29 22:00 正式拍板记录（U1–U8，含用户原话，已生效）

| 编号 | 决策点 | 拍板结论（含用户原话） | 落地约束 |
|---|---|---|---|
| **U1** | 桌面壳右侧「工具区」终局形态 | **已拍板：选 A** | 桌面壳右侧多品类工具容器彻底退场，只保留单一「Agent 浏览器」滑出/停靠面板；文档/画布/制品/文件/终端全部统一到 Web 主工作台。 |
| **U2** | 桌面壳离线业务能力 | **已拍板：选 A** | 桌面壳零本地业务缓存；Core 离线时壳只提供启动状态/故障修复/最小运行中心/启动设置。 |
| **U3** | 本机原生文件动作去留 + Linux 补充 | **已拍板：选 A + 补充 Linux 开发测试**<br>用户原话：「后期，我们要增加 Linux 环境下的测试和开发」 | ① 制品库「资源管理器定位」与本地文件预览随 P1/P3 退场，仅保留极薄 Windows 原生目录选择桥（远程/Linux 自动降级服务端目录树）；② 后期增加 **Linux 环境下的测试和开发**（已写入 P5a，与 `#500` 共享跨平台基础设施）。 |
| **U4** | 桌面壳角色边界与实时桌面助手/Computer 自动化 | **已拍板：更严格口径**<br>用户原话：「桌面壳只承载 Windows 下的启动器的角色」 | 桌面壳**只承载 Windows 下的启动器 + 浏览器模块角色**；实时桌面助手（`RealtimeDesktopShellMonitor`）与 `PuddingComputer.*` **不纳入壳的正式模块**，保持默认关闭的可选本机扩展，远期独立进程化。 |
| **U5** | 浏览器模块的远程能力边界 | **已拍板：选 A** | 本阶段仅支持「远程间接触发 + 截图/回执回传」，不做远程实时视频流接管；无桌面节点时诚实提示。 |
| **U6** | 制品库与交互画布的归属维度 | **已拍板：选 A** | 制品库与交互画布均按**工作区（Workspace）**隔离并接入多用户 RBAC。 |
| **U7** | 桌面壳「运行中心」保留粒度 | **已拍板：选 A** | 壳内只保留最小故障自救面板；CPU/内存曲线与高级诊断收口到 Web `/diagnostics` 与 `/runtime-management`。 |
| **U8** | 存量本机数据迁移策略 | **已拍板：直接丢弃，不做迁移**<br>用户原话：「8直接丢弃即可」 | `{DataRoot}/crafts` 与 `{DataRoot}/panels` 存量本机历史数据**一律不迁移、直接丢弃**；取消所有迁移服务/迁移 API/迁移子卡，原目录留盘不搬且绝不自动删除（影响面见 §8.2）。 |

### 8.2 U8「不做存量本机数据迁移」的取舍理由与影响面说明

- **取舍理由**：
  1. 现有 `{DataRoot}/crafts` 与 `{DataRoot}/panels` 属于早期本机单人探索期临时数据，无工作区归属、无多用户审计元数据，且混有历史 `.svg` 与 `_trash` 脏数据；
  2. 免除迁移接口、SHA-256 去重、血缘重算回填、幂等回执与前后端迁移向导后，**P1（`#498`）研发与测试工作量可精简约 20–25%**，避免为一次性一次性弃用路径背负长期安全测试债（如本地路径遍历审计）。
- **用户侧影响面与兜底体验**：
  1. **升级后首次使用**：打开 Web `/crafts` 与交互画布时默认显示干净空态（附清晰引导文案说明已升级为工作区云端库）；
  2. **不破坏用户本机旧文件**：Core 与桌面壳升级过程**绝不自动删除**宿主机原有的 `{DataRoot}/crafts` 与 `{DataRoot}/panels` 目录；若用户确有极少数历史成品图片想留存，可自行打开原目录通过 Web 上传或聊天发图重新收藏；
  3. **代码退场干脆**：P1/P2 完成后直接移除本地读写路径，不再保留任何双写或回读兼容层（完全符合 `AGENTS.md`「开发阶段不引入兼容性层」原则）。

### 8.3 U9 最终拍板记录（2026-12-30 23:05 战略优先级校准 · 已定稿）

| 编号 | 决策点 | 拍板结论（2026-12-30 23:05 用户确认） | 落地约束 |
|---|---|---|---|
| **U9** | **单机优先 vs 控制面/工作节点分布式与容器 Sandbox 定位** | **已拍板：单机一键启动愉悦体验优先，控制面/工作节点（多设备分布式 Node）与 Docker 容器沙箱整体降为低优远期储备（并非否决）；代码层坚持低耦合模块化重构** | ① **单机默认零分布式负担**：一键启动即用，内置本地进程内执行面，不向普通用户暴露多机配对与节点复杂度；<br>② **代码层继续低耦合重构**：保持控制面与工作面清晰接口契约（`#536` 继续高优推进），为未来多设备扩展留好接缝；<br>③ **排期重心收拢**：优先打磨单机产品（P1–P3 Web 收口、`#526` 体验与资源护栏、`#555` 权限与发布），P5 分布式节点与 `#500` 容器沙箱作为储备按需启用。 |

---

## 九、与 `#498`（制品库上 Web）的定位关系与同步修订清单

[2026-12-29-制品库上移Web端方案.md](2026-12-29-制品库上移Web端方案.md) 已结合本规划及 **U1–U8 已拍板结论** 完成同步修订定稿（与本规划保持 100% 一致，待用户审阅三份方案正文后统一拆卡）：

### 9.1 `#498` 在本规划中的定位

- **`#498` 是终局路线的 P1 首期落地切片**，兼具最高远程刚需与基座价值：它沉淀的 `PuddingCrafts.Contracts`（`0..999` 5 图元标注契约）与独立通用 Web 5 图元标注组件（`CanvasAnnotation`），将直接成为 **P2 交互画布上 Web** 的复用基座。

### 9.2 已同步落入 `#498` 修订定稿的 6 项范围收口

| 序号 | 原初稿（`cf60537`）内容 | 已落入 `#498` 修订定稿的收口结论 | 对应拍板项 |
|---|---|---|---|
| **1** | 含本机存量迁移服务（`import-local` / `import` / `.migrated.json`）及迁移子卡 | **已整体取消存量迁移服务、迁移 API 与迁移子卡**（保留常规单件上传 API），升级后启用干净工作区制品库并补空态引导 | **U8（直接丢弃）** |
| **2** | 桌面壳计划将 `ToolTabKind.Artifact` 改造为常驻 WebView2 嵌入 `/crafts?embedded=1` | **已改为全局入口统一至 Web 主工作台**（过渡期仅保留极轻导航捷径并标注 `P3 拆除`），不再投入嵌入式双端状态同步 | **U1=A** |
| **3** | 桌面壳交互面板「保存到制品库」新增 `ShellBridge` 双向消息协议 | **已明确限定为 P1→P2 极薄过渡桥**，显式标注「P2 画布上 Web 后整体删除」 | **U1=A / P2** |
| **4** | 前端标注弹窗（`CraftReworkModal`）面向制品库单独封装 | **已明确拆为独立通用 `CanvasAnnotation` 5 图元标注组件**（底图与标注编辑解耦），供 P2 交互画布直接复用 | **P1→P2 复用** |
| **5** | `/chat` 侧栏新增「制品库」独立并列按钮（原 D3） | **已对齐 12-27「右侧 5 抽屉 + 中央并排副栏」收敛原则**：独立路由 `/crafts` 不变，Chat 内入口与交付物/侧栏协同 | **12-27 一致性** |
| **6** | `#498` 内部自建 D1–D4 拍板表 | **原 D1–D4 已全部由 `#499` U1–U8 自动结案**：`D1 → U6=A`、`D2 → U2=A/U3=A/U4`、`D3 → U1=A & 12-27`、`D4 → U8`，`#498` 无残余待拍板项 | **U1–U8 收口** |

---

## 十、跨期产品体验与工程可持续性设计原则（2026-12-30 补充）

除上述「Core 唯一真源 / Web-First / 桌面壳瘦身 / 执行环境演进」技术架构主轴外，结合近期任务管理（[v7.5.0 实测 19 项改进方案](2026-12-28-任务管理体验全面改进方案-v7.5.0实测.md)）、[Git 控制台 v2 重设计](2026-12-29-Git控制台增强方案.md) 及 [Worktree 复用池与 SSD 写放大治理](2026-12-29-Worktree复用池-构建缓存与SSD写放大治理方案.md) 的一线实践，将以下 **6 项横向产品设计原则** 纳入 PuddingStudio 后续各期（P1–P5）的统一演进基线：

### 10.1 三层渐进式披露与「简约 / 研发工作台」模式切换
- **核心问题**：底层工程能力完备（六层记忆、DAG 调度、阶段验收、worktree 隔离、多层权限），但界面容易把内部工程模型 1:1 摊在首屏，导致普通用户概念过载。
- **设计纪律**：
  - **L1 日常层（默认首屏）**：只服务 80% 高频心智——写待办、看进展、做审批、看变更列表；
  - **L2 协作层（按需展开）**：执行者分工、依赖关系、全宽 Diff 审阅、Issue/PR 关联；
  - **L3 工程控制层（显式进入高级/配置区）**：策略模板、规则包、并发组、物理路径、底层原始状态、Worktree 槽位池与调度参数。
- **视角适配**：提供工作区/个人级的 **「简约模式 vs 研发工作台（Studio Pro）」** 默认信息密度切换，使普通用户、任务提报者与重度开发者各取所需。

### 10.2 以「注意力驾驶舱（Mission Control）」替代多窗口轮询
- **核心问题**：多智能体并发运行（5–10 路在飞）时，用户瓶颈不是算力，而是注意力碎片化。
- **演进方向**：
  - **唯一高信噪比决策流（One Inbox）**：将任务验收、方案选型、工具越权审批、重启恢复、合入批准收敛为统一结构化审批流（原因 / 已完成 / 选项与后果），并联动移动端（PuddingMobile / 渠道推送）随时秒批；
  - **车队健康雷达**：一屏可视谁在执行、谁停滞超过阈值无实质进展（防空转/死循环）、今日费用燃烧率与余额预警；
  - **每日成果简报（Daily Digest）**：自动汇总昨日合入、结案清单、费用消耗与次日最先需要拍板的待决事项。

### 10.3 将「成本、配额与本机资源（磁盘/SSD/内存）」纳入一等产品能力
- **核心问题**：高频多智能体自主推进会直接放大 Token 消耗与磁盘/SSD 写损耗（实测滞留构建产物与 worktree 曾突破 100 GB）。
- **产品化护栏**：
  - **预算软告警 + 硬熔断**：支持按任务卡、按日、按工作区设定 Token/费用上限，触线自动暂停并转入「待我确认」，严防异常循环静默耗尽余额；
  - **成本感知模型路由（Cost-Aware Routing）**：查卡、日志整理、常规检索默认走低价高速模型，仅架构设计、疑难排查与独立验收自动升配旗舰模型；
  - **本机资源哨兵**：将 `WarmWorktreePool` 槽位占用、构建缓存体积、僵尸进程/初始化锁、SQLite 体积做成运行中心常规健康指标，超阈值提前黄牌提示并支持一键预演安全回收。

### 10.4 打造「验收加速器」：破解“智能体写得快、人类验不动”瓶颈
- **交付物“30 秒看懂三件套”**：每次交付不只提供按文件名排序的原始 Diff，自动配套：
  1. **按业务意图分组的改动导览**（先核心逻辑，后辅助与测试）；
  2. **自动化测试、构建与门禁实录摘要**；
  3. **可视化实拍对比证据**（前端改动自动附带 `1280×720` 与移动端暗/亮双主题前后截图）；
- **一键沙盒预览 + 截图批注打回**：结合隔离验证端口与 Guardian 原子回滚，支持一键试用候选交付，不满意时直接圈图写批注打回对应阶段。

### 10.5 打通「人工纠偏 → 规则/验收清单」的团队复利闭环
- **依托六层记忆与潜意识后台管道**：每当用户打回交付、纠正智能体偏差或关闭缺陷卡时，后台自动提炼一条 **「候选项目铁律 / 回归检查项」** 轻提示；
- **一键固化进门禁**：用户点击采纳后自动写入工作区默认验收规则包、Lint 规则或 Agent 规范，下次同类任务自动预检防再犯，形成“越用越懂团队”的复利护城河。

### 10.6 建立统一前端设计系统（Design System）与自动视觉回归门禁
- **收口多智能体并行写前端的割裂债**：固化全站唯一的弹窗/抽屉层级规范、暗/亮双主题语义 Token（常规按钮与文字对比度 ≥ 4.5:1）、单一用户态状态词表、统一骨架屏/克制空态/故障告警基元组件，禁止后续任务各自发明重复样式与文案；
- **前端 PR 视觉烟测门禁**：引入自动化浏览器回归（`1280×720` 桌面端 + 移动端、暗/亮双主题），拦截控制台报错、遮罩叠层、对比度失真与窄屏挤压，减少依赖人工肉眼排查。

### 10.7 与 P1–P5 主路线的穿插落地优先级（含 2026-12-30 补充四大高优战场）

> 详细展开见专项文档 [单机产品体验打磨、项目上下文与富媒体多模态协作规划方案](2026-12-30-单机产品体验打磨与富媒体协作规划方案.md)（对应已提级为 **P0** 的母卡 `#526` 及 `#526_01`–`#526_10`）。

| 优先批次 | 重点落地项 | 与主路线衔接时机 |
|---|---|---|
| **第一批（P0 立即攻克与底盘）** | **黄金任务管理→交付验收闭环（`#526_07`）**、**任务与留言全链路图文混排（人插图+智能体看图发图，`#526_08`）**、**10.3 本机资源与 Worktree 槽位池 + 成本硬熔断（`#526_01`）**、**10.6 统一前端基元与视觉门禁（`#526_02`）** | 与 **P1–P2** 并行最高优落地，先跑通基本任务与图文多模态闭环，并止血磁盘/SSD 损耗与多智能体 UI 分叉 |
| **第二批（P1 协作与体验提效）** | **表情回应/引用回复/`@/#`富联想/灯箱圈注（`#526_09`）**、**工作空间上下文中枢 + 多智能体协作剧本与交接卡（`#526_10`）**、**10.1 三层渐进式披露（`#526_03`）**、**10.2 注意力驾驶舱（`#526_04`）**、**10.4 验收加速器（`#526_05`）** | 随 **P2–P4** 业务全量上 Web 同步收口 |
| **第三批（P2 复利护城河）** | **10.5 纠偏自动沉淀为验收规则/Skill 闭环（`#526_06`）** | 随 **P4–P5** 多用户稳定后常态化运行 |

---

## 十一、审阅后下一步动作（审阅通过前不拆实施卡）

1. **请用户一并终审三份规划方案正文**（`#499` 产品终局、`#498` P1 制品库上 Web、`#500` 容器沙箱执行环境），并确认仅剩的远期执行环境待拍板项 **U9**（及 `#500` S1–S8）；
2. **终审通过后**：
   - 直接按 `#498` 修订定稿拆出 **4 张 P1 实施子卡**（`#498_01`～`#498_04`）启动首期施工；
   - 按 P1 → P2 → P3 → P4 → P5a（Linux 测试开发）→ P5b（独立 VM）节奏逐期推进，每期过验收后再开下一期。
