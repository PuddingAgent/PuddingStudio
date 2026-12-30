---
title: PuddingStudio 总体规划总纲（产品终局、架构分层、执行网络与统一演进路线）
author: default.global_general-assistant.87f0a1726cb543f7a969d3448fcd6c59
date: 2026-12-30
last_reviewed: 2026-12-30
status: active
description: "整合 2026-12-29 至 12-30 共 10 篇专项规划与 2026-12-11 旧总纲为唯一权威入口（#554）：给出一页纸总体蓝图、截至 master c5d3001 的已落地里程碑与旧结论取代清单、统一 M0-M5 分期时间线、11 篇子方案索引、去重合并的 Q1-Q12 待用户拍板总清单、核心风险依赖及首批 8 张可开工实施卡建议。"
categories: [docs, features]
tags: [pudding-studio, master-plan, roadmap, architecture, distributed-nodes, web-first, governance]
related_docs:
  - Docs/12_features/2026-12-29-PuddingStudio产品终局与分期路线规划.md
  - Docs/12_features/2026-12-29-制品库上移Web端方案.md
  - Docs/12_features/2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md
  - Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md
  - Docs/12_features/2026-12-29-出站地址安全策略改造方案.md
  - Docs/12_features/2026-12-29-Worktree复用池-构建缓存与SSD写放大治理方案.md
  - Docs/12_features/2026-12-30-架构分层与耦合治理规划方案.md
  - Docs/12_features/2026-12-30-节点工具层扩展与通用工具迁移规划方案.md
  - Docs/12_features/2026-12-30-瘦节点与胖节点架构决策与开源方案调研.md
  - Docs/12_features/2026-12-30-工作节点管理与Web管理界面规划方案.md
  - Docs/12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md
  - Docs/12_features/ADR-Desktop-Shell-WebUI-Separate-Core-2026-09-29.md
  - Docs/09_audit/2026-12-30-520-新建工作节点与智能体绑定端到端评估报告.md
  - Docs/09_audit/2026-12-30-分布式执行节点控制面与节点代理安全评审报告.md
  - Docs/10_conventions/组件化交付规程.md
  - Docs/10_conventions/Source工程分层门禁.md
related_files:
  - build/layer-manifest.props
  - build/LayerGateExemptions.props
  - Source/PuddingPlatformAdmin/package.json
  - Source/PuddingNode.Protocol/Protos/node.proto
  - Source/PuddingTools.Routing/RemoteToolRouter.cs
  - Source/PuddingCore/Tools/ToolExecutionLocality.cs
  - Source/PuddingPlatform.Persistence/PuddingPlatform.Persistence.csproj
  - Source/PuddingDesktop/MainWindow.xaml.cs
slug: features-puddingstudio-master-plan-554-2026-12-30
draft: false
---

# PuddingStudio 总体规划总纲

> **关联任务卡**：**#554**（P1 · 规划整合） · **核盘基线**：`master = c5d3001`（2026-12-30 22:20，前端 `Source/PuddingPlatformAdmin` 版本 `v9.0.0`）
> **文档定位**：本文是 PuddingStudio 的**唯一顶层总规划与实施总入口**，将 2026-12-29 至 12-30 产出的 10 篇专项方案及 12-11 旧总纲收敛为**一张蓝图、一条统一时间线（`M0–M5`）、一张已落地与取代核盘表、一张去重待拍板总清单（`Q1–Q12`）**。各子领域技术细节见第四节索引链接，本文不重复抄写正文。
>
> > [!IMPORTANT]
> > **2026-12-30 23:05 战略优先级校准（用户拍板 · 现行最高排期口径）**
> > 1. **单机一键启动愉悦优先**：绝大多数场景为单台电脑完成全部工作，**近期研发重心全面收拢到单机产品打磨**（业务全上 Web、桌面壳极简一键启动、前端一致性、任务/验收体验、本地资源与成本护栏）；默认单机模式下普通用户**零分布式概念负担**（不暴露控制面/工作节点/配对复杂度）。
> > 2. **控制面与工作节点（多设备分布式 Node）降为低优储备，并非否决**：暂缓多设备分布式节点的新增特性与存量迁移（如 `#512`、节点增量工具层 `#531 NTL-03~08`、节点 Web 增强 `#514 NUI-06/08`、托管 CLI 远端网关 `ARCH-N03` 及 `#500` 容器沙箱），保留为后续随时可重启的远期能力。
> > 3. **代码层坚持低耦合模块化重构不动摇**：继续高优推进 `#536` 架构分层与耦合治理（`L0–L6` / `F0–F3`），控制面与工作面保持清晰接口契约、默认走零网络开销的进程内本地实现，保证未来需要多设备扩展时零返工。

---

## 一、一页纸总蓝图（产品形态 · 架构分层 · 执行网络）

**核心原则**：**Core 是唯一业务/记忆/密钥真源，Web UI 是全端唯一业务工作台，Windows 桌面壳严格收敛为「启动器 + 浏览器模块」，跨设备算力统一走「瘦节点主干（`pudding-noded`）+ 受控受限自主」反向 mTLS 执行网，所有分层与安全边界由编译期门禁强制。**

```mermaid
flowchart TB
    subgraph CLIENTS["全端统一业务入口（Web-First · 零本地业务孤岛 · F0-F3 前端分层）"]
        W_DESK["本机主工作台\n(Desktop 内嵌 WebView2)"]
        W_REM["局域网 / 远程桌面浏览器\n(Chrome / Edge / Safari)"]
        W_MOB["手机浏览器\n(<768px 响应式)"]
    end

    subgraph SHELL["Windows 专属桌面壳（PuddingDesktop.exe · 仅做两件事）"]
        SH_L["1. 启动器\n单实例 / 托盘 / Core 监督\nGuardian 8200 交接 / 最小自救"]
        SH_B["2. 浏览器模块\n人机共视 WebView2 / 人工接管\n(远期可拆独立程序或由扩展替代)"]
    end

    subgraph CORE["PuddingStudio 控制面 Core（跨平台唯一大脑 · L0-L6 编译期单向分层）"]
        L5["L5 传输 API 层：统一鉴权 HTTP/SSE/WS · 零匿名 · 多用户 RBAC"]
        L4["L4 控制面编排层：任务看板/审批 · Goal · Workflow · Hub · 节点调度"]
        L3["L3 执行内核层 (纯 Sdk)：Agent Loop · Hook · 防火墙 · ToolExecutionLocality 路由"]
        L2["L2 持久化与适配器层：Persistence(SQLite) · 制品库(#498) · Gateway · Node.Control"]
        L01["L0/L1 零依赖契约与纯引擎：Execution/Tools/Config 契约 · 记忆/检索/补丁/策略内核"]
        L5 --> L4 --> L3 --> L01
        L4 --> L2 --> L01
    end

    subgraph FABRIC["混合分布式执行网络（瘦节点主干 · 零入站 NAT 反连 · mTLS gRPC 443）"]
        N_LX["L1 Linux 物理机 / 独立 VM\npudding-noded · 原生 40 工具\n单独占或本地 WarmWorktreePool"]
        N_WIN["L1 Windows / macOS 专机\nWinUI 串行构建 / Xcode 签名\nWebView2 能力侧路由 (Taint 保护)"]
        N_L2["可选 L2 Docker/Kata 容器 (#500)\npudding-noded --mode=sandbox\n--internal 零直连 + EgressProxy"]
        N_LX -.->|"UDS 多路复用 (禁 L3 DinD)"| N_L2
    end

    W_DESK & W_REM & W_MOB -->|"HTTPS + JWT / 60s 下载票据"| L5
    SH_L -->|"--desktop-child + Guardian"| CORE
    SH_B <-->|"认证能力通道"| L2
    N_LX & N_WIN -->|"主动反连 mTLS · op_id 幂等续传 · 零 LLM 密钥落盘"| L2
```

### 三端与七层不可突破硬边界

| 边界对象 | 必须承担 | 严禁承担（门禁/红线） |
|---|---|---|
| **Core 控制面（L0–L6）** | 全部业务状态机、六层记忆、SQLite/制品库/画布真源、LLM KeyVault、多用户 RBAC、审批防火墙、出站安全策略（`#494/#495`）、调度与审计 | 不依赖 WinUI/WPF 控件；**L3 Runtime 禁 Web SDK / EF Core / Roslyn / Win32**；**L6 Host 禁 Controller 与 `PlatformDbContext` 直查**（`PUDDING001–003` 强制） |
| **Web UI（F0–F3）** | **100% 业务工作台**：Chat、任务、工作流、Git/GitHub、文件、制品库、交互画布、工作节点管理、诊断与运维；三端一致、缺能力诚实降级 | 禁 `services/ → components/\|pages/` 反向依赖、禁循环依赖（`PUDDING004` SCC=0）；不把 Windows 壳能力当主路径前提 |
| **Windows 桌面壳** | ① Windows 专属启动器（托盘/单实例/Core 监督/Guardian/最小自救）；② 浏览器模块（独立 Cookie WebView2 + 人工接管）；③ 极薄原生目录选择桥 | **零本地业务存储**（不读写 `{DataRoot}/crafts` 或 `panels`）；**零原生业务 UI**；不引 `PuddingCore`；实时桌面助手/Computer 不纳入正式模块 |
| **薄执行节点（`pudding-noded`）** | 贴近数据的文件/补丁/检索/多方言 Shell/后台终端/Git 原生工具（`#531`）、`op_id` 断线续传、受控托管 CLI（L1）、本地热工作树池与 `NodeEgressGuard` | **零平台记忆、零长期 LLM/渠道密钥、零审批自裁权、零入站监听端口**；永久禁跨设备共享 worktree、禁 `--privileged`/DinD、禁暴露 Guardian/KeyVault/Plugin 装载 |

---

## 二、已落地里程碑核盘与旧结论取代关系（截至 `c5d3001`）

### 2.1 2026-12-29 ~ 12-30 已合入 `master` 成果核盘（避免重复规划或返工）

> ⚠️ **现网发布状态红框提醒**：下表 12-30 合入的后端治理、节点能力与前端 **`v9.0.0`** 均已在 `master`（`c5d3001`）落盘并通过隔离单测/门禁，但**尚未经 Guardian `frontendMode=build` 统一发布到运行中生产 Core，现网 4 台在线节点（`asus-a`/`asus-b`/`win-a`/`e2e-520`）亦待滚动替换新版 `pudding-noded`**。

| 领域 | 已合入 `master` 关键卡号与提交 | 现场核盘量化成果 |
|---|---|---|
| **架构分层与耦合治理（`#535` / `#536`）** | **`ARCH-G01` ~ `ARCH-G14` 全部 14/14 合入**（`f2850f3` 至 `c5d3001`） | ① `PUDDING002/003` 上线，分层豁免 **`73 → 46`**；② `PuddingHost` 直接 DI **`772 → 113`**（单文件最高 `430 → 32`），迁出 Controller/DbContext/Connectors/Storage/BrowserBridge，新增 HostedService Profile；③ `PuddingRuntime` 切纯 SDK（0 Controller / 0 EF / 0 Roslyn / 0 Finance / 0 Win32），传递闭包 **`52 → 45`** 且 `linux-x64` 0 错误；④ `PuddingDesktop` 脱钩 `PuddingCore` + 隔离 `Pudding.Legacy.P2P`；⑤ `RemoteToolRouter` 迁出 Host → `L3 PuddingTools.Routing`，`WorkspaceTextPatch`/`PuddingGrep` 共享 L1；⑥ `PuddingPlatform.Persistence`（L2）首阶段拆出（229 文件/105 DbSet）；⑦ `AgentExecutionService`（2,806→745 行入口）与 `SqliteTaskPipelineService`（3,861→622 行）完成第一阶段拆解；⑧ `GoalPolicy` 合轨 + 11 个测试工程归档（`Source` 171→160，闭包外 33→21）；⑨ **前端 `PUDDING004` + `api.ts`（5,688→10 行重导出，拆 10 域 18 文件最长 530 行），SCC `8 → 0`，版本升至 `v9.0.0`**。 |
| **出站安全策略改造（`#493`）** | **`#494` / `#495` / `#496` / `#497` 4/4 合入**（`7062f15` ~ `cd863b7`） | 四路径判定模型（直连/代理/TUN 假 IP/出口 IP）、废除单域名硬编码、`networkScope`（`public`/`private`/`local`）三池隔离、管理端口定向保护、前端配置与脱敏诊断全闭环。 |
| **分布式节点底座与运维（`#501` / `#514`）** | `#503–#507`、`#509–#511`、`#513`、`#515–#519`、`#521–#525`、`#529–#530`、`#549–#551` 全部合入 | N0 契约/CA/Broker/Scheduler + `pudding-noded`（实测 63 MiB RSS / 0.414 ms LAN RTT）+ 控制面 TLS/mTLS + Rotate（`#515`）+ Git 安全基线（`#516`）+ 工作区授权与审计（`#517`）+ 工具审计补 `node_id`/出站拦截（`#521`）+ 普通命令重启续传（`#522`）+ Codex 首轮分类（`#523`）+ **NUI-02 强制解绑（`#519`）、NUI-03 绑定/预警/override UI（`#518`）、NUI-04 真实 RTT/磁盘/重探测（`#525`）、NUI-05 活跃 Op 取消/审计/SSE（`#530`）、NUI-07 运维向导/强确认（`#529`）**。 |
| **节点工具层 Wave 0（`#531`）与 `#520` 根治** | **`#533`（NTL-01）+ `#534`（NTL-02）+ `#520` 报告 + `#549/#550/#551`** 全部合入 | ① `#533` 引入显式 `ToolExecutionLocality`（176 项全覆盖：工作区 53 / 控制面 107 / 侧路由 16），修复 11 项控制面工具误杀、阻止静默回退本机，并**从源码根治 `#520/#528` 路由回落根因**（原 `HostToolContributions` 覆写 `SourceKind="Plugin"`）；② `#534` 落地 `node.proto` 工具协商/多 Shell 探测/硬链接拦截/环境白名单/吊销即时取消/Linux cgroup 回收；③ `#549` 常驻智能体自动确保 `MainSessionId`、`#550` `IsEnabled` 可空保原值、`#551` `systemd.sh --user` 兼容共享挂载卷。 |
| **工作台底座体验** | `#466`、`#473`、`#485/#486_01–09`、`#490`、`#429` 已合入 | Web 安全响应头、任务状态词表与活动 Diff、Git 控制台 v2（分支/Worktree/GitHub/性能体检）、工作区定时计划均已落盘。 |

### 2.2 与旧总纲及各历史结论的取代关系

1. **与 2026-12-11 旧总纲 [`PuddingStudio产品架构与核心能力演进方案-2026-12-11.md`](PuddingStudio产品架构与核心能力演进方案-2026-12-11.md) 的关系**：
   - **完整继承（仍为领域底座）**：PuddingStudio 品牌定位、四大一等公民（主智能体 / Task / Workflow / Event）、`IAgentRuntimeBridge` 统一执行桥（向下 ACP / 向上 MCP）、事件驱动 Auto-Dream 记忆闭环、可嵌套确定性 Workflow 树。
   - **正式取代与升维**：本文档**取代 12-11 文档作为 PuddingStudio 唯一顶层总规划**（建议将 12-11 文档降级标注为「领域核心模型参考基准」），补齐其完全空白的五大维度：① 桌面壳业务清算与 Web-First 多端收敛；② 多用户 RBAC 与安全红线（`#444/#466/#494/#495`）；③ 异构多设备瘦节点执行网络与容器沙箱；④ Worktree 复用池与 SSD 写放大治理；⑤ L0–L6 / F0–F3 编译期强制分层体系。
2. **已被明确取代的历史结论清单（实施时严禁再按旧稿执行）**：

| 被取代的旧结论 | 原出处 | 新权威结论（现行唯一口径） |
|---|---|---|
| 胖节点 P2P 联邦（每节点带完整 Core + mDNS 发现） | `01总览与分层`、`07协作网络与治理` | **正式否决并隔离**（`#532` + `ARCH-G04` 已迁入 `Pudding.Legacy.P2P`）；统一走瘦节点 `pudding-noded` + 受限自主。 |
| 容器代理 `pudding-sandboxd` 与宿主机代理 `pudding-node-agent` 分设两套二进制 | `#500` 初稿 | **统一收口为单一跨 OS 代理 `pudding-noded`**（`#501 T1`），容器仅为其 `--mode=sandbox` 形态。 |
| 制品库/交互画布需开发本机 `{DataRoot}/crafts` 存量迁移服务（`import-local`） | `#498` 初稿（原 D4） | **已取消（`#499 U8` 直接丢弃）**：升级后工作区云端库从干净空库起步，保留常规上传 API，原旧目录留盘不搬、绝不自动删除。 |
| 桌面壳保留多品类工具区、`Artifact` 嵌 WebView2 或离线本地制品缓存 | `#498` 初稿（原 D2/D3） | **已取消（`#499 U1=A / U2=A / U4`）**：壳右侧收敛为纯 Agent 浏览器，零本地业务缓存，入口统一归 Web 主工作台。 |
| 出站策略对 `api.deepseek.com` 硬编码白名单 + 全局禁 `:8080` + 代理下强制查本地 DNS | `#465` / `#467` | **已被 `#494–#497` 全面替换**：四路径判定 + `networkScope` 三池隔离 + 管理端口定向拦截。 |
| `#532 ARCH-N01` 认为 `#520` 绑定未路由原因未查明需另开修复卡 | `#532`（基线 `1147df9`） | **源码根因已由 `#533`（`81cbb6e`）修复**；现仅需 M0 统一发布后做一次生产 `e2e-520` 复验即可闭环。 |
| `#535` 规划中的「四巨头未拆/前端 `api.ts` 5,688 行/10 个环」作为待办总表 | `#535`（基线 `46b9b99`） | **14/14 主体已落地**；剩余深化项收敛为 `G12-B/C/D`（Platform Api/App 拆库 + 46 条豁免归零）与 `G13` 留白（`ContextCompactionService` 等）。 |

---

## 三、统一分期演进路线图（`M0` → `M5`）

将所有分散分期编号（`#499 P0–P5`、`#500 E0–E4`、`#501 N0–N4`、`#514 NUI`、`#531 NTL`、`#532 ARCH-N`、`#535 ARCH-G`、`#526` 3 批次、`Worktree` Phase 1–4）归并为**单一顺序时间线 `M0–M5`**，每期具备清晰范围、前置依赖、完成定义与独立回退点：

```mermaid
flowchart LR
    M0["M0 基线收口与发布\nc5d3001 + v9.0.0 上线\nQ1-Q12 拍板 + #520 复验"]
    M1["M1 三线并行止血与闭环\n#498 制品库上Web + #531 工具层\nWorktree池 + #526第一批"]
    M2["M2 业务全上Web与壳瘦身\n#499 P2画布 + P3工具区退场\n#526第二批体验驾驶舱"]
    M3["M3 工程清债与边界清零\n#499 P4拆WpfArchive\nG12-B/C/D豁免归零 + 多端打磨"]
    M4["M4 Linux闭环与异构混排\n#499 P5a/b + #501 N2/N4\n代码索引/侧路由 + #526第三批"]
    M5["M5 可选容器沙箱与壳分叉\n#500 E1-E3 / #501 N3\n扩展v3或独立BrowserHost"]

    M0 --> M1 --> M2 --> M3 --> M4 --> M5
```

### 各方案旧编号 → 统一期次映射与执行规格表

| 统一期次 | 合并吸纳的原方案阶段/编号 | 本期核心交付范围 | 前置依赖 | 完成定义（DoD） | 回退点 |
|---|---|---|---|---|---|
| **M0 · 现网发布与拍板收口** | `#499 P0` · `#514 NUI-01` · `#520` 生产复验 · 已合入的 `#494–#497` / `#503–#534` / `ARCH-G01–G14` | ① 经 Guardian `frontendMode=build` 将 `master`（含前端 `v9.0.0`、`#533/#534/#525/#530/#521/#549/#550/#551`）统一发布上线；② 滚动替换现网 `pudding-noded` 并完成 `#520` `e2e-520` 远端路由复验；③ 用户审阅本总纲并拍板 `Q1–Q12`。 | 现有在途卡空闲窗口 | Guardian `phase=healthy`；浏览器可见 `v9.0.0` 与 `/execution-nodes`；`e2e-520` 实测 `node_id == e2e-520`；`Q1–Q12` 形成最终决议。 | `bootstrap_reboot(action="rollback")` 一键恢复上一健康包；节点保留旧二进制备份。 |
| **M1 · 单机产品打磨 + 远程制品库 + 磁盘/成本底盘**（分布式节点增量功能调低优先级至 M4 储备） | `#499 P1`（`#498_01–04`） · `Worktree Phase 1–4` · `#526_01/#526_02` · `#536` 耦合深化（`G12-B/C/D`、`G13-B`） · `#555` 多用户/分诊/发布中心<br>*(原 `#531 NTL-03–08` / `#514 NUI-06/09` / `#532 ARCH-N03` 降为低优储备，不抢占 M1 主线)* | **聚焦单机一键愉悦与代码低耦合**：<br>① **Web 制品库（`#498`）**：`PuddingCrafts.Contracts` + 12 端点 API + `/crafts` + 通用 5 图元 `CanvasAnnotation` + 桌面移除本地 `PanelCraftStore`/`SelectCraft`；<br>② **底盘与质量止血（`#526` 第一批 + `Worktree` 池）**：`WarmWorktreePool` 热槽位池 + 同盘 `pnpm` 指纹免重装 + 自动 GC + 预算软告警/硬熔断 + 统一前端设计系统与视觉烟测门禁；<br>③ **代码低耦合重构（`#536`）与核心产品功能（`#555`）**：继续推进 `PuddingPlatform` 三权分立与执行服务解耦，确保控制面与工作面保持清晰进程内接口契约。 | M0 完成；其中 `#498`、`#526_01/#526_02`、`#536` 与 `#555` 均无分布式待拍板阻塞，立即可推 | 单机一键启动零分布式概念干扰；远程浏览器/手机跑通制品库全闭环；工作树总占用 ≤12 GB、单任务 SSD 写入降 ≥80%；视觉回归门禁接入 CI；代码层分层豁免持续清零。 | 各线独立特性开关与组件回退；`#498` 纯增量新表且不删旧 `{DataRoot}/crafts`；已合入的分布式节点底座默认关闭/静默保留，不影响单机路径。 |
| **M2 · 交互画布/工具区全面上 Web + 体验驾驶舱** | `#499 P2`（画布上 Web） · `#499 P3`（工具区收敛） · `#526_03/#526_04/#526_05`（第二批体验） | ① **画布上 Web**：`IPanelCanvasStore` 工作区 RBAC + SSE 推送 + 标注写回 API，复用 M1 `CanvasAnnotation` 替代桌面 10 个画布文件与 `pudding-image://`，拆除 P1 临时保存桥；<br>② **壳右侧收口**：文档/本地文件预览归 Web，`ShellFileLaunch.cs` 整体退场，移除多品类工具区注册表，右侧仅留独立 `BrowserPanel`，`MainWindow.xaml.cs` 压至 ≤1,500 行；<br>③ **体验三件套**：三层渐进式披露（简约/Studio Pro）、注意力驾驶舱（One Inbox/车队雷达/简报）、验收加速器（30 秒看懂三件套 + 截图批注打回）。 | M1 完成（复用 `CanvasAnnotation` 与设计基元） | 远程完整跑通 `render_panel → 标注 → read_panel → 存制品`；`MainWindow.xaml.cs ≤ 1,500` 行、`EnforceShellBoundary` 0 违规；外部控制器通过 `test-pudding-guardian.ps1` 与浏览器 8 工具回归。 | 画布先双轨验收再独立提交删壳代码；工具区按 `Document → Output → 容器外壳` 分提交可单步 revert。 |
| **M3 · 桌面工程清债、Platform 三权彻底分立与多端收口** | `#499 P4` · `#535 G12-B/C/D` & `G13` 留白 · `#514 NUI-08` · `#532 ARCH-N02` | ① 拆迁 `WpfArchive` 66 个链接文件为独立 `PuddingDesktop.Launcher` + `PuddingDesktop.BrowserBridge`，清理旧 WPF 残骸；<br>② 完成 `G12-B/C/D`（`PuddingPlatform.Api` L5 拆库、`Application` L4 分域、剩余 SQL 下沉、`LayerGateExemptions` `46 → 0`）；<br>③ 无桌面壳 Headless Core + 移动端深打磨、默认节点策略与并发配额（`NUI-08`）、归档清理 `Pudding.Legacy.P2P` 入口并刷新 `01总览与分层` / `架构.md`。 | M2 完成 | `PuddingDesktop.csproj` 零 `WpfArchive` 链接；`LayerGateExemptions = 0`；无壳纯 Headless Core 下 Web/手机全业务冒烟 100% 通过。 | 按工程分批 PR 合入，每批全跑 `test-reference-direction-gate.ps1` 与 `PuddingDesktop.Tests`。 |
| **M4 · Linux 开发测试闭环 + 低优储备：控制面/工作节点增量与异构混排** | `#499 P5a/P5b` · `#501 N2/N4` · `#512 N1-g` · `#531 NTL-03–09` · `#514 NUI-06/08/09` · `#532 ARCH-N03/N04` · `#500 E0` 共享基座 · `#526_06`（第三批） | *(按 2026-12-30 23:05 战略校准，多设备控制面/工作节点功能整体收束为低优储备，待单机产品充分打磨且确有多设备刚需时再分批激活)*：<br>① **Linux 一等开发测试（P5a）**：`HubTurnPipe` UDS 跨平台化 + 无 UI Headless Guardian + 非 WinUI 方案 Linux 一键构建/测试/7×24 运行；<br>② **按需激活多设备分布式节点能力**：补齐瘦节点原生工具层（`#531 NTL-03–09`）、节点详情/告警 UI（`NUI-06/08`）、托管 CLI 密钥代理网关（`ARCH-N03`）、存量智能体渐进迁移（`#512`）、异构 VM/物理机混排与 `strict` 防火墙；<br>③ **复利闭环**：人工纠偏自动沉淀为验收规则/Skill（`#526_06`，可不依赖多机节点独立提前落地）。 | M3 完成；按需激活分布式能力前确认 `Q2`/`Q5`/`Q6`/`Q8`–`Q12` | Linux 全栈构建测试 + Headless Core 跑通；多设备节点按需激活后跨 OS 协同跑通且单机一键模式零回归。 | Linux 先作为并行测试环境；分布式节点与远端调度默认关闭，随时可切回单机本地直跑。 |
| **M5 · 可选深水区：每智能体 Docker 容器沙箱 & 远期壳分叉** | `#499 P5c` & 远期浏览器分叉 · `#500 E1–E4` · `#501 N3` | ① **按 `Q1` 拍板激活容器沙箱**：Linux L1 `pudding-noded` 启用 `container-host` 动态派生 L2 Docker/Kata 容器（`--mode=sandbox`、`--internal` 零直连、`PuddingEgressProxy`、`.git/hooks` 只读遮蔽、免进容器 Web CLI 授权中心）；<br>② **按浏览器扩展 v3 成熟度择一**：分叉 (a) 扩展补齐多标签/截图/`wait_for`/远端 WSS 后彻底抛弃桌面壳；或分叉 (b) 将浏览器模块剥离为独立 `PuddingBrowserHost.exe`。 | M4 完成；`Q1`/`Q3`/`Q4`/`Q7` 明确授权立项 | 容器内跑通真实 CLI 卡且云元数据/宿主端口/`.git/hooks` 攻击全拦截；Web 浏览器零 `docker exec` 完成 Codex/`agy` 授权；按智能体 `Execution:Sandbox:Enabled` 可秒切回退。 | 关闭 `runtime.docker` 或 `Execution:Sandbox:Enabled=false` 即刻退回 M4 裸机/VM 模式，零数据迁移。 |

---

## 四、子领域 11 篇规划方案索引表

> 下表覆盖 `#554` 指定的全部 11 篇文档，提供唯一导航入口；具体接口 DTO、协议字段、源码行号与测试矩阵均以各子方案正文为准。

| # | 来源 | 文档链接 | 一句话核心结论 | 统一期次 | 主要依赖 | 当前落地与取代状态 |
|---|---|---|---|---|---|---|
| **1** | `#499` | [PuddingStudio 产品终局与分期路线规划](2026-12-29-PuddingStudio产品终局与分期路线规划.md) | 确立 Core 唯一真源、Web-First 全端界面、桌面壳收敛为 Windows 启动器+浏览器模块，含 6 项跨期体验原则（`#526`）。 | **M0–M5**（主干） | 无 | **U1–U8 已拍板**；仅 `U9` 合并入 `Q1`；`#526` 母卡+6 子卡已建（Backlog 待排期）。 |
| **2** | `#498` | [制品库上移 Web 端方案](2026-12-29-制品库上移Web端方案.md) | 抽 `PuddingCrafts.Contracts`，建工作区隔离 12 端点 API、`/crafts` 与通用 5 图元标注层，取消存量迁移，4 卡垂直落地。 | **M1** | M0 | **已按 U1–U8 定稿（原 D1–D4 全结案，零待拍板）**，终审后即可拆 4 卡开工。 |
| **3** | `#500` | [分布式执行环境与每智能体 Docker 容器沙箱架构方案](2026-12-29-分布式执行环境与每智能体Docker容器沙箱架构方案.md) | 裁决 K3s 式控制面 + 容器内薄代理、大脑/密钥/CoT 归控制面、`--internal`+`PuddingEgressProxy` 及免进容器 Web CLI 授权。 | **M4(E0) / M5(E1–E4)** | M1–M4 | **待拍板（S1–S8 已归并入 Q1–Q7）**；双代理设想已由 `#501` 统一收口为 `pudding-noded`。 |
| **4** | `#501` | [混合分布式执行网络架构方案](2026-12-29-混合分布式执行网络架构方案.md) | 统一跨 OS 薄代理 `pudding-noded`、L1→L2 两级模型、NAT 反连 mTLS、Git 主路径 + 双平面解耦、禁跨设备共享 worktree。 | **M0(N0/N1) / M4(N2/N4) / M5(N3)** | M0 | **已定-1~3 已拍板**；N0/N1 核心底座（`#503–#530`）已合入 `master`；`T1–T9` 已归并入 `Q1–Q11`。 |
| **5** | `#493` | [出站地址安全策略改造方案](2026-12-29-出站地址安全策略改造方案.md) | 确立 HTTPS 证书校验与 SSRF 防线分离、四路径判定、废除白名单、三档 `networkScope` 与脱敏诊断证据。 | **M0（已落地）** | 无 | ✅ **4/4 子卡（`#494–#497`）已全部合入 `master`**，后续由节点 `NodeEgressGuard` / `PuddingEgressProxy` 复用同一内核。 |
| **6** | 写放大 | [Worktree 复用池、构建缓存与 SSD 写放大治理方案](2026-12-29-Worktree复用池-构建缓存与SSD写放大治理方案.md) | 以固定 3–5 槽热工作树池（热复位保留 `node_modules`/`obj`/`bin`）、同盘硬链接与自动 GC 将磁盘压至 ≤12 GB、SSD 写入降 90%。 | **M1** | M0 | 待实施（对齐 `#526_01`）；`#501` 明确仅同机多智能体启用该池，跨设备单独占节点直接单检出。 |
| **7** | `#535` | [架构分层与耦合治理规划方案](2026-12-30-架构分层与耦合治理规划方案.md) | 后端 L0–L6 + 前端 F0–F3 分层与 `PUDDING001–004` 编译期铁闸，拆解四巨头、清零前端 10 环与 8 个半成品组件。 | **M0（主干完成）/ M3（深化）** | 无 | ✅ **`ARCH-G01`~`G14` 14/14 已合入 `master`**（豁免 `73→46`、Host DI `772→113`、Runtime 闭包 `52→45`、前端 SCC `8→0` / `v9.0.0`）；余 `G12-B/C/D` 归 M3。 |
| **8** | `#531` | [节点工具层扩展与通用工具迁移规划方案](2026-12-30-节点工具层扩展与通用工具迁移规划方案.md) | 全盘 176 项工具三档归类（69 远端 / 95 控制面 / 12 永不上节点）、`node.proto` 增量协商、显式 `ToolExecutionLocality` 与 Fail-Closed、9 张拆卡。 | **M0(Wave 0) / M1(Wave 1–2) / M4(P2)** | M0 | ✅ **Wave 0（`NTL-01 #533`、`NTL-02 #534`）已合入 `master`**；Wave 1–2（`NTL-03`~`NTL-08`）为 M1 主力；`NTL-09` 归 M4。 |
| **9** | `#532` | [瘦节点与胖节点架构决策与开源方案调研](2026-12-30-瘦节点与胖节点架构决策与开源方案调研.md) | 11 维度打分（4.45 vs 2.55）+ 15 个主流开源/Agent 平台调研，正面裁决「瘦 node 主干 + 受限自主」，正式否决胖 node。 | **M0（裁决）/ M1(N03) / M3(N02) / M4(N04)** | M0 | **核心裁决生效**（并入 `Q2` 终审确认）；`ARCH-N01` 源码根因已由 `#533` 解决，余 `ARCH-N02/N03/N04` 按 M1/M3/M4 推进。 |
| **10** | `#514` | [工作节点管理与 Web 管理界面规划方案](2026-12-30-工作节点管理与Web管理界面规划方案.md) | 定位 `frontendMode=skip` 漏发根因、规划线上部署与回滚，拆解 `NUI-01`~`NUI-09` 补齐强制解绑/RTT/磁盘/审计/SSE/详情抽屉。 | **M0(部署) / M1(收口) / M3(NUI-08)** | M0 | ✅ **`NUI-02(#519)`/`03(#518)`/`04(#525)`/`05(#530)`/`07(#529)` 已合入 `master`**；待 M0 发布上线、M1 补 `NUI-06`（详情抽屉/SSE 前端）与 `NUI-09` 安全复审。 |
| **11** | 旧总纲 | [PuddingStudio 产品架构与核心能力演进方案（2026-12-11）](PuddingStudio产品架构与核心能力演进方案-2026-12-11.md) | 确立品牌、四大一等公民（主智能体/Task/Workflow/Event）、统一执行桥、Auto-Dream 记忆闭环与可组合 Workflow。 | 领域底座（持续） | — | **已被本总纲取代顶层入口地位**，保留其核心领域模型定义作为长期规范基线（见 §2.2）。 |

---

## 五、已拍板固化基线 & 去重合并「需用户拍板」总清单

### 5.1 已拍板固化基线（15 项，已生效，无需重复讨论）

| 来源与编号 | 已拍板固化结论 |
|---|---|
| **`#499 U1–U8`**（12-29 22:00 拍板） | **U1=A** 壳右侧多品类工具区彻底退场、只留纯 Agent 浏览器；**U2=A** 桌面壳零本地业务缓存；**U3=A+Linux 补充** 退场资源管理器定位/本地文件预览仅留极薄目录选择桥，后期增加 Linux 开发测试；**U4** 桌面壳严格只承载 Windows 启动器+浏览器模块（实时桌面助手/Computer 不纳入正式模块）；**U5=A** 浏览器远程仅间接驱动+截图回执（不做实时视频流接管）；**U6=A** 制品库与画布按工作区隔离+RBAC；**U7=A** 壳运行中心仅留最小故障自救；**U8=直接丢弃** 不做 `{DataRoot}/crafts`/`panels` 存量本机数据迁移。 |
| **`#498 D1–D4`** | 已全部由 `#499 U1–U8` 自动结案（`D1→U6=A`、`D2→U2=A/U3=A/U4`、`D3→U1=A & 12-27`、`D4→U8`），**无残余待拍板项**。 |
| **`#501 已定-1~3`**（12-29 22:36–22:38 拍板） | **已定-1** 永久禁止跨设备共享同一个 worktree，各设备独立维护本地仓库与缓存；**已定-2** 跨设备单智能体默认单检出独占（零 worktree 复杂度），仅同机多智能体启用本地 `git worktree` + `WarmWorktreePool`；**已定-3** 控制面通讯平面与文件分发平面解耦，消息控制面不受文件介质影响。 |
| **战略优先级校准（`Q1 / #499 U9` 拍板）**（12-30 23:05 拍板） | **单机一键启动愉悦体验优先**：绝大多数场景为单台电脑完成工作，近期全力聚焦单机产品打磨与底盘治理；**控制面/工作节点（多设备分布式 Node 及 Docker 容器沙箱）整体降为低优储备（并非否决）**；**代码层继续坚持低耦合模块化重构**（控制面与工作面保持清晰契约接口、默认走零开销进程内本地实现，对单机用户完全屏蔽分布式复杂度）。 |

### 5.2 去重合并后的「需用户拍板」总清单（`Q1–Q12`，共 **12 项**）

> **快速批复方式**：无异议可直接回复「**`Q1–Q12` 全选推荐（A）**」，或仅指出需要调整的编号与选项。所有原编号（`#499 U9`、`#500 S1–S8`、`#501 T1–T9` 及 12-30 追加项）均已 100% 映射归并，零遗漏、零重复。

| 统一编号 | 原编号归并 | 核心决策问题 | 选项 A（推荐） | 选项 B（备选） | 影响面 | 不定将阻塞期次 |
|---|---|---|---|---|---|---|
| **`Q1`（✅ 已拍板校准）** | `#499 U9`<br>`#500 S8`<br>`#501 T8` | **总体排期顺序 & 控制面/工作节点/容器定位** | **已拍板（12-30 23:05）**：**单机一键启动产品打磨优先 + 代码层继续低耦合重构**（M1–M3 全力做产品、Web 收口、Worktree/成本底盘与架构解耦）；**控制面与工作节点的多设备增量功能（`#512`/`#531`/`#514` 后续）及 Docker 容器沙箱（`#500`）统一降为 M4–M5 低优储备（不否决）** | — | 已生效：收拢当前研发火力到单机产品打磨与低耦合重构 | **已定稿，不阻塞 M1–M3** |
| **`Q2`** | `#500 S3`<br>`#501 T1`<br>`#532` | **节点架构终局：瘦节点主干 + 统一代理二进制** | 终审确认 **瘦 node 为绝对主干 + 受限自主（L1 托管 CLI / L2 远期 PTC）**，统一使用单一跨 OS 二进制 **`pudding-noded`**（容器为 `--mode=sandbox`），正式终结并归档早期 P2P 胖节点路线 | 保留胖 node 多 Core 联邦路线，或容器（`pudding-sandboxd`）与物理机/VM（另写代理/`PuddingSsh`）分设两套实现 | 节点工具层、托管 CLI 代理、协议演进与旧 P2P 清理方向 | **阻塞 M1（工具层扩充）/ M3 / M5** |
| **`Q3`** | `#500 S6`<br>`#501 T2` | **两级节点模型 & 禁止特权容器/DinD 红线** | 支持 **L1 宿主节点 → 可选 L2 容器节点**两级模型（控制面平铺调度），**永久禁止 L3 嵌套（DinD）、`--privileged` 与挂载 `docker.sock`**，容器固定非 root + `--cap-drop=ALL` + `--read-only` | 仅允许手工预部署单层节点（不经 L1 派生容器）；或允许开发容器挂载 `docker.sock` 在容器内打镜像 | 宿主机 root 逃逸安全红线与远端 Linux 宿主机高密度沙箱能力 | **阻塞 M5** |
| **`Q4`** | `#500 S1`<br>`#500 S2` | **容器沙箱适用范围 & 首期宿主 OS** | **按智能体/工作区可选**（带一键回退开关）；**Linux 宿主为首期唯一生产级容器宿主**，Windows 宿主保持原生直跑（不强套 Docker Desktop，避免 NTFS/9P 5–10× I/O 衰减） | 全局强制 100% 智能体进容器，或首期同步生产支持 Windows Docker Desktop | Windows 本地开发体验、容器测试矩阵复杂度与灰度回退安全性 | **阻塞 M5** |
| **`Q5`** | `#500 S4`<br>`#501 T7` | **跨节点与容器出站安全力度（守住 `#494/#495`）** | 容器强制 **`--internal` 零直连网 + `PuddingEgressProxy`**；物理机/VM 内置 `NodeEgressGuard` 并显式分级：**专用机/VM 用 OS 防火墙 `strict` 锁定，个人机标 `advisory` 且高安全工作区自动拒派** | 容器用普通 bridge 仅配 `HTTP_PROXY` 环境变量；或物理机不做 `strict/advisory` 分级校验 | 能否从内核层防止云元数据/私网/管理端口逃逸，同时不劝退个人电脑接入 | **阻塞 M4 / M5** |
| **`Q6`** | `#500 S5`<br>`#532 N03` | **外部 CLI 凭据托管 & 免进容器 Web 授权** | **分级托管**：API Key 型 CLI 强制走**控制面/宿主代理层动态注入**（真密钥永不落节点/容器盘，并接入 `PuddingLlmUsage` 统一计费）；OAuth 封闭态 CLI 走 **Web Device-Code / 回调粘贴向导** + 按 `(workspace, actor, agent)` 独立加密卷隔离 | 允许在节点本地落长期明文 API Key，或跨容器共享宿主机 `~/.codex` 等全局凭据目录 | 节点/容器失陷后的密钥爆炸半径、多账号隔离合规性与统一计费闭环 | **阻塞 M1（ARCH-N03）/ M5** |
| **`Q7`** | `#500 S7` | **容器常驻与空闲回收策略** | 常驻智能体按需启动 + **空闲 30 分钟自动 `docker stop`**（释放全部 RAM、保留状态卷，1–2s 秒级唤醒）；短命任务施工队用完即删容器并热复位工作树 | 每个新建智能体分配 7×24 常驻运行容器 | Linux 宿主机内存占用上限与并发智能体密度 | **阻塞 M5** |
| **`Q8`** | `#501 T3`<br>`#501 T9` | **对智能体透明边界、同机协调分工 & 设备显式标识** | ① 智能体侧：工具透明 + 注入 **3 行只读 OS/Shell/工具链摘要** + 严禁暴露主机名/IP/物理路径；<br>② 同机多智能体：**控制面硬协调**（槽位/互斥锁/分支租约唯一权威）+ **Hub 软协作**（业务沟通），仅共享只读/CAS 缓存；<br>③ 设备标识分层显式：管理/审计面展证书绑定不可变 `node_id` + `display_name`，普通成员按 `#444` 脱敏 | 向智能体暴露真实主机名/IP 供其手工选节点，或允许同机智能体自行协商共用可写目录 | 跨 OS 命令一次成功率、消除双头踩踏冲突、满足 `#444` 防拓扑泄露 | **阻塞 M1（NTL-07）/ M4** |
| **`Q9`** | `#501 T4`<br>`#531` | **任务粘性、失联恢复 & 工具不支持时的 Fail-Closed 铁律** | 单阶段强粘性 + 60s 内原地续传 + **严格 Fail-Closed**：绑定远端节点遇到工具/参数不支持或节点失联时，**绝不静默回退 Core 本机或静默热迁移**（彻底失联且无未推改动则显式冷重建，有未推改动转 `Blocked` 人工裁决） | 远端节点不支持某工具或断线时，自动静默回退 Core 本机执行或静默漂移至其他节点重跑 | 防工作区脑裂、防安全边界逃逸、防静默丢未提交代码 | **阻塞 M1（NTL-03~06）** |
| **`Q10`** | `#501 T5` | **跨 NAT 传输协议与严苛代理穿透兜底** | 全节点**零入站端口、NAT 后主动反连**；主协议 **gRPC over HTTP/2 + mTLS（443）**，M4 补可选 `wss://` 兜底（复用 `INodeTransportChannel`） | 控制面直连节点端口，或强制要求用户部署 Tailscale/ZeroTier 组网才能接入节点 | 家庭宽带/公司内网设备零门槛入网体验与外部运维依赖 | **阻塞 M4** |
| **`Q11`** | `#501 T6` | **跨设备文件分发介质组合 & 带宽路由** | **按数据类型分层**：标准 Git（外部直连优先 + 无远端走 Core Smart HTTP 中继）为源码唯一主路径 + `#498`/可选 S3/MinIO 预签名直传为大制品路径 + 受控 CAS 补位非 Git 目录 + Git bundle 为弱网冷启动备选；合法公网依赖经 `NodeEgressGuard` 就地直出（拒全量回传控制面） | 全部代码/大制品/公网依赖强制穿过控制面集中中继 | 云服务器出口带宽成本、大仓同步速度与大二进制吞吐 | **阻塞 M4** |
| **`Q12`** | `#531 P2`<br>`#526`<br>`Worktree 池` | **远端代码索引选型 & `#526`/Worktree 默认参数** | ① 重型代码索引 10 项（M4 `NTL-09`）：优先走**节点增量文件快照同步回控制面索引**（保持薄节点零 Roslyn/Lucene）；<br>② `#526` 6 大体验支柱按 3 批次穿插 M1–M4 推进，本地 `WarmWorktreePool` 默认上限 4 槽（按 `system.json` 可调 2–6 槽），Windows 可选推荐 Dev Drive（ReFS） | 在节点侧部署独立索引侧车服务；或将 `#526` 全部体验/成本熔断项延后至 M4 以后统一启动 | 薄节点体积维护成本、当前本机 SSD 写损耗止血时机与 UI 一致性 | **阻塞 M1（Worktree/预算默认值）/ M4（NTL-09）** |

---

## 六、核心风险与跨期依赖清单

| 类别 | 风险 / 硬依赖 | 触发后果 | 缓释与控制手段 |
|---|---|---|---|
| **发布漂移风险（当前最高）** | 12-30 合入的 `ARCH-G` 14/14、`#533/#534/#525/#530/#521/#549/#550/#551` 与前端 `v9.0.0` 仍在源码态未部署，且 `bootstrap_reboot` 默认 `frontendMode=skip` | 生产仍跑旧 Core/旧前端，继续复现 `#520` 绑定回落与看不到 `/execution-nodes` | M0 严格走两阶段 Guardian `frontendMode=build` 发布 + 滚动替换 `pudding-noded` + 补 `frontendDriftWarning`（`NUI-01`）。 |
| **跨期架构硬依赖** | ① M2 画布上 Web 依赖 M1 `#498_03` 沉淀的独立 `CanvasAnnotation` 5 图元组件；<br>② M3 `WpfArchive` 拆分与 M4 Linux 闭环依赖 M1–M2 彻底清空壳内业务存储与 `pudding-image://`；<br>③ M5 容器沙箱依赖 M4 UDS Hub 与同盘 `WarmWorktreePool` | 倒序施工会造成前端标注组件重写、桌面壳循环耦合反弹或跨 mount `EXDEV` 写放大恶化 | 严格遵守 `M0 → M1 → M2 → M3 → M4 → M5` 依赖链，每期先独立组件 S1–S4 测试再 S5 接入宿主。 |
| **安全红线风险** | ① 共享 `.git` 进容器若未遮蔽 `.git/hooks` 与 `.git/config` 存在宿主机提权风险；<br>② 托管 CLI 节点侧若残留明文 API Key 会突破「密钥不出 Core」铁律；<br>③ `advisory` 节点可 `unset http_proxy` 绕过软出站拦截 | 容器/边缘节点失陷引发宿主机提权、密钥泄漏或内网横向扫描 | M1 落地 `ARCH-N03` 短效代理令牌；M4 落地 `strict` 防火墙分级调度；M5 强制 `.git/hooks` 只读遮蔽 + 宿主 `-c core.hooksPath=/dev/null`；每期收口由安全漏洞智能体独立复审。 |
| **资源与 SSD 写放大风险** | 多智能体并行冷建 worktree 与冷编译（实测滞留 101 GB、单任务 4–10 GB SSD 写入）+ 并行写前端引爆样式/Token 割裂 | 硬盘爆满、SSD TBW 加速损耗、界面风格退化与人工验不动 | 将 `Worktree` 热槽位池、预算硬熔断与统一前端设计系统视觉门禁前置到 **M1 并行底盘**，先止血再扩产能。 |
| **并行改文件冲突风险** | M1 期间多张卡同时推进，易在 `RemoteToolRouter.cs`、`NodeExecutor.cs`、`DistributedNodesController.cs`、`PuddingDesktop.csproj` 产生合并冲突 | 无谓变基与串行构建 `RG1000` 失败 | `PuddingDesktop` 构建/测试/发布强制串行；同工程改造卡按 Wave 错峰派单；`#498` / `#531` / `Worktree 池` 分属不同核心工程可安全并行。 |

---

## 七、首批可开工实施卡建议（校准后优先级 · 只建议、不建卡）

> **说明**：遵循 2026-12-30 23:05 战略优先级校准，**优先队列全面聚焦「单机一键愉悦 + 产品打磨 + 代码低耦合底盘」**；原建议卡中的多设备节点增量项（`#531 NTL-03/04`、`#514 NUI-06`、`#512`）整体降级移入文末**「低优储备队列（非否决）」**，避免分散产品打磨火力。

| 序号 | 建议卡标题 | 归属期次 | 来源拆卡 | 前置依赖 | 阻塞项 | 核心交付一句话 |
|---|---|---|---|---|---|---|
| **1** | `[P0·发布] M0 统一发布窗：Guardian 全量构建部署 Core + Admin SPA v9.0.0（确保单机一键启动顺畅）` | **M0** | `NUI-01` 发布窗 | 在途卡空闲 | 无 | 结束 12-30 源码与现网漂移，补 `frontendDriftWarning`，核验单机模式默认一键启动与零分布式干扰。 |
| **2** | `[P1·后端] 抽取 PuddingCrafts.Contracts 组件与服务端制品库持久化存储` | **M1** | `#498_01` | M0 | 无（U1–U8 已定） | S1–S4 独立验证纯契约组件 → 落 `workspace_crafts` 表、原图/WebP 缩略图/配额/7 天回收站与安全存储服务。 |
| **3** | `[P1·后端] 制品库冻结级 12 端点 Web API、60s 下载票据与四级 RBAC 集成` | **M1** | `#498_02` | 建议卡 #2 | 无（U1–U8 已定） | 实现 `WorkspaceCraftApiController` 12 常规端点（无迁移接口）、17 项冻结错误码与全量 L3 安全集成测试。 |
| **4** | `[P1·前端] Web 制品库 /crafts 页面、升级空态引导与可复用 5 图元标注层（CanvasAnnotation）` | **M1** | `#498_03` | 建议卡 #3（契约冻结可并行） | 无（U1–U8 已定） | 上线 `/crafts` + `/chat` 协同入口 + 独立通用 5 图元标注再加工闭环（供 M2 画布复用），递增前端次版本号。 |
| **5** | `[P1·底盘] Worktree 热槽位复用池、pnpm 同盘指纹免重装与后台自动 GC（止血 SSD 写放大）` | **M1** | `Worktree Phase 1–3` / `#526_01` | M0 | 无 | 在 `PuddingWorkspaceIsolation` 落地 4 槽热复位池、修复 `locked initializing` 僵尸锁、接入定时安全 GC 与预算熔断。 |
| **6** | `[P1·前端底盘] 统一前端设计系统与自动视觉回归门禁（UI 基元库 + 双主题对比度 + 1280×720 烟测）` | **M1** | `#526_02` | M0 | 无 | 终结多智能体并行写前端的样式/状态词/弹窗叠层割裂，合入前自动拦截视觉回归。 |
| **7** | `[P1·低耦合重构] 继续完成 #536 分层收口（G12-B/C/D、G13-B、G15 拆 WpfArchive）` | **M1–M3** | `#536_15–19`（已在看板） | 持续推进 | 无 | 坚持代码层低耦合：完成 Platform 三权分立与桌面壳 Launcher/BrowserBridge 拆分，单机零感知且保留分布式接口接缝。 |
| **8** | `[P1·产品核心] 推进 #555 多用户角色权限、Issue 分诊闸门与制成品发布中心收口` | **M1** | `#555_01–04`（已在看板） | 持续推进 | 无 | 完成产品级权限、分诊与发布体验闭环，与 `#498`、`#526` 第二批体验驾驶舱衔接。 |

> **低优储备队列（控制面与工作节点多设备增量，非否决，待单机产品成熟后按需重启）**：`#512`（存量智能体迁移，已降 P3）、`#531 NTL-03–09`（远端节点文件/Shell/Git/终端/索引工具扩充）、`#514 NUI-06/08/09`（节点详情抽屉/SSE 告警/配额管理）、`#532 ARCH-N03`（托管 CLI 密钥代理网关）、`#500 E1–E4`（每智能体 Docker 容器沙箱）。
