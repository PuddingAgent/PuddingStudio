---
title: PuddingStudio 产品架构与核心能力演进方案
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-30
status: proposed
description: "确立 PuddingAgent 向 PuddingStudio 演进的产品定位、领域模型（主智能体/Task/Workflow/Event 一等公民）、外部 Agent 统一纳管、新建智能体 UX 重构、事件驱动 Auto-Dream 记忆闭环及可组合编排体系设计。"
categories: [docs, features]
tags: [pudding-studio, architecture, task, workflow, event-driven, autodream, external-agent, ux]
related_docs:
  - Docs/README.md
  - Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md
  - Docs/13_runbooks/Studio-本机CLI智能体接入.md
  - Docs/12_features/外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md
  - Docs/12_features/memory-design/impl-auto-dream.md
  - Docs/12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md
  - Docs/07_architecture/82ADR-071通用Agent编排平台完整设计方案ADR.md
  - Docs/07_architecture/12记忆图书馆基础设施.md
related_files:
  - Source/PuddingPlatform/Services/AgentWork/CanonicalAgentWorkBackend.cs
  - Source/PuddingAgents.Contracts/AgentPorts.cs
  - Source/PuddingPlatformAdmin/src/pages/chat/components/AgentCreateDrawer.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/components/AgentMessageBubble.tsx
  - Tools/StudioCliAgents/worker.mjs
  - Source/PuddingCodexService/Program.cs
  - Source/PuddingEventing/SubscriptionDispatcher.cs
  - Source/PuddingPipelineDsl/DeclarativeJsPipelineCompiler.cs
  - Source/PuddingAgentDelegation/DelegatedAgentConfiguration.cs
  - Source/PuddingRuntime/Services/AgentLoop/MemoryDreamPolicy.cs
  - Source/PuddingRuntime/Services/AgentLoop/MemoryDreamSchedulerHook.cs
  - Source/PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs
  - Source/PuddingPlatform/Services/Eventing/EventOutboxUnitOfWork.cs
  - Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs
  - Source/PuddingContextHandoff/HandoffStore.cs
  - Source/PuddingCore/Abstractions/ISwarmMessageHub.cs
  - Source/PuddingCore/Swarm/SwarmMessageHub.cs
slug: features-puddingstudio-architecture-evolution-2026-12-11
draft: false
---

# PuddingStudio 产品架构与核心能力演进方案

> **定位声明**：本文档是 `PuddingAgent` 升级为 **PuddingStudio** 的顶层需求规格与架构演进方案，沉淀核心概念模型、外部 Agent 纳管、Task/Workflow 多视图工作台、事件驱动 Auto-Dream 记忆闭环与可组合事件编排体系。

---

## 1. 品牌与战略定位升级（`PuddingAgent` → `PuddingStudio`）

- **产品定位跃迁**：从“以聊天触发为主的个人 AI 助手”演进为 **事件驱动的多 Agent 协作、任务管理与确定性工作流编排平台（PuddingStudio）**。
- **Git 仓库对齐**：远程仓库地址迁移至 `git@github.com:PuddingAgent/PuddingStudio.git`。
- **渐进式改名策略（建议）**：
  - **第一阶段（对外一致性）**：优先完成 Git 远程、产品品牌名、桌面窗口标题、Web 工作台 UI 文案与核心文档的 `PuddingStudio` 对齐。
  - **第二阶段（工程结构）**：底层 `.NET` 程序集、解决方案与命名空间保持向后稳定，随组件化重构逐步演进，避免一次性大范围重命名引入不必要的构建与历史配置风险。

---

## 2. 核心领域模型：四类一等公民

为解决传统对话式 AI 工具（如 Claude / ChatGPT）“新建大量会话后难以管理、上下文割裂、缺乏工程闭环”的问题，PuddingStudio 确立四类**一等公民**，明确各自职责边界：

| 一等公民 | 核心定位 | 解决什么问题 |
|----------|----------|--------------|
| **主智能体（Primary Agent）** | 长期存在、具备稳定身份与持续记忆的“总控大脑” | 承载人格、授权边界、长期记忆（记忆图书馆 + 重要记忆）与全局决策能力；用户面向“主智能体”协作，而非面对一堆无状态临时会话 |
| **任务（Task）** | 有明确目标、边界、验收标准与产物的工程交付单元 | 取代“靠不断新建散落会话来管理单次工作”的做法；将主智能体的长期连续性与单个具体工作的生命周期解耦，支持看板/表格等专业视图治理 |
| **工作流（Workflow）** | 可代码化表达、持久化、可嵌套调用的确定性编排树 | 固化多代理与外部工具的串并行拓扑、约束校验、审计门禁与失败回退；可被复用，也可由主代理按需动态生成一次性 Workflow |
| **事件（Event）** | 驱动整个系统运转的统一事实与信号源 | 将平台从“人工发消息才动一下”的聊天工具，转变为由外部 Webhook、IoT、邮件、代码变更与内部状态跃迁持续推动的自动化控制平面 |

> **会话（Session）的定位**：Session 不再作为顶层资产管理对象，而是作为主智能体或具体 Task 内部的**执行周期与上下文窗口**。Session 的切换与压缩，天然成为后台记忆整理（Auto-Dream）的触发边界。

---

## 3. 统一智能体身份与执行桥

工作区以稳定的 `WorkspaceAgent` ID 标识每个智能体。角色模板提供职责、提示与默认工具。执行 Provider 决定谁运行这一轮，可选择内置 API（`PuddingGateway` + `PuddingRuntime`），也可绑定有权限使用的本地或远端适配器安装。凭据轮换、进程重启、租约续期均沿用同一个智能体 ID。每轮记录实际采用的 Provider 及绑定修订，以便回放和诊断。

### 3.1 调用边界与回合契约

主 Chat、委派、Workflow 节点和事件订阅统一提交规范回合（Canonical Turn）。沿用现有提交入口、会话授权与回执机制。Core 在执行边界按绑定选择拟新增的 `IAgentRuntimeBridge`。桥负责执行，规范回合账本负责最终状态和历史，搜索与记忆订阅已提交的事实。[现有规范提交入口](../../Source/PuddingPlatform/Services/AgentWork/CanonicalAgentWorkBackend.cs) · [调用方与取消契约](../../Source/PuddingAgents.Contracts/AgentPorts.cs)

| 契约 | 生产者和消费者约定 |
|---|---|
| 发起与授权 | 来源为 `UserChat`、`AgentDelegation`、`WorkflowNode` 或 `EventTrigger`。入口从已认证用户或获授权的服务身份取得工作区、actor 和目标 agent，校验委派、节点或事件的执行权。携带 `sessionId`、`turnId`、`attempt`、幂等 `operationId`，按来源关联父操作、Task、Workflow 运行/节点或触发事件。 |
| 能力与操作 | 桥声明文本流、公开进度、工具、续接、取消、审批与用量能力，提供启动或续接、读取事件、取消、提交审批决定的操作。仅能返回最终文本的工具使用整段回复；仅提供 MCP 工具的连接登记为工具源。具备回合执行能力的 ACP、CLI 或其他适配器才可作为执行 Provider。 |
| 执行事件 | `TextDelta`、`ThinkingDelta`（仅限可公开的进度摘要）、`ToolCallStarted`、`ToolCallFinished`、`ApprovalRequired` 和可选的 `UsageReported`。终态映射到规范账本的 `TurnCompleted`、`TurnFailed`、`TurnCancelled`，超时携带独立原因码。每个事件带回合、attempt、稳定事件 ID 与序号。先持久化再推送，主 Chat 按游标续读；重复事件去重，每个 attempt 只接受一次终态，迟到事件不能重开已结束的回合。 |
| 会话与中断 | 规范会话按工作区、智能体、会话访问权和 Provider 修订绑定外部会话句柄。支持续接的驱动在重启后可继续原上下文；仅支持单轮的驱动在创建与聊天时展示限制。停止和超时都要中断正在执行的工作，并区分用户取消、超时和自然完成。 |

`BuiltInApiRuntimeBridge` 复用内置 Agent Loop。`ExternalToolRuntimeBridge` 负责通用进程与事件管理，每个驱动只实现探测、启动参数、协议编解码及其实际支持的控制操作。stdio、HTTP、ACP 或 PTY 的细节止于驱动边界。首批以 Codex、DSH、反重力 CLI 验证新增驱动能复用相同调用路径。Claude Code 保留待办。[现有 CLI 接入手册](../13_runbooks/Studio-本机CLI智能体接入.md)

当前 CLI 收件器只接受带会话 ID 的用户消息。接入委派、节点和事件时，由各入口校验其执行身份并生成标准请求，再交给同一桥调度。[现有收件器](../../Tools/StudioCliAgents/worker.mjs)

### 3.2 运行托管、工作区与审批

- **Core 托管本地进程。** 按需启动，探测就绪后接单，空闲回收。异常退出按上限退避重启，Core 退出时回收自己启动的进程树。恢复时按操作 ID 对账已提交的回执；执行结果不明时标为待核对，避免盲目重跑有副作用的操作。远端安装通过其连接健康和租约报告状态。
- **按执行范围分配权限。** 将工作区、Task、会话和节点 attempt 关联到执行目录。并行写入使用 `PuddingWorkspaceIsolation` 分配独立 Git Worktree（Orca 的隔离方式）。后续按回合用隐藏 Git ref 记录 Checkpoint，供 Task 查看差异与回滚（T3 Code 的交互方式）。有效能力取 Studio 授权与 CLI 可约束能力的交集。无法落实写入或工具边界时，拒绝该能力。
- **反向工具与审批。** 经授权的 MCP 或桥接工具可读写指定记忆、查询所辖 Task 或启动获准的子 Workflow。执行审批关联 actor、回合、工具调用与申请 ID，主 Chat 的决定只作用于对应操作；拒绝、超时和重放均可审计。驱动无法转发确认时返回可操作错误，阻止依赖该确认的操作。

### 3.3 记忆、检索、成本与故障

同一规范账本保存用户输入、公开输出、工具事件、终态及来源关联。会话搜索、Task 证据和 Workflow 交接按原访问范围消费已提交记录。涉及订阅的事件通过事务性 outbox 投递，消费者按事件 ID 去重。Auto-Dream 仅在实际切换会话或压缩上下文时接收 `SessionSwitched` / `ContextCompacted`；普通回合完成用于更新聊天与任务。Phase 1 验证事件产出，Phase 2、3 分别交付订阅投递与记忆整理。[现有事务性 outbox](../../Source/PuddingPlatform.Persistence/Services/Eventing/EventOutboxUnitOfWork.cs)

用量绑定回合、模型与 Provider；上报多少记录多少，费用标明币种和计价依据，缺失显示「未上报」，重复回执只计一次。失败回执包含分类、稳定错误码、是否可重试、用户可执行的下一步及诊断 ID。只有可辨识的信号才归因为登录失效、配额或沙箱拒绝；未知的 `cli.exit_1` 保留退出码和经脱敏的摘要。可见事件中排除原始私密推理、提示词与凭据。

### 3.4 引擎热切换、双向对称协议与跨引擎记忆共享

1. **大脑在 PuddingStudio，外部 CLI 是可热插拔引擎（Engine Hot-Swap）**：
   - 对话历史、Task 目标、验收标准、记忆图书馆与 Workflow 上下文的**唯一真源永远归 PuddingStudio Core**；外部 CLI 自身的 `session_id / thread_id` 仅作为可重建的加速缓存句柄。
   - 依托现有上下文交接基础设施（[HandoffStore](../../Source/PuddingContextHandoff/HandoffStore.cs)），同一主代理或 Task 支持随时在不同执行引擎间无缝切换（如从 DSH 切换至 Codex、Claude Code 或内置“鲸鲸”），由 Core 自动打包当前 Task 摘要、相关记忆快照与最新 Git Diff 注入新引擎续跑，避免被单一工具的本地会话格式锁定。
2. **向下 ACP 标准 + 向上内置 MCP 赋权（双向对称桥接）**：
   - **向下控制（Studio → 外部工具）**：以 **ACP（Agent Client Protocol）** 作为标准桥接主干协议，统一流式输出、工具调用过程、审批回调与中断取消；对暂不支持 ACP 的工具，仅编写极薄的 **ACP Shim** 将其 stdio/JSON-lines 翻译为标准事件，保证 Core 只维护一套 `IAgentRuntimeBridge`。
   - **向上赋权（外部工具 → Studio）**：Core 内置本机 **PuddingStudio MCP Server**，拉起任意外部 CLI 时自动挂载，使其无需改动源码即可在授权范围内调用 PuddingStudio 的**记忆图书馆、重要记忆、Task 状态读写、事件发布与子 Workflow 触发**能力。
3. **记忆、规则与 Skills 跨引擎共享**：
   - Auto-Dream 沉淀的长期记忆、仓库规则（如 `AGENTS.md`）与自定义 Skills 作为主代理与工作区的共享资产，在 Bridge 拉起外部工具或通过内置 MCP 按需透传，使所有接入的外部编码工具同步受益于同一套个人/团队记忆沉淀。

### 3.5 外部智能体的编排环境感知与 Hub 通信/交接机制

> 具体施工设计（启动简报、回合级端点、会话隔离、收件箱调度、交接单契约、分片验收）见 [外部智能体编排环境感知与 Hub 通信交接设计方案](外部智能体编排环境感知与Hub通信交接设计方案-2026-12-11.md)。

PuddingStudio 的消息总线 Hub（`MessageFabric`、[SwarmMessageHub](../../Source/PuddingCore/Swarm/SwarmMessageHub.cs) 与 `PuddingEventing` 事件队列）是所有多代理协同与工作流编排的统一底座。针对外部 CLI 智能体如何“**知道自己处于编排环境**”以及“**通过何种途径沟通与交接任务**”两个核心问题，综合吸收 T3 Code（MCP）与 Orca（Skill 注入）之长，并全部收口至 PuddingStudio Hub：

1. **编排环境感知（Orchestration Bootstrap 三层注入）**：
   - **机器级只读标识**：Bridge 拉起外部 CLI 时注入非敏感编排元信息（运行模式 `standalone | team | workflow`、工作区 ID、Task ID、角色、所属 Worktree 路径、Workflow Run/Node ID）。**鉴权凭据严禁放入环境变量**，仅通过受控的本机 stdio MCP 通道或受限 IPC/命名管道完成认证。
   - **LLM 级精简简报（Skill / Bootstrap Prompt）**：首轮自动注入约 15 行高密度《编排契约简报》，明确声明角色与权限边界（禁止越权合并主干等）、当前协作模式、上下游拓扑，以及“遇阻塞或完成任务必须通过 Hub 通道沟通/交接”的铁律。
   - **工具级自发现（MCP Schema）**：支持 MCP 的外部 CLI 在挂载本机 **PuddingStudio Hub MCP Server** 后，工具列表直接暴露 `hub_send_message`、`hub_read_inbox`、`hub_submit_handoff`、`hub_report_blocker` 等工具，工具定义本身即是最强的环境感知信号。
2. **三档渐进式 Hub 接入通道（兼容全部异构外部 CLI）**：
   | 档位 | 适用外部工具 | 沟通与交接途径 | 定位 |
   |------|--------------|----------------|------|
   | **Tier 1（首选）** | Claude Code、Codex、DSH、agy 等支持 MCP 的工具 | 直连本机 **Hub MCP Server** 调用结构化协同与记忆工具 | 强 Schema 校验、低幻觉、可审计、原生支持审批与权限隔离 |
   | **Tier 2（通用兜底）** | 支持执行 Shell 但暂未配 MCP 的 CLI 工具 | 注入极简 Skill 引导调用本机 `pudding-hub` 轻量 CLI（如 `pudding-hub send` / `pudding-hub handoff`） | 零协议改造门槛，底层走同一 Hub Loopback / IPC 通道 |
   | **Tier 3（最底兜底）** | 纯文本或受限沙箱工具 | 简报约定回复末尾输出标准 `handoff` JSON 块，由 `IAgentRuntimeBridge` 截获并代为向 Hub 投递事件 | 保证最弱外部工具也能稳定驱动下游 Workflow 节点 |
3. **Hub 上的两类一等协同原语（区分“沟通过程”与“确定性交棒”）**：
   - **协作消息（`HubMessage`）**：用于 Agent Team 蜂群内点对点沟通（`@reviewer` / `@coordinator`）与任务频道广播（`#task-<id>`），经 `MessageFabric` / `SwarmMessageHub` 投递进目标 Agent 的 **Event Queue / Inbox**，触发休眠唤醒或由 Bridge 注入目标 CLI 下一轮输入，并实时投影到主 Chat 右栏协作流。
   - **结构化任务交接单（`HubHandoff`）**：用于 Workflow 节点完结或子代理正式交棒，包含确定性字段：`status`（`completed | blocked | needs_review | failed`）、`summary`、`artifacts`（变更文件 / Worktree / Git Checkpoint Ref）、`verification`（已执行校验与结果）与 `blockers`。Workflow 模式下直接触发确定性引擎端口路由，Team 模式下通知主代理裁决。

---

## 4. 交互与界面架构设计（UI/UX）

### 4.1 新建智能体 UX 重构（一线入口 + 渐进披露）

主 Chat 左栏提供统一创建入口。内置模型和本机 CLI 共用角色模板；CLI 从本机发现，按工作区和账号启用。旧私聊消息仍由 Room 投递回执保存，历史迁移按下文第 3 项实施。[创建表单](../../Source/PuddingPlatformAdmin/src/pages/chat/components/AgentCreateDrawer.tsx) · [旧私聊历史查询](../../Source/PuddingPlatform.Api/Controllers/Api/ExternalAgentChatController.cs)

1. 从「新建智能体」填写名称和职责，可选用开发、审计、测试等角色模板，再独立选择内置模型或可用 CLI 安装。显示当前用户有权绑定的 Provider、连通状态及能力限制。高级设置收纳记忆、预算、Hook 与订阅；安装凭据继续由管理员维护。
2. 保存时原子创建工作区智能体及其绑定，进入同一主 Chat。左栏列出有权查看的全部智能体。正文复用 Markdown、代码、工具与审批卡片，支持检索历史和关联 Task / Workflow。右栏用于查看协作上下文。
3. 迁移按工作区、原私聊用户及适配器建立旧会话到规范会话的映射，按原消息 ID 幂等关联规范回合，保留时间、回复、失败及在途回执。新旧消费者交接时每条命令只有一个执行方。旧的 `externalChat` 深链接经权限校验定位到对应主会话；旧按钮、抽屉和轮询已移除；历史导入与在途请求交接继续单独验收。

### 4.2 Task 与 Workflow 专业管理视图（多维工作台）

由于 **Task** 与 **Workflow** 均为一等公民，管理界面需提供面向复杂工程协作的强大视图能力：

1. **Task 多视图工作台**：
   - **表格视图（Table）**：支持高密度列自定义（标题、状态、优先级、负责主代理、关联 Workflow、活跃子代理数、关联仓库/Worktree、Token/成本、触发事件源、更新时间），支持多条件筛选、排序、分组与批量操作。
   - **看板视图（Kanban）**：按状态列（如 `待规划 → 进行中 → 待审计 → 待验收 → 已完成 / 阻塞`）或按主代理泳道直观拖拽流转，卡片直显当前 Workflow 节点进度与阻塞原因。
   - **任务详情抽屉/全页**：整合任务描述、验收约束、关联对话流、Workflow 执行树、子代理产出与 Git Diff/Checkpoint。
2. **Workflow 管理与编辑视图**：
   - 提供 **可视化拓扑树视图 ↔ 代码/Function DSL 双视图** 联动；
   - 支持模板库、版本历史、嵌套子 Workflow 下钻查看、以及历史运行实例的节点级输入/输出与耗时回放。

### 4.3 主代理、子代理与 Workflow 的协同交互（Chat 三栏联动）

替代当前“子代理藏在孤立弹窗中、归属关系与协作上下文割裂”的交互方式：

- **一级导航分区**：`工作台（Chat）` · `任务（Tasks）` · `智能体与集群（Agents / Fleet）` · `工作流（Workflows）` · `事件中心（Events）` · `记忆与 Auto-Dream`。
- **Chat 界面三栏联动（默认安静 + 按需浮现）**：
  - **默认安静（Calm Default）**：平时保持极简两栏（左栏列表 + 中栏对话），仅在任务实际拉起子代理、Workflow 或需要审批时，右栏协作抽屉才按需自动浮现，避免工作台退化为信息过载的“航空驾驶舱”；高密度管理视图（Task 表格/看板、Workflow 编辑器、Event 队列、Auto-Dream 审计 Diff）保持各自独立一级视图，与 Chat 通过深链双向跳转。
  - **左栏**：统一的工作区智能体列表、Agent Team 与活跃 Task 快捷入口（带 `+ 新建智能体` / `+ 新任务`）。
  - **中栏**：主对话流 + 内联渲染主代理生成的 **Workflow 树卡片** 与 **子代理派发卡片**；针对外部 CLI 智能体提供可折叠的**「原始终端 / 协议日志」逃生舱（Escape Hatch）**，平时不污染主聊天流，遇到登录失效或 `cli.exit_1` 等故障时可一键展开原始 `stderr/stdout` 排障。
  - **右栏（可折叠协作抽屉）**：实时呈现当前关联的 **Agent Team 成员（含外部工具状态、Worktree、花费）** 与 **Workflow 实时执行树**；点击任意子代理直接在右栏展开其流式轨迹，并支持人工**插话/接管 Chat**。

### 4.4 主 Chat 回合状态与计量

同一回合由规范状态驱动一个执行指示。真正排队的回合显示「等待执行反馈」，运行后更新，收到成功、失败、取消或超时终态即撤下该占位；下一轮排队有自己的指示。公开活动详情可以展开，每轮的步数和耗时只汇总展示一次。实时到达、刷新还原与断线重放须产生相同画面。以反馈中的「测试」回复完成后仍显示等待、同一轮两处显示「1 步思考」作为两条独立回归用例。[主消息气泡](../../Source/PuddingPlatformAdmin/src/pages/chat/components/AgentMessageBubble.tsx)

### 4.5 前端视觉大重构与克制动效体系（状态与行为可视化）

前端 UI 不再沿用传统后台管理模板的平铺堆砌形态，而是进行**系统性视觉重构**，将**“通过视觉元素与克制动效直观呈现任务状态、蜂群协作与 Workflow 实时行为”**确立为核心产品落脚点：

1. **视觉基调与语义化设计令牌（Calm Studio Aesthetic）**：
   - 建立统一的设计令牌体系：层级表面（Surface / Elevation）、语义状态色、UI 字体 + 代码等宽字体 + 等宽数字（`tabular-nums`，用于耗时/Token/成本对齐）。
   - 用**形状、图标、描边与动静反差**共同表达状态（不仅依赖颜色），让用户一瞥即可区分：`排队中` · `思考中` · `工具执行中` · `等待审批` · `被阻塞` · `休眠` · `已完成` · `失败`。
2. **克制而有意义的动效原则（Restrained & Purposeful Motion）**：
   - **动静即状态**：唯有正在推进的代理、流转中的消息或活跃节点拥有柔和动效；静止即意味着空闲、休眠或终态收敛，避免页面噪音。
   - **时长与无障碍约束**：微交互 `120–180ms`、面板滑出/画布聚焦 `220–280ms`，全程尊重系统 `prefers-reduced-motion` 设置，杜绝刺眼闪烁与无意义弹跳。
3. **四大核心行为的视觉化表达**：
   - **任务完成状态（Task Visual Language）**：看板卡片与表格行内嵌**分段式阶段微条**（如 `规划 · 开发 · 审计 · 测试 · 合并`）与阻塞原因徽章；阶段跃迁或验收通过时以克制的微动效（状态平滑过渡/确认描边）反馈进展，而非生硬刷新。
   - **蜂群协作的消息传递与调用（Agent Team Flow）**：在协作抽屉与集群视图中，用轻量拓扑/泳道可视化 `HubMessage` 与 `AgentDelegation`——代理被事件唤醒时从休眠态柔和点亮，跨代理消息与委派调用通过**有方向的脉冲连线（Directional Pulse）**表达“谁发给谁、谁在等谁”，点击连线即可查看该次调用或交接载荷。
   - **Workflow 实时状态与当前行为（Live Canvas & Inline Mini-Map）**：
     - 全屏工作流画布中，当前活跃节点呈现柔和呼吸高亮并附带**实时行为胶囊**（如 `Codex · 编辑 AuthService.cs`、`测试子代理 · 单测 12/20`）；流转中的边展示克制的定向流动动画，已完成路径实线定格，审计打回/失败路径以告警色与回退弧线清晰标出，人工审批节点以脉冲引导关注；
     - 主 Chat 内联渲染轻量 **Workflow 缩略进度卡**，不离开对话即可一眼看清当前执行到哪一步，点击节点直接在右栏抽屉下钻实时流式日志或接管交互。
   - **多引擎统一视觉识别**：内置代理与外部 CLI（Codex / DSH / Claude Code / agy）共享同一套精炼的卡片质感，通过来源角标、Worktree 分支标签与实时行为状态胶囊，清晰呈现“谁在干活、在哪个隔离工作区、正执行哪一步”。

---

## 5. 主代理记忆增强：事件驱动的 Auto-Dream 与监控面板

**核心痛点**：让主代理“长期记住关键事实、忘掉噪声、持续修订认知”是个人与团队级 Agent 的核心难点。

### 5.1 Auto-Dream 运行机制（事件驱动 + 最小权限子代理）

现有实现分成两个入口。Runtime 的 `MemoryDreamSchedulerHook` 在 Loop 结束时检查开关、停止原因、冷却时间和会话配额，有执行器时才投递请求。记忆引擎的 `SubconsciousOrchestrator.AutoDreamAsync` 已有生成整理计划、合并、归档和删除的执行路径。接入会话事件时，沿用策略与整理能力，由新的订阅消费者负责标识会话窗口、记录候选变更并核对授权。[触发策略](../../Source/PuddingRuntime/Services/AgentLoop/MemoryDreamPolicy.cs) · [Loop Hook](../../Source/PuddingRuntime/Services/AgentLoop/MemoryDreamSchedulerHook.cs) · [整理执行器](../../Source/PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs) · [既有实施规约](memory-design/impl-auto-dream.md)

1. **职责定位**：Auto-Dream 是一个依附于主代理的**后台专职记忆整理子代理**（基于现有 `MemoryDreamPolicy` / `MemoryDreamSchedulerHook` 进一步向独立事件驱动子代理演进）。它在后台观察主代理一个完整 Session 周期的交互与产物，筛选真正值得沉淀的信息，并与现有记忆池比对，执行精准的新增、更新、修订或移除。
2. **纯事件驱动触发**：
   - 依托统一事件机制，Auto-Dream 订阅主代理的 **`SessionSwitched`（会话切换）** 与 **`ContextCompacted`（上下文压缩）** 事件（可扩展支持空闲整理/日终汇总事件）。
   - 触发后进入独立异步事件队列消费，**完全不阻塞主代理前台对话**，且支持同一 Session 窗口的防抖与幂等去重。
3. **严格最小权限边界（Security by Design）**：
   - Auto-Dream 子代理**不装配任何文件编辑、Shell、Git、浏览器或外部执行工具**。
   - **仅持有只读会话观察权限 + 记忆池专用工具集**，操作对象明确限定为现有的 **「记忆图书馆（Memory Library）」** 与 **「重要记忆（Pinned / Important Memory）」**，支持四类标准原子动作：
     - `Create`（写入新记忆）
     - `Update`（补充/更新已有记忆内容或权重）
     - `Revise / Merge`（修订矛盾认知、合并重复条目）
     - `Remove / Supersede`（标记过期、逻辑移除或替代旧记忆）

### 5.2 Auto-Dream 状态与调试监控面板（前端新增）

为确保记忆演化过程“看得见、可调试、可纠偏”，在工作台新增 **Auto-Dream 监控面板**：

- **运行状态栏**：展示当前状态（空闲 / 排队中 / 运行中 / 异常）、绑定主代理、最近一次触发事件来源（如哪次 Session 切换或压缩）、耗时与 Token 消耗。
- **子代理行为轨迹（Execution Trace）**：从触发事件追踪到读取的会话窗口、检索命中的记忆条目、拟执行的动作和写入结果。每个动作附来源引用、简短理由和状态，用户可据此核对保留、合并或移除的依据。
- **记忆变更审计台账（Action Diff）**：按动作类型标签（`新增` / `更新` / `修订` / `移除`）逐条列出对「记忆图书馆」和「重要记忆」的变更前后 Diff。
- **人工纠偏与调试能力**：
  - 支持对任意单条记忆变更执行**一键撤销/回滚**；
  - 支持选择历史 Session **手动触发一次 Auto-Dream（或 Dry-Run 试运行）**，用于调试筛选策略与 Prompt 效果。

验收时，对同一主代理的同一会话窗口重复投递切换和压缩事件，重启消费者后应只有一份已提交的整理结果。对该窗口执行 Dry-Run 应能看到候选 Diff，前后记忆版本保持一致。随后应用一项变更再撤销，应生成可追溯的反向记录；若用户已修改该条记忆，界面应展示版本冲突，保留用户的新内容。

---

## 6. 编排哲学与事件驱动引擎（Docker / Compose / K8S 类比）

### 6.1 从容器编排看 PuddingStudio 的三层架构

| 容器生态类比 | PuddingStudio 对应层 | 核心语义 |
|--------------|----------------------|----------|
| **Docker（单容器）** | **单个 Agent / 外部工具实例** | 独立的执行单元（内置 Agent、Codex、Claude Code、DSH 或 CLI），具备独立的工作区/Worktree 隔离、工具权限与生命周期 |
| **Docker Compose（声明式多容器组合）** | **确定性 Workflow 树** | 用代码/函数声明多个 Agent 与工具的协作拓扑、串并行依赖、门禁条件与输入输出契约 |
| **Kubernetes（事件驱动控制平面）** | **PuddingStudio 事件驱动调度与控制面** | 持续监听外部与内部事件流 → 事件队列缓冲与路由 → 自动唤醒主代理或拉起 Workflow → 保障租约、重试、预算围栏、授权边界与故障恢复 |

### 6.2 多源事件接入与事件队列（Event Queue）

现有平台通过事务性 outbox 持久化事件，订阅分发器按工作区、游标与租约交付。后续施工复用这两层，把来源适配、优先级和投递目标接到 Agent Inbox、Workflow 触发器与 Auto-Dream 消费者。验收时重放同一个来源事件，用因果 ID 找到对应任务、运行或整理记录，并检查重复投递是否产生重复业务动作。[事务性 outbox](../../Source/PuddingPlatform.Persistence/Services/Eventing/EventOutboxUnitOfWork.cs) · [订阅分发器](../../Source/PuddingEventing/SubscriptionDispatcher.cs)

PuddingStudio 成为真正的**事件驱动平台**，不再局限于“用户手动发起 Chat”：

- **典型事件源**：
  - **研发与代码生态**：GitHub Issue 创建 / PR 提交 / Review 评论 / Webhook / CI 失败；
  - **物理世界与 IoT**：Home Assistant（HA）设备告警（如家庭烟雾报警器触发紧急事件）；
  - **个人与办公通信**：新邮件到达、Slack / 飞书 / 钉钉消息、日程提醒、定时巡检；
  - **系统内部事件**：Session 切换、上下文压缩（驱动 Auto-Dream）、子代理完成/失败、Workflow 节点状态跃迁、预算告警。
- **事件队列与路由机制**（基于 `PuddingEventing` 扩展）：
  - 所有事件统一归一化为标准事件信封（含来源、事件类型、优先级、载荷、幂等键、因果链 ID），进入持久化**事件队列**。
  - 支持按规则路由至指定 **主代理（Agent Inbox）** 或直接触发某个 **确定性 Workflow**；处于休眠态的代理按优先级自动唤醒处理，高危/紧急事件（如烟雾报警）支持抢占式高优通道。

### 6.3 确定性骨架 + 智能决策节点 + 可嵌套 Workflow

现有 DSL 编译器可将声明编译成工作流图，SQLite 引擎按节点出口推进运行。子 Workflow 调用在此基础上增加父子运行关系：父节点固定被调工作流的修订号，校验入参，从父运行剩余预算中分配子预算，校验返回值后再选择父节点出口。一次性工作流沿用相同的授权、校验和修订流程。[DSL 编译器](../../Source/PuddingPipelineDsl/DeclarativeJsPipelineCompiler.cs) · [运行服务](../../Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs) · [端口路由与画布规划](Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md)

1. **双协作模式融合**：
   - **Agent Team（蜂群协作）**：主代理与多个内置/外部子代理在共享上下文与消息总线中自由协作，适合开放式探索任务。
   - **确定性 Workflow 树**：由主代理通过**确定性 Function Call** 定义、修订并持久化（基于现有 `PuddingPipelineDsl` 演进），用于严格编排多阶段工程交付（例：`并行开发子代理 → 审计子代理复核 → 测试子代理约束校验与回归 → Git 提交与合并子代理`）。
2. **智能节点的自主边界**：
   - 在确定性 Workflow 中，主代理或子代理作为**智能节点（Intelligent Node）**，可在**预设授权范围内**自主决定行动方案——例如收到 HA 烟雾报警后，先调用传感器/摄像头工具复核，再向主人发送高优紧急通知，或在需要复杂排查时**动态生成一个一次性（Ephemeral）Workflow** 来并行处理后续动作。
3. **Workflow 调用 Workflow（像函数调用函数，像写代码一样编排）**：
   - **函数式可组合性**：每个 Workflow 具备明确的入参 Schema、出参 Schema、超时与预算契约；一个 Workflow 可以像函数调用函数一样嵌套调用其他子 Workflow（支持参数传递、返回值消费、递归/嵌套深度上限与预算继承）。
   - **Code-as-Workflow**：主代理如同编写代码一般，通过确定性函数调用组合已有子 Workflow、内置子代理与外部工具，经静态校验、策略与权限检查后编译为不可变修订版（Revision）投入执行；支持持久化复用，也支持用完即归档的一次性 Workflow。
4. **三阶渐进式编排流转（兼顾轻量与复利）**：
   - **L1 · 即时对话 / 单子代理**：简单问答或单点修改直接执行，不强行生成 Workflow。
   - **L2 · 一次性临时 Workflow（Ephemeral Plan Card）**：多步研发或排查任务由主代理通过确定性 Function 生成可视化执行计划卡内联在主 Chat 中，用户确认后（或按信任策略自动）运行。
   - **L3 · 一键沉淀为可复用模板（Promoted Workflow）**：运行效果良好的临时 Workflow 支持一键保存为正式模板并绑定事件触发器（GitHub Webhook、HA 告警、邮件等），升级为可被复用和嵌套调用的一等公民资产。

---

## 7. 建议分阶段实施路线图

| 阶段 | 核心交付 | 关键价值 |
|------|----------|----------|
| **Phase 1：品牌对齐与统一主 Chat** | 品牌与快捷创建、统一执行桥和 Provider 选择、主 Chat 状态收敛、旧私聊迁移。首批验收内置、Codex、DSH、反重力 CLI，Claude Code 后续接入 | 用户从同一入口创建智能体，持续对话，并在刷新后查看同一回合记录 |
| **Phase 2：一等公民工作台与事件底座** | ① Task 表格/看板多视图工作台；② `PuddingEventing` 升级为持久化事件队列（Agent Inbox + 多源触发器：Webhook / HA / 邮件 / 内部事件）；③ Chat 三栏联动与 Agent Team 蜂群协作 UI | 建立 Task 一等公民治理能力，打通事件驱动唤醒与多代理协同体验 |
| **Phase 3：Auto-Dream 记忆闭环与监控** | ① Auto-Dream 子代理接入 `SessionSwitched` / `ContextCompacted` 事件；② 最小权限记忆池工具集约束；③ Auto-Dream 状态、Trace 与记忆 Diff 监控/回滚面板 | 让主代理具备可观测、可调试、可回滚的长期记忆演化能力 |
| **Phase 4：可组合 Workflow 树与混合编排** | ① 主代理确定性 Function 定义/生成 Workflow（复用演进 `PuddingPipelineDsl`）；② Workflow 调用 Workflow（函数式嵌套 + 一次性 Workflow）；③ 可视化拓扑与代码双视图编辑器 + Worktree/Checkpoint 深度集成 | 完成从“聊天工具”到“事件驱动的确定性编排平台”的完整闭环 |

> **工程推进原则（先减法收口，再增量叠加）**：优先消除多套并行的半成品路径（彻底移除 `ExternalAgentChatDrawer` 旁路抽屉，将外部 CLI 统一收口至 `IAgentRuntimeBridge` 与主 Chat 规范回合），先跑通「内置智能体 + 首批外部 CLI 在主 Chat 同屏流式对话与互相委派」，再逐阶段叠加事件队列、Auto-Dream 监控与嵌套 Workflow。

依赖顺序、旧入口切换条件与分 Provider 验收见[Phase 1～4 施工清单](../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
