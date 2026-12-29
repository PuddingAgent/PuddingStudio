---
title: PuddingStudio 产品终局与分期路线规划（#499）
author: default.global_general-assistant.87f0a1726cb543f7a969d3448fcd6c59
date: 2026-12-29
last_reviewed: 2026-12-29
status: proposed
description: "确立 PuddingStudio 的产品终局目标与分期演进路线：Core 为唯一业务与数据真源，Web UI 为全端统一业务界面，Windows 桌面壳收敛为「纯粹启动器 + 浏览器模块」。全文基于源码逐项核盘 Source/PuddingDesktop* 与 PuddingBrowser* 全部模块归属，界定浏览器模块边界，给出本机桌面/远程浏览器/手机三端能力与降级矩阵、P0-P4 可回退分期路线、既有产品文档一致性与取代关系、需用户拍板清单（U1-U8）及对 #498 制品库上 Web 的定位与范围调整建议。"
categories: [docs, features]
tags: [pudding-studio, product-roadmap, desktop-shell, web-first, browser-module, multi-client, architecture]
related_docs:
  - Docs/12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md
  - Docs/07_architecture/PuddingAgent产品定位与架构基线-2026-11-30.md
  - Docs/00_changelog/2026Year/11/2026-11-30-产品定位基线文档与工程盘点.md
  - Docs/00_changelog/2026Year/12/2026-12-11-PuddingStudio产品架构演进方案.md
  - Docs/12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md
  - Docs/12_features/2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md
  - Docs/12_features/2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md
  - Docs/12_features/2026-12-29-制品库上移Web端方案.md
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
  - Source/PuddingPlatform/Controllers/Api/PanelCanvasApiController.cs
  - Source/PuddingPlatformAdmin/src/pages/chat/integration/shellBridge.ts
  - Source/PuddingPlatformAdmin/src/pages/chat/integration/folderPicker.ts
  - Source/PuddingPlatformAdmin/src/pages/chat/panel/AnnotationEditor.tsx
slug: features-puddingstudio-product-endgame-and-roadmap-499-2026-12-29
draft: false
---

# PuddingStudio 产品终局与分期路线规划（#499）

> **关联任务卡**：**#499**（`47859d4d7776478da885aba9fcfba1b5`，P1 · 规划）
> **前置用户指示**（2026-12-29 21:35–21:37）：
> - 「把制品库移动到 Web 端实现，这样远程访问的时候也可以正常工作。」
> - 「这样，shell 就是一个纯粹的启动器了，除了浏览器模块。」
> - 「实际上，我建议我们先做一套产品规划，将最终的产品目标定义下来，避免反复。」
>
> **文档性质**：产品级终局目标定义与分期演进规划（**不修改生产代码、不建实施卡**）。待第六节「需用户拍板清单（U1–U8）」确认定稿后，再解锁 `#498` 及后续分期拆卡施工。

---

## 一、产品终局形态定义（Endgame Definition）

### 1.1 一句话终局原则

**Core 是唯一业务与数据真源，Web UI 是全端唯一业务交互工作台，Windows 桌面壳（`PuddingDesktop.exe`）彻底收敛为「纯粹启动器 + 浏览器模块」。**

```mermaid
flowchart TB
    subgraph Clients["多端统一业务入口（Web-First，零本地业务孤岛）"]
        W1["本机桌面主工作台\n(PuddingDesktop 内嵌 WebView2)"]
        W2["局域网 / 远程桌面浏览器\n(Chrome / Edge / Safari)"]
        W3["手机浏览器\n(响应式移动端 Web UI)"]
    end

    subgraph Shell["Windows 桌面壳：PuddingDesktop.exe（只保留两件事）"]
        L["1. 纯粹启动器\n单实例 / 托盘 / Core 子进程监督\nGuardian 守护交接 / 启动状态与故障修复"]
        B["2. 浏览器模块\n人机共视 WebView2 浏览器容器\n人工接管 / 页面版本注册 / 能力通道桥接"]
    end

    subgraph Core["独立 ASP.NET Core 后端：PuddingAgent（唯一业务与数据真源）"]
        API["统一鉴权 API + 多用户 RBAC\n(零匿名接口)"]
        BIZ["全部业务域\nChat / 任务 / 工作流 / 事件 / 记忆\nGit & GitHub / 文件 / 交付物 / 制品库 / 交互画布"]
        BR["BrowserBridge / 扩展桥接\n驱动本机桌面浏览器或本机扩展"]
        DB["SQLite + 工作区文件存储\n(唯一持久化真源)"]
    end

    W1 -->|"Loopback HTTPS/HTTP + JWT"| API
    W2 -->|"LAN/Remote HTTPS + JWT"| API
    W3 -->|"Mobile HTTPS + JWT"| API
    L -->|"--desktop-child 进程监督 + 内部控制面"| Core
    B <-->|"认证 WebSocket / gRPC 能力通道"| BR
    API --> BIZ --> DB
```

### 1.2 三层不可突破的终局边界

| 层级 | 终局必须承担 | 终局严禁承担 |
|---|---|---|
| **Core（`PuddingAgent` / `PuddingHost` / `PuddingPlatform` / `PuddingRuntime`）** | 全部业务状态机、数据持久化、文件/Git/知识库/制品库/画布真相、多用户 RBAC、事件与工作流调度、LLM 与外部 CLI 编排、Web UI 静态资源托管（`wwwroot/admin`）、浏览器工具路由 | 不依赖 WinUI 控件，不假设桌面壳一定存在（无桌面壳时仍可作为 7×24 Linux/Windows Headless 服务运行） |
| **Web UI（`PuddingPlatformAdmin`）** | **100% 业务界面**：对话、任务、工作流、文件、Git/GitHub、知识库、交付物、**制品库**、**交互画布与标注**、终端/运行日志视图、权限与多用户管理；通过响应式与能力检测自动适配本机桌面、远程桌面浏览器与手机 | 不复制 Core 业务状态机；不把只有 Windows 壳才有的能力当成主路径前提 |
| **桌面壳（`PuddingDesktop.exe` + `Guardian` + `ExitObserver`）** | ① **启动器**：单实例激活、系统托盘与关闭策略、拉起/监督独立 Core 子进程、与独立 `Guardian` 交接部署与回滚、Core 未就绪/故障时的本地自救界面（启动面板 + 最小运行中心 + 启动设置）；② **主工作台 WebView2 宿主**：承载 Web UI；③ **浏览器模块**：独立的第三方网页 WebView2 浏览器容器、人工接管开关、Cookie 隔离及与 Core 的跨进程能力通道 | **不再持有任何业务数据存储**（如本地 `{DataRoot}/crafts`、`{DataRoot}/panels/*.annotations.json`）；**不再维护第二套原生业务 UI**（制品库列表、交互画布工具栏、本地文件预览、文档预览外包装、通用多工具工作区容器） |

### 1.3 为什么必须立刻收口（基于当前仓库代码实证）

虽然 2026-09-29 的 [Shell / Web / Core ADR](ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md) 已裁定「WinUI 只承当 Shell，业务界面保留 Web」，但 2026-10 月期间为快速交付交互画布、标注、制品库与右侧工具区，桌面侧再次长出大量本地业务代码与独立存储：

- `Source/PuddingDesktop/MainWindow.xaml.cs` 已膨胀至 **3,697 行**（物理行，含空行与注释；不含空行约 3,373 行），其中**超过 60%（~2,250 行）属于业务 UI 与本地业务状态**（交互画布、标注轮询、制品库 XAML 卡片、本地文件预览、通用多品类工具工作区），而非启动器或浏览器。
- `Source/PuddingDesktop.Foundation`（26 个文件，物理行 **5,202 行** / 有效行 4,744 行）中，**约 65%（11 个文件，~3,384 行）属于本地制品库与交互画布/标注业务**。
- 这些本地模块直接读写本机 `{DataRoot}/crafts` 与 `{DataRoot}/panels`，**绕过了工作区边界、多用户 RBAC 与 HTTP API**，导致：
  1. 远程浏览器和手机完全不可用（成为功能残缺的二等公民）；
  2. Web 端已有同类演进（如 `chat/panel/AnnotationEditor.tsx`、`PreviewDrawer.tsx`、`/doc-preview`），与桌面端形成双轨内耗；
  3. 每次给桌面侧修补安全漏洞（如 #466 N-M02 `ShellFileLaunch`、跨 WebView2 互斥桥 `shellBridge.ts`），都在加固本应退场的临时结构。

---

## 二、桌面壳现有模块逐项归属核盘

> **统计口径说明**：以下行数均基于 2026-12-29 当前 `master` 分支实测**物理总行数**（与任务卡描述中去空行/早期快照的参考行数略有差异，均在括号内标明以供核对）。

### 2.1 `MainWindow.xaml`（776 行）与 `MainWindow.xaml.cs`（3,697 行）内部解剖

| 功能区块 | 代码位置（实测行段） | 约占行数 | 终局归属 | 处置路径 |
|---|---|---:|---|---|
| 启动状态面板（13 阶段状态机呈现、重试/取消/看原始报错） | `xaml` L277–L398；`cs` L184–L598 | ~540 | **留本地（启动器）** | 保留；Core 未就绪或故障时不可替代 |
| 最小运行中心（Core 启停/重启/CPU内存/日志）与启动设置（DataRoot/CorePath/Port/Tray/Theme） | `xaml` L572–L648；`cs` L599–L633, L3067–L3087, L3189–L3476 | ~560 | **留本地（启动器，可精简）** | 保留故障自救必需项；详细运维与诊断由 Web `/diagnostics` 与 `/runtime-management` 承担（见 U7） |
| 主工作台 WebView2 宿主、外观同步与窗口关闭/托盘生命周期 | `cs` L1–L183, L2852–L2942, L3313–L3476 | ~450 | **留本地（启动器）** | 保留；移除 `pudding.docPanel.opened` / `pudding.composer.insert` 等退场桥接 |
| Agent 浏览器工具栏、WebView2 表面宿主与多页签同步 | `xaml` L465–L515, L558；`cs` L2943–L3188 | ~350 | **留本地（浏览器模块）** | 保留并解耦为独立浏览器面板控件，脱离多品类工具区框架 |
| 交互画布（`Panel`）渲染、2 秒轮询、5 图元标注工具栏、烧录入聊、导出 HTML | `cs` L990–L1931 | **~940** | **上 Web（P2）→ 退场** | 全部迁至 Web 端画布/标注视图；彻底拆除桌面轮询与本地文件侧信道 |
| 制品库（`Artifact`）原生 XAML 列表、卡片、保存、重命名、删除、再加工、资源管理器定位 | `cs` L1932–L2415 | **~485** | **上 Web（P1 / #498）→ 退场** | 迁至服务端存储 + Web `/crafts` 页面；P1 先收口，P3 彻底移除壳入口 |
| 通用多品类工具工作区外壳（Home 入口卡、6 类 Tab 管理、拆分/遮罩/自动展开/Deferred 占位） | `xaml` L400–L464, L516–L571；`cs` L634–L929, L2524–L2851 | **~660** | **退场 / 极简化（P3）** | 终局右侧只剩浏览器模块（按 U1），拆除多品类 Tab 注册与 Home 卡片 |
| 本地文件预览（`Output`）与文档预览壳层（`Document` 加载 `/doc-preview`） | `cs` L930–L989, L2416–L2523, L2629–L2697 | **~240** | **上 Web / 退场（P3）** | 文档阅读由 Web 中央并排副栏承接；本地文件预览由 Web 工作区文件抽屉/交付物预览承接 |

> **量化结论**：完成 P1–P3 收口后，`MainWindow.xaml.cs` 可从 **3,697 行压减至约 1,300–1,500 行**（并可进一步拆分为 `StartupView` + `BrowserDrawer`），减少 **~60%** 维护面，且不再持有任何业务数据读写逻辑。

### 2.2 `Source/PuddingDesktop*` 全工程逐项归属判定表

#### A. `Source/PuddingDesktop`（WinUI 3 主进程，18 文件）

| 模块 / 文件 | 物理行数 | 当前职责 | 终局归属 | 说明与演进阶段 |
|---|---:|---|---|---|
| `App.xaml` / `App.xaml.cs` / `app.manifest` | 170 | 单实例激活、UI 线程调度、DPI/长路径声明、诊断心跳 | **留本地（启动器）** | 长期保留 |
| `DesktopIcon.cs` / `DesktopTrayIcon.cs` | 156 | 系统托盘图标、气泡通知、右键菜单、Windows 注销退出 | **留本地（启动器）** | 长期保留 |
| `Hosting/DesktopApplicationCoordinator.cs` | 1,067 | Core 子进程启动/健康检测/监督与运行状态机 | **留本地（启动器）** | 长期保留；P4 剥离对 `WpfArchive\Debug` 开发反向代理的依赖（开发态归 `dev-up.py`） |
| `Hosting/DesktopApplicationCoordinator.Guardian.cs` + `GuardianAdoptionPlan.cs` + `GuardianLaunchPlan.cs` | 345 | Guardian 所有权交接、安装身份校验与受控退出转发 | **留本地（启动器）** | 长期保留 |
| `Hosting/DesktopApplicationCoordinator.Capability.cs` | 426 | 浏览器能力通道接线与页面生命周期桥 | **留本地（浏览器模块）** | 保留浏览器能力部分；P2–P3 移除文档/画布经能力通道推送的旧分支 |
| `Hosting/RealtimeDesktopShellMonitor.cs` | 311 | M3 单窗口实时桌面助手只读接管上报 + `Ctrl+Shift+S` 全局停止热键（默认关闭） | **留本地（可选侧挂，默认关闭）** | **非启动器、非浏览器**；归类为本机 OS 手脚实验外挂，保持默认关闭，由 **U4** 拍板是否保留在壳内或远期独立进程化 |
| `PanelImageBridge.cs` | 88 | 为画布 WebView2 提供 `pudding-image://` 本地图片通道 | **退场（P2）** | 画布上 Web 后改走鉴权 HTTP API + `usePrivateImage`，彻底移除 |
| `ToolTabItem.cs` | 58 | 多品类工具区标签条 VM | **退场/改写（P3）** | 多品类工具区退场后，若仅剩浏览器页签条则由极简浏览器 Tab VM 替代 |
| `SplitterHandle.cs` | 30 | 主工作台与右侧面板拖拽分隔条 | **留本地（浏览器模块）** | 保留用于调节主工作台与右侧 Agent 浏览器分栏宽度 |
| `GuardianTestAssembly.cs` / `PuddingDesktop.csproj` | 116 | 测试可见性与 `EnforceShellBoundary` 构建期护栏 + Core/Guardian/Observer 打包 | **留本地（启动器）** | P4 收紧 `EnforceShellBoundary` 与解除 `WpfArchive` 源文件链接 |

#### B. `Source/PuddingDesktop.Foundation`（纯 BCL 桌面基础层，26 文件）

| 模块 / 文件 | 物理行数 | 当前职责 | 终局归属 | 说明与演进阶段 |
|---|---:|---|---|---|
| `PanelCraftStore.cs` | 741 | 本地 `{DataRoot}/crafts` 制品存储、血缘与回收站 | **上 Web（P1 / #498）→ 退场** | 纯模型/血缘算法抽至 `PuddingCrafts.Contracts`，本地磁盘读写在存量迁移完成后退场 |
| `PanelAnnotation.cs` | 897 | 5 图元标注校验、0–999 坐标归一化与 Seedream 提示词生成 | **上 Web（P1–P2）→ 退场** | 纯契约移入服务端/共享组件，前端 TypeScript 统一实现 5 图元标注层 |
| `PanelCanvasDocument.cs` | 574 | 嵌入式 HTML 画布包装器与注入式 JS 标注脚本 | **上 Web（P2）→ 退场** | Web 端 `SandboxedHtml` + React 标注层替代注入脚本，消除双端维护 |
| `PanelCanvasFeed.cs` | 229 | 轮询 Core `GET /api/panels/{id}` 快照解析 | **退场（P2）** | Web 端直连服务端 API / SSE 实时推送，不再由桌面壳 2 秒轮询 |
| `PanelImageSource.cs` | 210 | `pudding-image://` 本地图片路径白名单与安全校验 | **退场（P2）** | 随 `PanelImageBridge` 一并退场 |
| `PanelMarkRetention.cs` | 194 | 本机烧录标注图 JPEG 留存与 `.used` sidecar 清理 | **上 Web（P2）→ 退场** | 标注烧录图改由 Web 上传 `vision-artifacts` 走 Core 统一生命周期管理 |
| `PanelAnnotationSnapshotWriter.cs` | 165 | 桌面→Core 落盘 `{DataRoot}/panels/panel-{id}.annotations.json` 侧信道 | **上 Web（P2）→ 退场** | 改为受鉴权 HTTP API 写回服务端 `IPanelCanvasStore`，彻底消除磁盘侧信道 |
| `PanelCanvasRestore.cs` / `PanelCanvasState.cs` / `PanelCanvasTheme.cs` | 286 | 画布回放脚本、轮询状态解析、画布主题变量 | **上 Web（P2）→ 退场** | 全部由 Web React 组件与主题变量原生承接 |
| `ToolWorkspaceTabs.cs` / `ToolWorkspaceLayout.cs` / `ToolAvailabilityCatalog.cs` | 493 | 多品类工具区 Tab 注册表、布局持久化、6 类工具可用性目录 | **退场/精简（P3）** | 终局右侧只留浏览器面板，无需 6 类工具注册表与 `Terminal=Deferred` 占位目录 |
| `ShellFileLaunch.cs` | 68 | `SelectCraft`（资源管理器定位制品）+ `OpenPickedFile`（本地默认程序打开选中文件，#466 N-M02） | **分期退场（P1 + P3）** | `SelectCraft` 随 P1 退场；`OpenPickedFile` 在 P3 移除「本地文件 Output Tab」前**强制完整保留安全防线**，P3 随 Output 一起退场 |
| `ShellFolderPickerProtocol.cs` / `ShellFolderPickerBridge.cs` | 204 | 主工作台 WebView2 ↔ 原生 Windows 文件夹选择框安全桥 | **留本地（可选增强）或退场** | 极薄无业务耦合；Web 已有 `GET /api/filesystem/directories` 自动降级，去留交 **U3** 拍板 |
| `StartupPanelPresenter.cs` / `StartupPhaseActivity.cs` | 627 | 13 阶段启动面板文案/步骤条/错误翻译与 Core 日志阶段解析 | **留本地（启动器）** | 长期保留，保障 Core 启动与排障体验 |
| `SkeletonSettingsStore.cs` / `WorkbenchAppearance.cs` / `ShellLayout.cs` | 192 | 壳外观持久化、明暗主题映射与窗口尺寸护栏 | **留本地（启动器）** | 长期保留 |
| `Design/DesignTokens.cs` / `ThemeResourceAudit.cs` / `XamlLiteralLint.cs` | 352 | WinUI 壳字体/圆角/主题色编译测试门禁 | **留本地（启动器）** | 长期保留（防止薄壳 XAML 在高对比/主题切换下回归） |
| `RealtimeShellGuard.cs` | 100 | 实时桌面助手防误报接管纯规则过滤器 | **留本地（随 U4 决定）** | 与 `RealtimeDesktopShellMonitor.cs` 同命运 |

#### C. 其他 `PuddingDesktop.*` 配套组件与 `WpfArchive` 链接文件

| 工程 / 目录 | 文件数 / 行数 | 当前职责 | 终局归属 | 说明与演进阶段 |
|---|---:|---|---|---|
| `PuddingDesktop.Guardian` | 10 文件 / 1,268 行 | 独立 BCL 守护进程：隔离构建、健康探针、程序集回滚 | **留本地（启动器守护）** | 长期保留；远期同步支持 Linux Headless Core-Only 模式 |
| `PuddingDesktop.ExitObserver` | 2 文件 / 40 行 | 独立进程退出观测器（记录退出码与异常现场） | **留本地（启动器观测）** | 长期保留 |
| `PuddingDesktop.Diagnostics` | 2 文件 / 184 行 | 零依赖运行现场日志（`DesktopRunJournal`） | **留本地（启动器观测）** | 长期保留 |
| `PuddingDesktop.CapabilityHost` | 4 文件 / 337 行 | WinUI `DispatcherQueue`、托盘通知、系统对话框/剪贴板包装 | **留本地（浏览器与壳设施）** | 长期保留，P3–P4 按需清理不再使用的系统弹窗包装 |
| `PuddingDesktop.WpfArchive`（**被 WinUI 链接编译部分**） | 66 文件 / 10,716 行 | `Core`(1,054) / `Configuration`(386) / `Bootstrap`(2,215) / `Runtime`(941) / `Diagnostics`(34) / `Hosting`(68) / `Browser`(4,730) / `Debug`(1,288) | **P4 拆分扶正 + 清理** | 将启动器/监督与浏览器桥代码迁入正式无 UI 组件（如 `PuddingDesktop.Launcher`），清理不再需要的 `Debug` 反向代理与旧 WPF UI（剩余 ~7,484 行 XAML/VM 归档或移除） |

---

## 三、「浏览器模块」的准确边界核盘

用户明确提出：「shell 就是一个纯粹的启动器了，除了浏览器模块。」经逐工程核盘仓库内全部 `PuddingBrowser*`、`Pudding.Desktop*` 与 `PuddingComputer*` 代码，**必须把“真正属于桌面壳独有的浏览器模块”与“在 Core 侧运行的浏览器编排”及“历史错位寄生模块”精确切分**：

### 3.1 浏览器生态全景分层图

```mermaid
flowchart LR
    subgraph CoreSide["Core 侧（跨平台，留在后端）"]
        AT["PuddingBrowser.AgentTools\n8项浏览器工具\n(注: RenderPanel/Inspect 须在 P2 迁出)"]
        AUTO["PuddingBrowser.Automation + Authorization\n策略 / 域名准入 / 委派编排"]
        BB["PuddingHost/BrowserBridge\nRemoteBrowserRuntime + 命令路由"]
        EXT["PuddingBrowser.Extension 服务端桥\n直连用户本机 Chrome/Edge 扩展"]
    end

    subgraph DesktopOnly["桌面壳独有（必须留在 PuddingDesktop）"]
        WIN["PuddingBrowser.WinUI (187行)\nWinUI 控件宿主与截图可见性检测"]
        WV2["PuddingBrowser.WebView2 (2,857行)\n持久化 Cookie/登录态 WebView2 驱动"]
        SURF["Pudding.DesktopSurface.Browser (1,573行)\n9项能力映射与 PageVersion 权威投影"]
        SVC["Pudding.DesktopService (6,556行) + DesktopConnection (3,086行)\n目标注册表 / 租约 / 操作账本 / gRPC 通道"]
        BRG["BrowserWorkspaceController + BridgeClient (4,730行)\n页面生命周期 / 人工接管 / WebSocket 桥"]
    end

    subgraph Adjacent["相邻但不属于浏览器模块"]
        COMP["PuddingComputer.* (~6,175行)\nOS 截屏 / UIA / 键鼠 Worker"]
        RT["PuddingRealtimeAgent + ShellMonitor\n实时桌面助手（默认关闭）"]
    end

    AT --> AUTO --> BB
    BB <-->|"认证跨进程协议"| BRG
    BB <-->|"能力通道 gRPC"| SVC
    SVC --> SURF --> WIN --> WV2
```

### 3.2 为什么「浏览器模块」必须留在桌面壳里（不可搬上 Web）

以下 5 项能力属于操作系统与原生浏览器引擎层面的物理约束，Web 前端页面（受浏览器同源策略与 `X-Frame-Options` / `CSP frame-ancestors` 限制）无法替代：

1. **绕过 `iframe` 禁嵌限制加载任意第三方网站**：几乎所有现代站点（抖音、GitHub、飞书、银行/SaaS 后台）均禁止被 Web `iframe` 嵌入；只有桌面原生 WebView2 才能正常渲染任意第三方站点并与用户同屏交互。
2. **持久化独立登录态与安全隔离**：桌面壳为第三方浏览器维护**独立于可信 Web 工作台的 WebView2 UserDataFolder 环境**，既能持久保存用户的网站 Cookie/登录态（方便人机共视操作），又与带 JWT 的可信工作台严格进程/存储隔离。
3. **原生 CDP / DOM 级确定性操控与 `PageVersion` 绑定**：`browser_snapshot`、`browser_locate`、`browser_interact`、`browser_wait_for`、`browser_screenshot` 依赖 WebView2 原生 CDP/DOM 桥与带 `PageVersion` 防错点的状态权威（`BrowserPageLifecycle` / `BrowserRuntimeDesktopSurface`）。
4. **一键「人工接管（Takeover）」**：遇到登录验证、滑块/验证码、二次确认或支付操作时，用户可在同屏浏览器工具栏一键暂停 Agent 控制权，人工操作完成后再交还 Agent。
5. **系统级截图真实 DPR 与裁剪**：`PuddingBrowser.WinUI` 结合窗口布局与真实 DPI 采集有效截图并发布为 Core 的 `vision-artifact`。

### 3.3 核盘发现的两处边界污染（须在分期中清理）

1. **`RenderPanelTool.cs` 与 `PanelInspectTools.cs` 错位寄生在 `PuddingBrowser.AgentTools` 中**：
   - `PuddingBrowser.AgentTools/code_map.md` 已明确标注它们「不操作浏览器，读写 `IPanelCanvasStore`」。P2 交互画布上 Web 时应将这两个画布工具迁移到独立的画布/面板工具模块，恢复 `PuddingBrowser.AgentTools` 职责纯洁性。
2. **`ChannelDocumentCapabilitySurface.cs` 与 `ChannelPanelCapabilitySurface.cs` 挂载在 `PuddingHost/BrowserBridge` 中**：
   - 过去因文档预览和交互画布活在桌面壳里，借用了浏览器能力通道推送“开文档/刷画布”信号。P2/P3 上 Web 后改为 Web SSE/SignalR 实时推送，能力通道回归纯粹的「浏览器 + 最小壳设施」。

### 3.4 浏览器模块的终局范围总结

- **留在桌面壳（必备）**：独立第三方 WebView2 浏览器面板（地址栏、前进/后退/刷新、新建页签、Cookie 清理、人工接管 Toggle）+ `PuddingBrowser.WinUI` / `.WebView2` + `DesktopSurface.Browser` + `DesktopService` / `DesktopConnection` + 浏览器 Bridge 客户端。
- **留在 Core（不变）**：8 项 `browser_*` Agent 工具、域名授权策略、`BrowserBridge` 路由、以及可独立于桌面壳工作的本机 Chrome/Edge 扩展桥（`PuddingBrowser.Extension`）。
- **明确划出浏览器模块**：交互画布（`Panel`）、制品库（`Artifact`）、文档预览（`Document`）、本地文件预览（`Output`）、终端（`Terminal`）以及 Windows UIA 桌面自动化（`PuddingComputer.*` / `PuddingRealtimeAgent`）。

---

## 四、多端与远程访问能力矩阵及降级策略

面向三类终端：**本机桌面（WinUI Shell）**、**局域网 / 远程桌面浏览器**、**手机浏览器**（复用现网 `viewport.ts` 断点 `<768px` 与 `ResponsiveOverlay.tsx`）。

> **核心原则**：**业务能力 100% 三端一致**（受同一套多用户 RBAC 控制）；仅 OS 原生与桌面浏览器宿主能力允许按端分级，且所有不支持的能力**必须诚实降级或替代，绝不静默失效或报技术栈错误**。

| 能力域 | 本机桌面（WinUI Shell） | 局域网 / 远程桌面浏览器 | 手机浏览器（`<768px`） | 降级 / 替代与安全约束 |
|---|---|---|---|---|
| **核心业务工作台**（Chat、任务看板/审批流、工作流、记忆/Auto-Dream、多用户 RBAC） | 完整（主工作台 WebView2） | **100% 等价** | **完整核心闭环**（单栏/抽屉自适应，高密度表转卡片列表） | 同一套 React 前端与 JWT 鉴权，零功能分叉 |
| **制品库（Crafts）**（浏览、搜索、详情、血缘树、重命名、回收站、5 图元标注再加工） | 完整（Web `/crafts`） | **100% 等价** | **完整**（2 列瀑布/网格 + 480px WebP 缩略图 + 触控标注） | 网格强制缩略图省流量；原图下载走 60s 一次性签名票据 `download-ticket` |
| **交互画布（Panel）与标注回传** | 完整（Web 沙箱画布） | **100% 等价** | **支持查看 + 基础点/框标注**（窄屏切换查看/标注模式） | 彻底淘汰 `pudding-image://` 与本地 `.annotations.json`；全走鉴权 API + `SandboxedHtml` |
| **工作区文件、Git & GitHub 协作、交付物预览** | 完整（Web 抽屉 + 并排副栏） | **100% 等价** | **支持只读浏览、Diff 行内视图、批注与签收**（`<760px` 自动行内 Diff） | 物理路径展示受 `ws:files.physical_path.view` 门控；文件传输均走受鉴权接口 |
| **绑定项目目录（文件夹选择）** | 优先原生 Windows 文件夹框（`ShellFolderPickerBridge`，若 U3=A），超时自动降级 | **服务端目录树浏览**（`GET /api/filesystem/directories`）+ 路径校验 | **服务端目录树浏览**（仅限授权管理员/负责人） | 权限由服务端强制判定；`no-transport` 时同步走服务端目录树，零报错 |
| **在资源管理器定位 / 本地默认程序打开** | **P1/P3 退场**（制品与本地文件改走 Web 下载/预览；仅保留代码/工作树可选「复制路径」或受控 IDE 跳转） | **替代：下载原文件 / 新标签安全预览**（`CSP: sandbox` + `nosniff`） | **替代：系统下载 / 新标签预览** | 彻底消除本地路径泄漏与 `explorer.exe` / `UseShellExecute` 攻击面 |
| **本地图片打开与展示** | 走受鉴权 HTTP API + `usePrivateImage`（Bearer → Blob URL） | **100% 等价** | **100% 等价** | 统一强制魔数校验、防 SVG 内联 XSS、支持 `ETag`/`304` 缓存 |
| **剪贴板（复制代码/路径/链接/日志）** | 完整（Web Clipboard API + 壳兜底） | HTTPS 走 `navigator.clipboard`；局域网 HTTP 降级为 `execCommand('copy')` + 选中提示框 | 一键复制按钮 + 轻量 Toast；非 HTTPS 回落可长按复制浮层 | 严禁复制明文密钥/Token（MCP 密钥仅创建当次允许） |
| **系统托盘与后台常驻** | **独有**：最小化到托盘保持 Core 常驻，托盘右键打开/退出 | **无需客户端保活**：Core 常驻主机，浏览器关页后后台任务与事件继续推进 | **无需客户端保活**：随时重连恢复会话与任务进度 | 明确区分「关闭窗口」与「停止服务端 Core」 |
| **实时提醒与通知** | 托盘气泡（`DesktopTrayIcon.ShowBalloon`）+ Web 顶栏「待我处理」红点 | HTTPS 下可选 **Web Notification API**；HTTP 下退化为网页标题未读计数 + 站内 SSE 红点/Toast | 站内「待我处理」红点 + **外部消息渠道兜底推送**（飞书 / 钉钉 / Slack） | 通知发送失败不中断主流程 |
| **人机共视 Agent 浏览器** | **独有完整体验**：右侧独立 WebView2 同屏浏览 + 一键「人工接管」+ 实时 Cookie 控制 | **远端间接驱动**（当主机桌面壳在线时）：Chat 中调用 `browser_*` 工具，查 `browser_screenshot` Artifact 与操作回执；**无桌面节点时提示需本机壳在线** | **同远程浏览器**（看截图与回执卡片，不支持直接操作原生 WebView2 窗口） | 浏览器扩展（Chrome/Edge）仅限本机直连；远程人工接管属远期评估项（见 U5） |
| **Core 启动、故障修复与程序更新** | **独有冷启动与自救**：启动状态面板、启动设置、最小运行中心、Guardian 接管 | Core 在线时经 `/runtime-management`、`/diagnostics` 与 `bootstrap_reboot` 触发受控升级/重启；**Core 宕机时无法远程拉起** | 仅查看状态与接收告警；高危运维操作建议桌面端执行 | 严格遵循 `Admin` 权限与 Guardian 本机安全边界 |

---

## 五、分期演进路线（P0–P4 垂直薄片，可独立交付与回退）

每期均设计为**端到端可演示、可独立验收、具备明确回退点**的垂直切片，不搞跨季度大爆炸重构。

```mermaid
flowchart LR
    P0["P0 终局基线拍板\n确认 U1-U8\n冻结组件与迁移边界"]
    P1["P1 制品库上 Web\n(#498)\n服务端存储 + /crafts + 迁移"]
    P2["P2 画布与标注上 Web\n5图元标注 + Panel API\n拆除本地面板侧信道"]
    P3["P3 桌面工具区收敛\n文档/文件归 Web\n壳右侧仅留浏览器"]
    P4["P4 桌面壳工程清债\n解耦 WpfArchive\nHeadless / 移动端打磨"]

    P0 --> P1 --> P2 --> P3 --> P4
```

### P0 · 产品终局拍板与规范冻结（前置门禁，无代码改动）

- **范围**：
  - 用户审阅并拍板本规划第六节 **U1–U8**；
  - 依据拍板结果微调 `#498` 方案文档（`Docs/12_features/2026-12-29-制品库上移Web端方案.md`）中的对应分支，解除 `#498` 的 waiting 状态。
- **依赖**：无。
- **回退点**：纯规划文档，可随时修订版本，零线上影响。
- **验收标准**：U1–U8 全部形成明确结论并记入本规划「定稿记录」或 ADR；既有冲突文档标注“由本规划演进/取代”。

---

### P1 · 制品库（`PanelCraftStore`）上移 Web 端（即 `#498` 落地）

- **范围**：
  - 抽取零依赖纯 BCL 组件 `Source/PuddingCrafts.Contracts`（`PanelCraft`、血缘深度计算、5 图元 `0..999` 归一化标注契约，为 P2 复用铺路）；
  - Core 新增 `workspace_crafts` SQLite 表、`WorkspaceCraftStorageService`（原图/WebP 缩略图/配额/回收站）、`WorkspaceCraftApiController`（全鉴权 + 60s 下载票据）与本机存量幂等迁移服务（`import-local` + `import`）；
  - Web 前端新增 `/crafts` 页面（响应式网格/详情抽屉/血缘树/回收站/下载与新标签预览）、对话图片一键收藏、独立可复用的 **Web 5 图元标注再加工弹窗**；
  - 桌面壳移除原生 XAML 制品库列表与 `PanelCraftStore` 写路径，工具区「制品库」临时改为跳转/嵌入 Web `/crafts`（标记为 P3 待撤过渡态），同步退场 `ShellFileLaunch.SelectCraft`（按 U2/U3）。
- **依赖**：P0 确认（尤其是 U2、U3、U6、U8）。
- **主要风险与缓释**：
  - *存量本机制品丢失或血缘断裂* → 迁移服务只读源 `{DataRoot}/crafts`，先 `dryRun` 报告、逐件 `SHA-256` 校验、绝不删源目录、落 `.migrated.json` 回执；
  - *桌面交互画布尚未上 Web，P1 期间仍需保存制品* → P1 提供极薄的临时 `ShellBridge` 保存通道交主工作台调用服务端 API，P2 画布上 Web 后即拆。
- **回退点**：
  - 源目录 `{DataRoot}/crafts` 完好未删；新增表 `workspace_crafts` 与 `/api/workspaces/{ws}/crafts` 均为纯增量。若桌面壳收敛异常，可单次 `git revert` 桌面壳子卡并经 Guardian 回滚程序集，不丢任何用户数据。
- **验收标准**：
  - 非本机远程浏览器（及手机窄屏）可完整完成：浏览制品 → 查看血缘树 → 5 图元标注再加工 → 生成第 2 版 → 下载原图 / 新标签预览 → 软删与回收站恢复；
  - 本机存量迁移二次重跑 100% 幂等；
  - 匿名请求全 `401`、`ReadOnly` 写请求 `403`、`ShellFileLaunch.OpenPickedFile` 单测不退化。

---

### P2 · 交互画布（Panel）、标注与图片通道全面上移 Web 端

- **范围**：
  - 服务端升级 `IPanelCanvasStore` 与 `PanelCanvasApiController`：
    - 补齐**工作区作用域 + 多用户 RBAC 鉴权**（解决当前 `api/panels` 未按工作区隔离的历史缺口）；
    - 新增画布快照推送（SSE/事件流，替代桌面 2 秒轮询）与受鉴权标注读写 API（`PUT /api/workspaces/{ws}/panels/{id}/annotations`，替代 `{DataRoot}/panels/panel-{id}.annotations.json` 磁盘侧信道）；
    - 将 `RenderPanelTool.cs` 与 `PanelInspectTools.cs` 从 `PuddingBrowser.AgentTools` 迁出至独立画布工具模块；
  - Web 前端将现有 `chat/panel/`（`PanelView`、`SandboxedHtml`、`AnnotationEditor`）与 P1 沉淀的 **5 图元标注层** 融合为统一的 **Web 交互画布视图**（挂接在 Chat 中央并排副栏或独立标签页）：支持渲染 Agent 推送的 HTML 画布、5 图元标注（同步回服务端供 `read_panel` 读取）、前端离屏烧录并上传 `vision-artifacts` 插入对话、一键「保存到制品库」、导出独立 HTML；
  - 桌面壳整组移除 10 个画布/标注/本地图文件（`PanelImageBridge.cs`、`PanelAnnotation.cs`、`PanelCanvasDocument.cs`、`PanelCanvasFeed.cs`、`PanelImageSource.cs`、`PanelMarkRetention.cs`、`PanelAnnotationSnapshotWriter.cs`、`PanelCanvasRestore.cs`、`PanelCanvasState.cs`、`PanelCanvasTheme.cs`，合计 ~2,643 行）与 `MainWindow.xaml.cs` 中 ~940 行画布代码，并拆除 P1 的临时 `ShellBridge` 保存通道与 `pudding.composer.insert`。
- **依赖**：P1 完成（复用标注契约与 Web 5 图元标注组件）。
- **主要风险与缓释**：
  - *Agent 渲染任意 HTML 画布的 XSS 风险* → 严格复用 `SandboxedHtml`（隔离 `iframe sandbox` + 独立 origin/CSP，严禁注入主工作台 DOM，不暴露 `localStorage` JWT）；
  - *既有 `render_panel` / `read_panel` 技能与提示词兼容性* → 保持工具入参/出参与 `0..999` 归一化标注 JSON 格式 100% 向后兼容，仅底层存储与渲染面切到 Web。
- **回退点**：
  - 后端画布 API 升级与前端 Web 画布视图先行上线验证（双轨并存开关，此时桌面壳尚未删旧代码）；确认远程与本机 Web 画布通过端到端验收后，再在独立子卡中删除桌面侧 10 个文件。删代码前随时可切回旧通道，删后可经 Guardian 回滚程序集。
- **验收标准**：
  - 远程浏览器与本机桌面均能完整跑通：`render_panel` 推画布 → 实时浮现（零轮询延迟） → 用户画 5 图元标注 → Agent 调用 `read_panel` 精准读回 0–999 坐标 → 烧录带入对话或保存为制品库第 1 版；
  - 桌面壳不再读写 `{DataRoot}/panels/`，不再注册 `pudding-image://`。

---

### P3 · 桌面右侧工具区收口与启动器极简化

- **范围**：
  - **收口文档与本地文件预览到 Web**：
    - 确认 Web 端中央并排副栏（`PreviewDrawer` 演进 + 12-27 文件抽屉/交付物预览）完全覆盖原桌面 `ToolTabKind.Document`（`/doc-preview` 包装）与 `ToolTabKind.Output`（本机文档/日志预览）场景；
    - 拆除 `ChannelDocumentCapabilitySurface` / `ChannelPanelCapabilitySurface` 及跨 WebView2 互斥桥 `pudding.docPanel.opened` / `pudding.toolPanel.opened`；
    - 移除桌面端 `Output` 本地文件预览 Tab 及 `ShellFileLaunch.OpenPickedFile`（至此 `ShellFileLaunch.cs` 整体功成身退）；
  - **收敛桌面壳右侧面板为纯粹的「浏览器模块」（按 U1=A）**：
    - 移除多品类工具工作区注册表与首页卡片（`ToolWorkspaceTabs.cs`、`ToolWorkspaceLayout.cs`、`ToolAvailabilityCatalog.cs`、`ToolTabItem.cs`、未接线的 `Terminal=Deferred` 占位入口）；
    - 右侧滑出栏简化为单一职责的 **「Agent 浏览器面板」**（快捷键 `Ctrl+T` 展开/收起，含地址栏、多页签、人工接管开关、Cookie 清理、分隔条拉宽）；
  - **启动面板与运行中心微调（按 U7）**：确认 Core 故障自救路径（启动/停止/重启/改 DataRoot/看原始日志）完整无回归。
- **依赖**：P2 完成；Web 端文件抽屉与中央并排副栏（12-27 一期）可用。
- **主要风险与缓释**：
  - *习惯用 `Ctrl+O` 在壳里开本机任意文件的老用户不适应* → 在 Web 文件抽屉与交付物预览提供等效上传预览/工作区浏览，并给清晰一次性引导提示；
  - *误伤浏览器能力通道接线* → 拆离文档/画布表面前，确保 `DesktopSurface.Browser` 与 `PuddingBrowser.*` 测试全绿，并走外部 Guardian 两段式真机回归。
- **回退点**：
  - 每次拆除一类 Tab（先 Document → 再 Output → 最后多工具容器外壳）拆分为独立提交；若任一环节验收不通过，按提交回滚对应 XAML/CS 即可，不涉及数据库迁移。
- **验收标准**：
  - `MainWindow.xaml.cs` 行数降至 ≤ 1,600 行，不再包含任何业务 UI 或磁盘业务存储；
  - `EnforceShellBoundary` 保持 0 违规；
  - 外部控制器完成全套生命周期验收（`test-pudding-guardian.ps1` + `test-pudding-desktop-launcher.ps1`）与真实 Agent 浏览器 8 工具 + 人工接管回归。

---

### P4 · 桌面壳工程清债、解耦 `WpfArchive` 与多端/无头演进

- **范围**：
  - **彻底清债 `PuddingDesktop.WpfArchive`**：
    - 将目前被 `PuddingDesktop.csproj` 通过 `<Compile Include>` 链接编译的 **66 个文件（10,716 行）** 拆迁为边界清晰的独立纯工程：`PuddingDesktop.Launcher`（Core 监督、单实例、配置、Bootstrap）与 `PuddingDesktop.BrowserBridge`（WebView2 桥与命令派发）；
    - 评估清理仅用于旧调试态的 `WpfArchive\Debug`（反向代理 / 前端监督器，由 `dev-up.py` 统一承担）与剩余 ~7,484 行旧 WPF XAML/VM 归档代码；
  - **移动端与远程体验专项打磨**：
    - 补全远程 HTTPS 下的 Web 剪贴板/通知增强、非 HTTPS 局域网下的平滑降级提示、移动端 Chat/任务/制品库手势与离线重连体验；
    - 核验 **无桌面壳 Headless 模式**（纯 `PuddingAgent` 运行在 Windows 服务器或远期 Linux NUC）下全部 Web 业务功能 100% 可用（仅浏览器工具按需提示无在线桌面浏览器节点）。
- **依赖**：P3 完成。
- **主要风险与缓释**：
  - *`WpfArchive` 拆分引发测试工程路径或命名空间变动* → 遵循 `AGENTS.md` 组件化交付规程（S1–S4 先独立测试，再 S5 接入 `PuddingDesktop`，保持串行构建）。
- **回退点**：工程重构分批 PR 合并，每批均须全量通过 `Tests/Pudding.CapabilityAndDesktopCore.Tests` 与 Guardian 隔离验证。
- **验收标准**：
  - `PuddingDesktop.csproj` 零 `<Compile Include="../PuddingDesktop.WpfArchive/...">` 链接；
  - 无桌面壳纯 Core 启动场景下，远程桌面浏览器与手机浏览器完成全业务冒烟（Chat、任务、审批、Git、制品库、交互画布）全部通过。

---

## 六、与既有产品文档的一致性审查与取代关系

经逐篇核盘仓库实际路径与正文，以下明确本规划与既有 5 份核心文档的**对齐项**与**被取代的旧结论**：

| 既有文档（核实后的仓库真实路径） | 对齐与延续的结论 | 被本规划取代 / 修正的旧结论 |
|---|---|---|
| **[ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md](ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md)** | 全面延续其最高原则：「WinUI 只承当 Shell，业务界面留在 Web，Core 为独立进程」。 | 纠偏 2026-10 月期间桌面侧回流长出的 3,000+ 行本地业务代码（制品库/画布/标注/本地文件 Tab），将「业务全上 Web，壳只留启动器+浏览器」固化为不可逆终局红线。 |
| **[PuddingAgent产品定位与架构基线-2026-11-30.md](../07_architecture/PuddingAgent产品定位与架构基线-2026-11-30.md)** 及日志 **[2026-11-30-产品定位基线文档与工程盘点.md](../00_changelog/2026Year/11/2026-11-30-产品定位基线文档与工程盘点.md)**<br>*（路径核盘纠偏：任务卡原引 `Docs/11_design/2026-11-30-产品定位基线文档与工程盘点.md` 不存在，实际位于 `07_architecture/` 与 `00_changelog/2026Year/11/`）* | 延续 Core 6 项不可变硬核、事件驱动长程推进、三层 RSI、Guardian 守护及远期 **Linux NUC 7×24 Headless Core** 路线。 | ① **取代「纯个人本机单机工作站」默认假设**：产品已演进为支持**多用户 RBAC + 局域网/远程多端协同**的 Studio，个人仍是核心高频场景，但所有新旧业务数据与界面均按多端/多用户标准建在 Core + Web；② 桌面壳瘦身为「启动器 + 浏览器模块」后，反向扫清了 Core 脱离 Windows 桌面独立运行的 UI 阻碍。 |
| **[2026-12-11-PuddingStudio产品架构演进方案.md](../00_changelog/2026Year/12/2026-12-11-PuddingStudio产品架构演进方案.md)** 及主方案 **[PuddingStudio产品架构与核心能力演进方案-2026-12-11.md](PuddingStudio产品架构与核心能力演进方案-2026-12-11.md)** | 全面延续 PuddingStudio 品牌、四大一等公民（主智能体/Task/Workflow/Event）、统一执行桥、Auto-Dream 记忆闭环与 Web 工作台演进。 | 补齐 12-11 方案未涵盖的**桌面壳清算空白**：明确终结「Web 在建 Studio 工作台、Desktop 还在维护第二套右侧工具区」的双轨割裂状态。 |
| **[2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md](2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md)** | 延续「默认安静的 Chat 首屏 + 右侧 5 抽屉 + 中央并排副栏 + 持久标签页 + 底部 4 面板 + 统一资源引用」布局，以及「不做重度手工 IDE」边界。 | ① **调整画布与制品库优先级**：12-27 将 `Canvas 画布` 列为 P2 远期；本规划为收口桌面 2,643 行遗留画布与 741 行制品库资产，前置为 **P1 制品库上 Web + P2 交互画布/标注上 Web**；② **正式取代桌面 `ToolTabKind.Document`（`/doc-preview` 壳包装）**，文档预览统一由 12-27 中央并排副栏承接；③ 12-27 提到的「本地打开」能力收敛为本机受控增强，远程统一降级为下载/在线预览。 |
| **[2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md](2026-12-28-多用户权限治理-任务提报审批流与智能体安全边界方案.md)** | 全面延续四层 RBAC、任务审批流、零匿名接口红线及 `ws:files.physical_path.view` 物理路径分级展示策略。 | 补齐 12-28 方案在桌面端的最后盲区：原桌面本地模块（`PanelCraftStore`、`PanelCanvasFeed`、`PanelAnnotationSnapshotWriter`）均绕过多用户与工作区隔离，P1–P2 上 Web 后全部纳入 `WorkspaceRouteAuthorizationFilter` 与多用户审计体系。 |

---

## 七、需用户拍板清单（U1–U8，请确认选项后再拆卡）

以下 8 项涉及最终产品形态与取舍，**本规划不替用户猜测**，请逐项确认（如无异议可直接回复「U1–U8 全选 A」或仅列出改选项）：

| 编号 | 决策点 | 选项 A（推荐） | 选项 B（备选） | 影响范围 |
|---|---|---|---|---|
| **U1** | **桌面壳右侧「工具区」终局形态** | **彻底退场多品类工具容器**：壳右侧只保留一个「Agent 浏览器」滑出/停靠面板（`Ctrl+T` 开关），文档/画布/制品/文件/终端全部统一在 Web 主工作台内 | 保留桌面壳右侧多品类 Tab 框架，但内部页面全部改嵌 WebView2 路由（仍维护跨 WebView2 同步复杂度） | P1 过渡形态、P3 瘦身幅度（是否删除 493 行 Tab 注册表与 660 行壳布局） |
| **U2** | **桌面壳离线业务能力** | **零本地业务缓存**：Core 离线时壳只提供启动状态/故障修复/运行中心/启动设置，**不保留**本地只读制品库等孤岛缓存 | Core 离线时在壳内保留本机 `PanelCraftStore` 只读快照 | 决定 `PanelCraftStore` 本地磁盘代码与 `SelectCraft` 是彻底退场还是保留只读分支（同 `#498` D2） |
| **U3** | **本机原生文件动作去留** | ① 制品库「资源管理器定位（`SelectCraft`）」与本地文件预览（`Output` / `OpenPickedFile`）随 P1/P3 退场；② **仅保留极薄的 `ShellFolderPickerBridge`**（绑定工作区项目目录时弹 Windows 原生目录框，远程自动降级服务端目录树） | 连 `ShellFolderPickerBridge` 也一并退场，本机与远程 100% 统一用 Web 服务端目录树（壳内零业务通信桥） | 工作区路径选择体验与 `shellBridge.ts` 保留程度 |
| **U4** | **「实时桌面助手 / Computer 自动化」与桌面壳的关系** | **严格区分职责**：桌面壳核心只承诺「启动器 + 浏览器模块」；`RealtimeDesktopShellMonitor`（311 行）与 `PuddingComputer.*` 保持**默认关闭的可选本机扩展边界**（远期按需独立进程化） | 将实时桌面助手纳入桌面壳正式常驻模块（扩大桌面壳长期维护范围） | 桌面壳边界纯度与长期演进复杂度 |
| **U5** | **浏览器模块的远程能力边界** | **本阶段仅支持远程间接触发 + 截图/回执回传**（本机壳在线时远程 Chat 可驱动浏览器，不开发远程实时视频流接管；无桌面节点时诚实提示） | 在本路线中新增 P5 远程浏览器实时视频流/远程人工接管规划 | 远程访问工作量与架构复杂度 |
| **U6** | **制品库与交互画布的归属维度** | **按工作区（Workspace）隔离**并接入多用户 RBAC（天然适配团队协作、`vision-artifacts` 晋升与 12-28 权限治理） | 按用户个人账号全局共享（跨工作区可见，脱离工作区权限隔离） | P1（`#498` D1）与 P2 的 API 路由、DB 主键、磁盘路径与前端切换 |
| **U7** | **桌面壳「运行中心」保留粒度** | 壳内**仅保留最小故障自救面板**（Core 状态、启动/停止/重启/退出、原始启动日志与启动设置）；CPU/内存曲线、节点管理与高级诊断收口到 Web `/diagnostics` 与 `/runtime-management` | 保持现有 4 指标卡完整原生运行中心不变 | 启动器 XAML 瘦身幅度与维护双份运维界面的成本 |
| **U8** | **存量本机数据迁移策略** | ① **制品库（`{DataRoot}/crafts`）提供无损幂等迁移**（默认不迁 `_trash`、跳过 `.svg` 防 XSS 并输出清单，原目录只读保留备份）；② **交互画布（`{DataRoot}/panels`）属临时态不做历史迁移**，P2 升级即切 Web | ① 制品库连同 `_trash` 一起迁移（或放行 `.svg` 仅附件下载）；② 交互画布历史也做迁移 | P1（`#498` D4）与 P2 迁移研发成本 |

---

## 八、与 `#498`（制品库上 Web）的定位关系与范围调整建议

经核盘，当前 `master` 已有 `#498` 方案初稿 [2026-12-29-制品库上移Web端方案.md](2026-12-29-制品库上移Web端方案.md)（提交 `cf60537`，643 行）。将其放进本产品终局蓝图中审视：

### 8.1 `#498` 在本规划中的定位

- **`#498` 是终局路线的 P1 首期落地切片**，具有最高先行价值：
  1. 远程刚需最强、桌面耦合最清晰（仅 `PanelCraftStore` + `MainWindow` 制品面板）；
  2. 它抽取的 `0..999` 归一化 5 图元标注契约与 Web 标注再加工组件，直接成为 **P2 交互画布上 Web** 的可复用基座，避免重复造轮子；
  3. 它是检验「桌面壳本地存储 → 服务端多用户工作区真源 + 远程无损体验」的首个端到端样板。

### 8.2 对 `#498` 现有方案的 5 项范围调整建议（待 #499 拍板后修订）

现有 `#498` 方案（`cf60537`）的后端存储设计、14 端点冻结级 API 契约、RBAC 矩阵、下载票据与幂等迁移引擎整体扎实可复用，**但须按本终局规划做以下 5 点收敛调整，避免 P1 做出 P2/P3 就要推翻的临时工程**：

| 序号 | 现有 `#498` 方案设计 | 按 `#499` 终局规划的调整建议 | 收益 |
|---|---|---|---|
| **1** | 桌面壳子卡 5 计划把 `ToolTabKind.Artifact` 改为常驻 WebView2 嵌入 `/crafts?embedded=1` | 若 **U1=A** 拍板，P1 阶段无需把壳右侧「制品库」打造成长期功能面：改为**轻量化过渡重定向（或临时嵌入）并显式标注 `P3 待退场`**，节省嵌入式样式与双向同步投入 | 避免为即将拆除的桌面工具区外壳投入冗余适配 |
| **2** | 桌面壳交互面板「保存到制品库」新增 `ShellBridge` 双向消息协议（`pudding.craft.saveRequest/Result`） | 保留该桥接但**严格限定为 P1→P2 的极薄过渡桥**（只传必要载荷，不扩状态机），在代码中显式注释「P2 画布上 Web 后整体删除」 | 防止过渡协议固化成长期历史债 |
| **3** | 前端标注弹窗（`CraftReworkModal`）直接面向制品库场景封装 | 要求在 P1 实现时将其拆为**独立的通用 Web 5 图元标注层组件**（底图/画布容器与标注编辑解耦，统一 `0..999` 归一化契约） | **P2 交互画布上 Web 直接复用**，零重复开发 |
| **4** | `/chat` 侧栏新增「制品库」并列按钮（原 D3） | 对齐 [12-27 工作空间扩展规划](2026-12-27-PuddingStudio-Chat与工作空间扩展规划.md) 的「右侧 5 抽屉 + 中央并排副栏」收敛原则：独立路由 `/crafts` 不变，Chat 内入口明确与「交付物/侧栏导航」协同定位，点击制品支持在中央并排副栏预览而不打断对话 | 避免 Chat 顶栏/侧栏再次出现重复入口堆砌 |
| **5** | `#498` 内部自建 D1–D4 拍板表 | **合并收口至 `#499` 的 U1–U8**：原 `D1 → U6`、`D2 → U2`、`D3 → 调整项 4`、`D4 → U8`。待用户对 `#499` 拍板后，只需对 `#498` 文档做一次轻量修订即可直接拆 5 张子卡开工 | 用户只需拍板一次，杜绝跨卡片反复确认 |

---

## 九、下一步动作建议

1. **请用户审阅并拍板第七节 U1–U8**（可一次性确认默认推荐，或针对单项指定 B 方案或补充约束）。
2. **拍板确认后**：
   - 将本规划 `status` 由 `proposed` 更新为 `active`，并正式在相关既有文档补充“演进/取代”交叉索引；
   - 按第八节 5 项调整微调 `#498` 方案文档，解除 `#498` 依赖阻塞并拆出 P1 实施子卡；
   - P1 验收后再依次立项 P2（交互画布/标注上 Web）、P3（桌面工具区收口）与 P4（`WpfArchive` 解耦清债）。
