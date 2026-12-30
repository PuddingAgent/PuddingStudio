---
title: PuddingStudio 本机外部平台智能体 MCP 与 Hub 接入设计方案
author: hyfree
date: 2026-12-19
last_reviewed: 2026-12-30
status: proposed
description: "设计 PuddingStudio 面向本机独立外部智能体平台（如 WorkBuddy、Qwen、Claude Desktop、Cursor 等）的本地 MCP/HTTP 接入模式：仅监听 127.0.0.1，聚焦暴露 Studio Hub 协作工具与协议，解决主动接入场景下的双向通信、身份鉴权、权限控制与协作可见性问题，并为二期公网 HTTPS 及受控文件/Shell 工具包（面向 Gemini Windows App 等云端平台）预留统一扩展位。"
categories: [docs, features]
tags: [pudding-studio, mcp, mcp-server, external-agent, hub, local-mode, permissions, collaboration]
related_docs:
  - Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md
  - Docs/12_features/Chat智能体新建与编辑快速权限及默认工具初始化设计方案-2026-12-17.md
  - Docs/12_features/PuddingStudio产品架构与核心能力演进方案-2026-12-11.md
  - Docs/10_conventions/组件化交付规程.md
related_files:
  - Source/PuddingAgentHub.Contracts/IHubTurnEndpoint.cs
  - Source/PuddingAgentHub/HubGateway.cs
  - Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs
  - Source/PuddingPlatformAdmin/src/pages/chat/components/AgentCreateDrawer.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/components/AgentQuickEditDrawer.tsx
slug: features-pudding-studio-local-external-agent-mcp-hub-design-2026-12-19
draft: false
---

# PuddingStudio 本机外部平台智能体 MCP 与 Hub 接入设计方案

> 上位文档：[外部智能体编排环境感知与 Hub 通信交接设计方案](外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md)、[Chat 智能体新建与编辑快速权限及默认工具初始化设计方案](Chat智能体新建与编辑快速权限及默认工具初始化设计方案-2026-12-17.md)。
>
> **本期聚焦「本机模式（`127.0.0.1`）」**：先打通 WorkBuddy、Qwen 等本机独立平台的 Hub 协作接入，同时在协议与权限模型上为二期公网 `https://` + 受控本机文件/Shell 工具包（面向 Gemini Windows App 等云端回连平台）预留统一扩展位。

---

## 1. 背景与接入模式分类

PuddingStudio 已支持将 DSH、Codex、反重力 CLI 等本机命令行工具以「CLI 桥接模式」接入工作区。但在实际使用中，还存在大量**自带界面、自带运行循环的独立智能体平台**（例如本机运行的 WorkBuddy、Qwen、Claude Desktop、Cursor，以及云端驱动的 Gemini Windows App）。

三类外部智能体的运行形态与能力边界截然不同，不应混为一谈：

| 接入模式 | 代表平台 | 谁发起回合 | 网络边界 | 是否需要 Studio 提供文件/Shell 工具 | 阶段 |
|---|---|---|---|---|---|
| **本机 CLI 模式（已有）** | DSH / Codex / 反重力 / Claude Code | PuddingStudio 主动拉起进程（Push） | 本机命名管道 / stdio | 按引擎交集受控挂载 | 已落地 |
| **本机外部平台模式（本期）** | WorkBuddy / Qwen / Claude Desktop / Cursor | 外部平台主动调用 Studio（Pull） | 仅 `127.0.0.1` | **不需要**（平台自带读写与 Shell 工具，仅需 Studio Hub 协作工具） | **一期（本文主攻）** |
| **远端/云端平台模式（预留）** | Gemini Windows App 等 | 外部云端网关回连 Studio（Pull） | 公网 `https://`（如反代 `ddns.morenote.top`） | **需要**（按权限勾选暴露受控的文件读写、Shell 与审批能力） | 二期 |

**核心产品体感**：用户在 PuddingStudio 的「新建智能体」抽屉中选择 **MCP / 外部接入** 模式并勾选权限，拿到专属本地连接配置后填入 WorkBuddy / Qwen。接入完成后，该外部智能体即成为当前工作区的一名正式成员——拥有独立身份、收件箱、同伴通讯录、任务卡协作能力与实时活动记录，用户直观感受到「其他平台的智能体加入了 PuddingStudio 团队并协同工作」。

---

## 2. 目标与非目标

### 一期目标（本机模式）

1. **提供本机 MCP Server 入口**：在 Core 中暴露仅绑定 `127.0.0.1` 的 **MCP Streamable HTTP** 端点（及同语义的轻量本地 HTTP JSON 端点），供本机外部平台直接接入。
2. **统一复用 Studio Hub 能力面**：暴露身份查询、同伴目录、发消息/委派、收件箱读写、阻塞等待回复、任务卡查看与评论、交接单提交等协作工具，全部落在现有 [`PuddingAgentHub`](../../Source/PuddingAgentHub/code_map.md) 与事件账本之上。
3. **务实解决双向通信**：通过「回合内阻塞等待 + 进度心跳」解决外部发起后的同步闭环，通过「持久化收件箱 + 桌面端提醒」解决 Studio 主动找外部智能体的异步协同，并预留可选的 Outbound 唤醒扩展点。
4. **产品化接入与权限控制**：在 Chat 的「新建智能体 / 编辑智能体」抽屉支持创建、配置权限、签发/吊销凭证与一键复制连接配置。
5. **全链路可观测**：外部智能体的所有协作动作实时投影到 PuddingStudio 主 Chat 与协作动态中，可审计、可追溯。

### 一期非目标（留待二期）

- 不在公网暴露端口，不实现 OAuth 2.1 自动发现与公网反代/内置隧道管理（二期面向 Gemini Windows App 等云端平台补齐）。
- 不在本期通过 MCP 对外暴露本机文件读写、Shell 执行或浏览器/桌面自动化工具（数据结构与权限模型先预留开关位，二期复用 `PuddingRuntime/Tools` 与 `ToolApprovalCommandFirewall` 接入）。
- 不通过 UI 自动化强行向第三方桌面 App 输入框灌入消息。

---

## 3. 总体架构

```mermaid
flowchart LR
    subgraph EXT["本机外部平台（WorkBuddy / Qwen / Claude Desktop 等）"]
        MC["MCP Client（Streamable HTTP）"]
        HC["本地 HTTP / Skill 客户端（可选兜底）"]
    end

    subgraph CORE["Pudding Core（仅监听 127.0.0.1）"]
        subgraph SERVER["PuddingMcpServer（独立组件）"]
            AUTH["Token 鉴权 + 绑定 Agent/Workspace + Origin 校验"]
            PROTO["MCP Streamable HTTP（/mcp）+ Progress 心跳"]
            HTTP["本地 JSON API（/api/local-hub/v1/*，共享语义）"]
        end
        subgraph HUB["PuddingAgentHub（既有）"]
            GW["HubGateway：权限校验 + 预算 + 防回环 + 幂等"]
            INBOX["持久化收件箱 + 长等待唤醒事件"]
        end
        subgraph PLAT["PuddingPlatform & UI 投影"]
            MF["MessageFabric / Outbox"]
            TASK["Workspace Tasks"]
            UI["Studio Chat / 协作动态 / 未读通知"]
        end
    end

    MC -->|"POST 127.0.0.1/mcp"| AUTH
    HC -->|"POST 127.0.0.1/api/local-hub/v1/*"| AUTH
    AUTH --> PROTO
    AUTH --> HTTP
    PROTO --> GW
    HTTP --> GW
    GW --> INBOX
    GW --> MF
    GW --> TASK
    MF -->|"触发目标智能体回合"| STUDIO["Studio 内置 / CLI 智能体（鲸鲸 / Codex 等）"]
    STUDIO -->|"回复写入收件箱"| INBOX
    INBOX -->|"唤醒挂起请求 / 推送未读提示"| PROTO
    GW --> UI
```

**架构原则**：
- **协议与业务解耦**：`PuddingMcpServer` 只负责传输协议（MCP Streamable HTTP / 本地 HTTP）、鉴权与心跳保活，不直接操作数据库或绕过 `HubGateway`。
- **单向依赖、组件独立**：严格遵循 [组件化交付规程](../10_conventions/组件化交付规程.md)，先在独立组件内完成契约与内存测试，再接入 `PuddingHost` 装配。

---

## 4. 详细设计

### 4.1 监听与传输协议（本机 `127.0.0.1`）

| 项目 | 设计约定 |
|---|---|
| **绑定地址** | 严格绑定 `127.0.0.1`（IPv4 loopback），默认独立端口或复用 Core 本机控制端口下的专用路由，**严禁监听 `0.0.0.0`**。 |
| **首选协议** | **MCP Streamable HTTP**：单端点 `POST http://127.0.0.1:<port>/mcp`（按 MCP 规范同时支持 `DELETE` 结束会话及 `GET` 服务端事件流用于进度心跳）。 |
| **轻量兜底协议** | **本地 HTTP JSON**：`POST http://127.0.0.1:<port>/api/local-hub/v1/tools/<toolName>`，与 MCP 工具共用同一套入参/出参 Schema，方便暂未支持 MCP、但支持自定义 HTTP / Skill 的本机工具接入。 |
| **防 DNS Rebinding** | 校验 `Host` 必须为 `127.0.0.1` / `localhost`；若请求携带 `Origin` 头，仅放行本机来源，拒绝任意外部网页跨站探测本机端口。 |

### 4.2 身份模型与鉴权

外部平台接入属于**长生命周期的智能体绑定**（区别于 CLI 模式的一次性回合命名管道）：

1. **独立凭据签发**：
   - 每个 MCP 模式智能体创建时生成一对 `(AgentId, AccessToken)`（高熵随机串，前缀如 `pdm_` 便于识别）。
   - 明文 Token **仅在创建或用户点击「重置凭据」时展示一次**；服务端仅持久化单向哈希（如 SHA-256 + 盐）或 DPAPI 密文引用，**不写入环境变量、命令行参数、诊断包或日志**。
2. **服务端强制绑定作用域**：
   - 每次请求通过 `Authorization: Bearer <token>` 认证。
   - 服务端由 Token 反查并锁定 `ExternalAgentBinding { AgentId, WorkspaceId, ActorId, Enabled, AllowedHubPermissions, AllowedToolPacks, BudgetPolicy }`。
   - 请求载荷中**不接受** `from`、`workspaceId`、`actorId` 等身份声明字段，彻底杜绝伪造他人身份或跨工作区越权。
3. **即时生效的启停与吊销**：
   - 在 PuddingStudio 中停用该智能体、修改权限或重置 Token 后，下一次 MCP 工具调用立即生效（返回 `401 Unauthorized` 或 `403 Forbidden`）。

### 4.3 本机模式 Hub 工具集契约

在既有 [`IHubTurnEndpoint.cs`](../../Source/PuddingAgentHub.Contracts/IHubTurnEndpoint.cs) 基础上，面向常驻外部接入智能体提供统一的工具集合（MCP `tools/list` 按当前智能体权限动态裁剪，**无权限的工具不暴露给模型**）：

| 工具名 | 所需权限组 | 语义与关键参数 | 备注 |
|---|---|---|---|
| `hub_whoami` | 基础身份（必选） | 返回当前智能体身份、角色、所属工作区名称与路径、已开放权限清单及简要协作规范 | 外部智能体感知环境的第一入口 |
| `hub_list_peers` | 基础身份（必选） | 列出同工作区有权联系的同伴（`agentId`、名称、角色、类型、在线/忙碌状态） | 仅返回有权联系的同伴 |
| `hub_send_message` | 同伴通信 | 向指定同伴发送异步消息（`to`, `text`, `operationId`, `taskId?`） | 幂等去重；若目标为 Studio 内置/CLI 智能体则自动触发其回合 |
| `hub_read_inbox` | 同伴通信 | 读取发给自己的未读消息列表（`limit?`, `sinceCursor?`） | 返回消息携带 `contentOrigin: "peer"` 标记 |
| `hub_ack` | 同伴通信 | 确认已读消息（`messageIds[]`） | 推进游标，避免重复消费 |
| `hub_wait_inbox` | 同伴通信 | 阻塞等待新消息或指定回复（`correlationId?`, `from?`, `timeoutSeconds` 默认 60、上限 300） | 见 §4.4，等待期间发送进度心跳 |
| `hub_send_and_wait` | 同伴通信 | 发送消息并直接阻塞等待对方回复的组合快捷工具（`to`, `text`, `operationId`, `timeoutSeconds?`） | 最贴合「派活 → 拿结果」单回合闭环 |
| `hub_task_list` | 任务看板只读 | 查看当前工作区可见/分配给自己的活跃任务卡摘要（`status?`, `assignedToMe?`） | 只读 |
| `hub_task_get` | 任务看板只读 | 查看指定任务卡详情、目标与最近评论（`taskId`） | 只读 |
| `hub_task_comment` | 任务看板评论与交接 | 在指定任务卡下追加进展或评审评论（`taskId`, `text`, `operationId`） | 事务内校验归属与频控 |
| `hub_task_create` | 任务管理与派发 | 在当前工作区创建任务/缺陷/需求单（`title`, `type`, `priority`, `description?`, `assigneeAgentId?`） | 复用 `ManageTasksTool` / `ExternalTaskController` |
| `hub_task_update` | 任务管理与派发 | 更新任务单标题、优先级、状态、标签或截止时间（`taskId`, `patch`） | 事务内校验工作区归属 |
| `hub_task_assign` | 任务管理与派发 | 将任务单指派或改派给工作区内指定智能体（`taskId`, `assigneeAgentId`） | 受权限开关控制 |
| `hub_task_launch` | 任务管理与派发 | 触发「就绪可启动」的任务单进入执行（`taskId`） | 需显式授权 |
| `hub_submit_handoff` | 任务看板评论与交接 | 提交结构化交接单（复用 `pudding.handoff/1` 契约） | 便于外部智能体把产出交棒给 Studio 流程 |
| `hub_memory_search` | 记忆检索（默认关） | 只读检索当前工作区授权范围内的记忆图书馆（`query`, `limit?`） | 仅只读，不开放写入 |

### 4.4 双向通信分层方案

针对「外部 → Studio 容易、Studio → 外部难以主动唤醒」的客观约束，按场景分为三层处理：

#### 第一层：回合内同步闭环（`hub_send_and_wait` / `hub_wait_inbox` + 进度心跳）

- **适用场景**：用户在 WorkBuddy / Qwen 中下达任务，外部智能体通过 Hub 把子任务委派给 Studio 里的「鲸鲸」或「Codex」，并等待结果继续推进。
- **执行链路**：
  1. 外部智能体调用 `hub_send_and_wait(to: "codex-assistant", text: "...", timeoutSeconds: 180)`；
  2. `HubGateway` 投递消息并触发 Codex 助手回合，同时在 `PuddingMcpServer` 侧注册基于 `correlationId` 的异步等待器；
  3. 等待期间，每 5–10 秒（或每当目标智能体产出阶段性状态事件时）通过 MCP **`notifications/progress`** 向客户端发送保活进度（如 `「Codex 助手正在运行单元测试…」`），既防止客户端超时断开，又让外部端实时看到进展；
  4. 目标智能体回复写入 Inbox 后，等待器立即被唤醒并返回完整回复；若超时则返回 `status: "pending"` 及 `correlationId`，外部智能体可选择继续调用 `hub_wait_inbox` 或稍后查收。

#### 第二层：空闲态异步收件箱 + 桌面端轻提醒

- **适用场景**：外部智能体当前不在对话回合中，Studio 里的智能体（如鲸鲸）主动 `@WorkBuddy` 发来消息或评审请求。
- **执行链路**：
  1. 消息持久化写入该外部智能体的 **Studio Inbox**，并在 Studio 聊天界面展示明确状态（如「已投递至 WorkBuddy 助手收件箱，等待外部端拉取」）；
  2. PuddingDesktop 在侧边栏智能体头像显示未读计数，并可按用户偏好弹出系统通知；
  3. 通知与会话卡片提供**一键复制拉取指令**（如 `请调用 hub_read_inbox 查看 PuddingStudio 发来的新消息并处理`），用户切到 WorkBuddy / Qwen 粘贴即可续接；若外部平台自身支持定时任务/Hook，亦可自行配置周期拉取。

#### 第三层：预留 Outbound 唤醒适配器（按平台能力渐进扩展）

- 在契约层预留可选接口 `IExternalAgentWakeupAdapter`（默认 `NoOp`）：若未来某个本机平台提供官方本地 Webhook / WebSocket / CLI 唤起接口，可按驱动注册唤醒适配器，在消息入箱时异步推送唤醒信号，升级为全自动双向。

### 4.5 入口位置、可复用客户端风模态设置与「MCP 共享」交互

延续 [Chat 智能体新建与编辑快速权限及默认工具初始化设计方案](Chat智能体新建与编辑快速权限及默认工具初始化设计方案-2026-12-17.md) 的两层界面分工，并明确**前端入口收口与客户端化体验**：

#### 4.5.1 入口位置决策：主入口放 Chat，后台复用同一模态框

| 位置 | 定位 | 交互方式 |
|---|---|---|
| **Chat 工作区（主入口）** | 面向日常高频协作的「MCP 共享」一键入口 | 在左侧智能体栏标题旁（与 `+` 并列）或工作区顶栏提供轻量 **「MCP 共享」** 按钮；点击直接弹出客户端风格模态配置界面，不打断当前对话与任务上下文 |
| **任务管理页（快捷入口，可选）** | 让外部智能体协同管理任务单 | 顶栏快捷操作区可挂同一入口按钮，直接唤起同一个模态框并定位到「MCP 共享」分栏 |
| **管理后台（次级入口 / 高级审计）** | 全局策略、历史审计、吊销全部外部凭证 | 不再单独维护一套偏网页感的表单页，而是**复用同一个模态配置组件**，仅在后台列表页保留批量治理与完整审计日志 |

> **核心设计目标**：将原来的偏网页式后台设置，逐步演进为**类似桌面客户端（VS Code / Cursor / Linear）的可复用模态快速设置中心**。

#### 4.5.2 「MCP 共享」模态配置界面（可复用设置容器）

采用通用 **QuickSettingsModal（左侧分类导航 + 右侧紧凑卡片面板）** 骨架，即改即生效、无需页面跳转：

- **可复用分栏规划**：
  - **MCP 共享**（本期核心）：外部接入开关、端点状态、智能体绑定、权限分组、一键复制带密钥提示词 / MCP JSON、重置或吊销 Token；
  - **常用快速设置（按需迁移）**：后续可将原后台中偏网页感的高频设置项收拢为左侧分栏（如工作区常规、默认模型/快捷参数、自动调度开关、通知偏好等），保持统一桌面客户端手感；
  - **新建 / 编辑智能体抽屉联动**：[`AgentCreateDrawer.tsx`](../../Source/PuddingPlatformAdmin/src/pages/chat/components/AgentCreateDrawer.tsx) 与 [`AgentQuickEditDrawer.tsx`](../../Source/PuddingPlatformAdmin/src/pages/chat/components/AgentQuickEditDrawer.tsx) 中选择「外部接入（MCP / 本机）」时，直接复用同一个 MCP 权限与连接配置子面板。

- **MCP 共享分栏的权限分组（按能力勾选）**：
  - **基础身份与目录**（`hub_whoami` / `hub_list_peers`）：必选锁定；
  - **同伴通信与委派**（`hub_send_message` / `hub_read_inbox` / `hub_ack` / `hub_wait_inbox` / `hub_send_and_wait`）：默认开启；
  - **任务看板只读**（`hub_task_list` / `hub_task_get`）：默认开启；
  - **任务看板评论与交接**（`hub_task_comment` / `hub_submit_handoff`）：默认开启；
  - **任务管理与派发**（`hub_task_create` / `hub_task_update` / `hub_task_assign` / `hub_task_launch`）：**默认关闭、按需显式勾选**（开启后允许外部智能体直接建单、改优先级/状态、指派和启动就绪任务）；
  - **工作区记忆只读检索**（`hub_memory_search`）：默认关闭；
  - *（二期预留分组，本期折叠标注「远端模式即将支持」：工作区文件读写、Shell 命令执行与人工审批、公网 HTTPS 接入）*。

#### 4.5.3 完整交互流程：一键复制「带密钥的接入提示词」

用户理想路径为：**点击「MCP 共享」 → 勾选权限/功能 → 点击「复制接入提示词」 → 直接粘贴给外部智能体（如 Antigravity / WorkBuddy / Qwen）**：

1. 模态框打开后，展示当前选中的外部接入智能体与实时权限开关；
2. 底部主操作区提供两种一键复制输出（与当前权限勾选实时同步）：
   - **「复制接入提示词（含密钥）」**（主按钮）：生成一段自包含的自然语言接入说明，内含本机 MCP 端点 URL、Bearer Token、当前已授权能力清单（例如可联系同伴、可读写/管理任务单）以及调用约定（先调 `hub_whoami` 确认身份，再用 `hub_list_peers` / `hub_task_list` 开展协作）；
   - **「复制 MCP JSON 配置」**（次按钮）：输出标准 `mcpServers` JSON 片段，方便直接贴进 WorkBuddy / Qwen / Claude Desktop / Cursor / Antigravity 配置文件。
3. **安全与生命周期提示**：
   - 明文 Token **仅在新建或点击「重置密钥」的当次弹窗会话内可复制**，界面明确提示「此提示词包含访问密钥，请仅粘贴给可信的本地智能体」；
   - 关闭弹窗后服务端仍只保存哈希/DPAPI 密文引用；后续若需再次获取带密钥提示词，引导点击 **「重置密钥」**（旧密钥立即失效）。
   - 编辑权限后无需重新配置客户端，下一次工具调用立即生效。

### 4.6 可观测性与协作投影

- 外部智能体的每次工具调用（发消息、查收件箱、任务评论、交接）均生成标准 `HubEvent`，带上 `agentId`、`workspaceId`、`operationId`、`correlationId` 与耗时。
- 在 PuddingStudio 主 Chat 与协作面板中，与内置智能体、CLI 智能体使用**同一套消息与事件投影**：用户能直观看到「WorkBuddy 助手给 Codex 助手发了消息」「WorkBuddy 助手在任务 #T-128 下发表了评审意见」。
- 审计日志只记录工具名、目标、状态与脱敏摘要，不记录 Token 明文。

---

## 5. 安全约束

| 威胁 | 本机模式防线 |
|---|---|
| 外部网页通过浏览器跨站访问本机端口（DNS Rebinding / CSRF） | 强制校验 `Host` 与 `Origin` 头；强制要求 `Authorization: Bearer <token>`（浏览器简单请求无法伪造） |
| 局域网其他设备访问 | 严格仅绑定 `127.0.0.1`，不监听局域网网卡 |
| 冒充其他智能体或跨工作区操作 | 身份与工作区完全由服务端 Token 绑定决定，拒绝入参覆盖 |
| 无限互发消息形成死循环 | 沿用 `HubGateway` 的 `hopBudget`、`messageBudget`、速率限制与 `operationId` 幂等去重 |
| 同伴消息提示词注入 | 收件箱返回消息统一标记 `contentOrigin: "peer"`，不携带可提升权限的隐式指令 |
| 凭据泄露 | Token 仅存哈希/DPAPI 引用，不进环境变量、不进日志与诊断包，支持随时单点吊销 |

---

## 6. 组件落点与依赖边界

遵循 [组件化交付规程](../10_conventions/组件化交付规程.md)（先独立测试，再接入宿主）：

| 组件 | 职责 | 允许依赖 |
|---|---|---|
| `PuddingMcpServer.Contracts` | MCP Streamable HTTP 协议 DTO、工具声明契约、外部智能体接入配置与权限枚举、`IExternalAgentWakeupAdapter` | 无（BCL only） |
| `PuddingMcpServer` | JSON-RPC 分发、MCP 生命周期（`initialize` / `tools/list` / `tools/call`）、`notifications/progress` 心跳、Token 鉴权中间件与 `Host/Origin` 校验 | `PuddingMcpServer.Contracts`、`PuddingAgentHub.Contracts` |
| `PuddingAgentHub`（增量扩展） | 支持长生命周期外部接入者的作用域解析、持久化收件箱阻塞等待信号（`WaitInboxAsync`）与 `correlationId` 匹配 | 既有依赖不变 |
| `PuddingHost`（S5 装配） | 注册本机 MCP 端点路由、接入 `PuddingMcpServer` 与 `PuddingPlatform` 持久层/事件投影 | 仅装配，不塞业务逻辑 |
| `PuddingPlatformAdmin` | 「新建/编辑智能体」抽屉新增本机 MCP 接入模式、权限勾选与连接信息复制面板 | 遵循前端版本递增与 pnpm 规范 |

---

## 7. 分阶段实施与验收计划

### 一期：本机模式闭环（当前焦点）

| 阶段 | 内容 | 验收标准 |
|---|---|---|
| **S1 协议与独立组件** | 实现 `PuddingMcpServer.Contracts` 与 `PuddingMcpServer`（Streamable HTTP `initialize` / `tools/list` / `tools/call` + Token 鉴权 + `Host/Origin` 校验） | 独立单测覆盖：无 Token 拒（401）、非法 `Origin` 拒（403）、按权限动态裁剪 `tools/list`、进度心跳正常发送 |
| **S2 Hub 阻塞等待与接入** | 扩展 `PuddingAgentHub` 持久化收件箱等待器；实现 §4.3 全部 Hub 工具与轻量本地 HTTP 兜底端点；接入 `PuddingHost` | 集成测试：外部模拟客户端调 `hub_send_and_wait` → 触发 Studio 内置智能体回复 → 阻塞调用在收到回复后立即返回；超时返回 `pending` 且支持续等 |
| **S3 前端入口与可复用模态设置** | 在 Chat 工作区增加 **「MCP 共享」** 主入口；实现客户端风格的可复用 `QuickSettingsModal`（左侧分栏 + 右侧卡片），承接 MCP 权限勾选（含「任务管理与派发」）、重置/吊销密钥、一键复制**带密钥接入提示词**与 `mcpServers` JSON，并供 `AgentCreateDrawer` / `AgentQuickEditDrawer` 与后台复用 | 点击「MCP 共享」即开模态框完成配置并复制提示词；停用/改权限/重置 Token 即时生效；主 Chat 协作面板可见外部智能体消息与任务变更 |
| **S4 真机联调验证** | 使用本机 WorkBuddy / Qwen（或标准 MCP 客户端）连接 `http://127.0.0.1:<port>/mcp`，完成「外部规划 → 委派 Studio 智能体开发 → 等待结果回传 → 任务卡留言」全流程 | 真机全流程一次跑通，无跨工作区越权与日志凭据泄露 |

### 二期演进路线（预留，待一期稳定后展开）

1. **公网 `https://` 接入与 OAuth 2.1**：支持经用户自有域名反代（如 `ddns.morenote.top` + Caddy 自动 HTTPS）对接 Gemini Windows App，补齐 RFC 8414 / RFC 9728 元数据与授权码流。
2. **受控本机工具包（按权限勾选）**：复用 `PuddingRuntime/Tools`、`ToolInvocationService` 与 `ToolApprovalCommandFirewall`，为无本机能力的云端智能体按需暴露工作区文件只读/读写与 Shell 执行（含挂起式 PuddingStudio UI 人工审批弹窗）。
