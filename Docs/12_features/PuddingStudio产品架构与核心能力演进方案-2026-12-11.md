---
title: PuddingStudio 产品架构与核心能力演进方案
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: proposed
description: "确立 PuddingAgent 向 PuddingStudio 演进的产品定位、领域模型（主智能体/Task/Workflow/Event 一等公民）、外部 Agent 统一纳管、新建智能体 UX 重构、事件驱动 Auto-Dream 记忆闭环及可组合编排体系设计。"
categories: [docs, features]
tags: [pudding-studio, architecture, task, workflow, event-driven, autodream, external-agent, ux]
related_docs:
  - Docs/README.md
  - Docs/12_features/memory-design/impl-auto-dream.md
  - Docs/12_features/Workflow-端口路由-实时观测与统一运行画布施工规划-2026-12-09.md
  - Docs/07_architecture/82ADR-071通用Agent编排平台完整设计方案ADR.md
  - Docs/07_architecture/12记忆图书馆基础设施.md
related_files:
  - Source/PuddingCodexService/Program.cs
  - Source/PuddingEventing/SubscriptionDispatcher.cs
  - Source/PuddingPipelineDsl/DeclarativeJsPipelineCompiler.cs
  - Source/PuddingAgentDelegation/DelegatedAgentConfiguration.cs
  - Source/PuddingRuntime/Services/AgentLoop/MemoryDreamPolicy.cs
  - Source/PuddingRuntime/Services/AgentLoop/MemoryDreamSchedulerHook.cs
  - Source/PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs
  - Source/PuddingPlatform/Services/Eventing/EventOutboxUnitOfWork.cs
  - Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs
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

## 3. 外部 Agent 工具统一纳管与双向交互（对标 T3 Code & Orca）

**目标**：将外部编码 Agent 与 CLI 工具（如 **Codex、Claude Code、DSH / DeepSeek Harness、OpenCode、Pi** 及通用 ACP / CLI 工具）作为一等执行单元纳入 PuddingStudio 统一管理。

1. **三种可扮演角色**：
   - **主代理**：用户可在工作台直接与外部 Agent 聊天协作；
   - **子代理**：作为主代理委派的执行单元，与 Pudding 内置子代理同台协同；
   - **Workflow 节点组件**：作为确定性工作流中的标准步骤被编排调用。
2. **统一交互与消息基础设施完善**：
   - 在现有 `PuddingCodexService`、`PuddingAgentDelegation`、`PuddingWorkspaceIsolation` 与 Message Fabric 基础上，抽象统一的 **External Agent Adapter / Runtime Bridge**，屏蔽 MCP / ACP / CLI stdio / HTTP 协议差异。
   - 支持**直接 Chat 对话**，投影执行器公开的进度摘要、工具调用和终端输出，同时传递打断、取消和人工审批。
3. **底层工程借鉴**：
   - **借鉴 T3 Code**：统一控制平面协议 + 基于隐藏 Git Ref 的**回合级 Checkpoint**（每轮代码变更可清晰 Diff、一键回滚）。
   - **借鉴 Orca**：结合 `PuddingWorkspaceIsolation`，为并行执行的外部 Agent 分配独立 **Git Worktree** 隔离空间，支持多仓库、多代理并发不冲突。

---

## 4. 交互与界面架构设计（UI/UX）

### 4.1 新建智能体 UX 重构（一线入口 + 渐进披露）

**现状痛点**：当前新建智能体必须进入 `后台设置 → 工作区管理 → Agent 列表 → 新增 Agent` 并填写大量复杂参数，再切回 Chat；Chat 侧栏顶部仅有 `+ 新任务`（且与旁边的 `...` 图标存在布局重叠）。

**改进方案**：
1. **Chat 侧栏一线直达**：在「智能体」栏顶部明确区分 **`+ 新建智能体`** 与 **`+ 新任务`**（同步修复按钮重叠问题）。
2. **30 秒极简创建抽屉/弹窗**：
   - **选类型**：`内置 Pudding 智能体` / `外部 Agent 工具（Codex / Claude Code / DSH / CLI）` / `从角色模板创建`。
   - **极简必填**：名称 + 一句话职责描述 + 模型（内置）或本地命令/连接配置（外部工具）。
   - **预设角色模板**：内置全栈开发、代码审计、测试验证、Git 合并管家、调研侦察等模板，自动填充默认 Prompt、工具集与安全边界。
   - **高级参数折叠**：记忆策略、上下文压缩、预算围栏、Hook、事件订阅等全部收入「高级设置（可选）」折叠区，创建后也可在右侧抽屉随时微调。
3. **创建即用**：自动绑定当前工作空间，保存后直接切换至该智能体对话界面（外部工具自动探测连通性并显示在线状态）。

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
- **Chat 界面三栏联动**：
  - **左栏**：主智能体、Agent Team、外部工具与活跃 Task 快捷入口（带 `+ 新建智能体` / `+ 新任务`）。
  - **中栏**：主对话流 + 内联渲染主代理生成的 **Workflow 树卡片** 与 **子代理派发卡片**。
  - **右栏（可折叠协作抽屉）**：实时呈现当前关联的 **Agent Team 成员（含外部工具状态、Worktree、花费）** 与 **Workflow 实时执行树**；点击任意子代理直接在右栏展开其流式轨迹，并支持人工**插话/接管 Chat**。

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

现有平台通过事务性 outbox 持久化事件，订阅分发器按工作区、游标与租约交付。后续施工复用这两层，把来源适配、优先级和投递目标接到 Agent Inbox、Workflow 触发器与 Auto-Dream 消费者。验收时重放同一个来源事件，用因果 ID 找到对应任务、运行或整理记录，并检查重复投递是否产生重复业务动作。[事务性 outbox](../../Source/PuddingPlatform/Services/Eventing/EventOutboxUnitOfWork.cs) · [订阅分发器](../../Source/PuddingEventing/SubscriptionDispatcher.cs)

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

---

## 7. 建议分阶段实施路线图

| 阶段 | 核心交付 | 关键价值 |
|------|----------|----------|
| **Phase 1：品牌对齐与一线入口** | ① 仓库远程与 UI/文档升级为 `PuddingStudio`；② Chat 侧栏 `+ 新建智能体` 极简创建抽屉与布局修复；③ 外部 Agent 统一 Adapter 抽象（首批打通 Codex / Claude Code / DSH）与原生 Chat 对话 | 消除建 Agent 阻力，第一时间实现外部编码工具在 PuddingStudio 内直接聊天与纳管 |
| **Phase 2：一等公民工作台与事件底座** | ① Task 表格/看板多视图工作台；② `PuddingEventing` 升级为持久化事件队列（Agent Inbox + 多源触发器：Webhook / HA / 邮件 / 内部事件）；③ Chat 三栏联动与 Agent Team 蜂群协作 UI | 建立 Task 一等公民治理能力，打通事件驱动唤醒与多代理协同体验 |
| **Phase 3：Auto-Dream 记忆闭环与监控** | ① Auto-Dream 子代理接入 `SessionSwitched` / `ContextCompacted` 事件；② 最小权限记忆池工具集约束；③ Auto-Dream 状态、Trace 与记忆 Diff 监控/回滚面板 | 让主代理具备可观测、可调试、可回滚的长期记忆演化能力 |
| **Phase 4：可组合 Workflow 树与混合编排** | ① 主代理确定性 Function 定义/生成 Workflow（复用演进 `PuddingPipelineDsl`）；② Workflow 调用 Workflow（函数式嵌套 + 一次性 Workflow）；③ 可视化拓扑与代码双视图编辑器 + Worktree/Checkpoint 深度集成 | 完成从“聊天工具”到“事件驱动的确定性编排平台”的完整闭环 |
