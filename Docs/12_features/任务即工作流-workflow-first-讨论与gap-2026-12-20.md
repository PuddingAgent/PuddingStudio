---
title: 任务即工作流（Workflow-First）与工单体系 —— 讨论记录与 Gap 汇总（2026-12-20）
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: active
description: "整理任务工作流和现有工单体系的差距。"
categories: [docs, features]
tags: [workflow, first, 任务即工作流, 讨论与, features]
related_docs: []
related_files: [Docs/12_features/工作流-智能体协作契约-问题清单-2026-12-19.md]
slug: features-任务即工作流-workflow-first-讨论与gap-2026-12-20
draft: false
---

# 任务即工作流（Workflow-First）与工单体系 —— 讨论记录与 Gap 汇总（2026-12-20）

> 来源：用户 09:34–09:58 的口述与截图；鲸鲸整理；反重力 workflow-first gap 分析（实码审计）。
> 相关卡片：`f7b5626a`（task↔workflow，本主题主卡）、`a61bc721`（硬门禁/checklist）、`cb81915c`（注意力负载 v2）、`4bf01178`（测试工程合并，无关）。
> 关联文档：`notes/2026-12-20-workflow-first-gap.md`（反重力 gap 表）、`Docs/12_features/工作流-智能体协作契约-问题清单-2026-12-19.md`（12-19 契约访谈）、`notes/2026-12-20-attention-load-plan-v2.md`。

---

## 1. 用户原话（2026-12-20）

### 09:34（硬门禁的缘起）

> 目前的我们的PuddingStudio还像是一个大杂烩和群聊软件，一个智能体完成任务之后，完全依赖依赖他的自主性去完成审查和校验，或者依赖另一个智能体，如果一个任务完成之后，另一个智能体忘了，那么门禁就没有执行，而不是依赖一个工作流pipe。

配图原则：「每纠正 AI 一次 → 改成一道它绕不过去的关卡，而不是往文档里加一行字」「叮咛是软的，关卡是硬的」。

### 09:47 / 09:49（两张演讲图）

Lauren Tan 演讲方法论五条：

1. **你给它看什么，它就长成什么**（AI 不听你说的，它只抄你给它看的；你的东西像一座花园，要除草）
2. **能定死的，就别靠叮嘱**（「别写太长」→ 把输出格式定死成一张表；「别瞎编数据」→ 每个数字带出处，没有就打回）
3. **别让 AI 给自己找借口**（别信它说的，看它做的）
4. **少花力气干活，多花力气检查**
5. **先做对，再放量**（don't automate a bad idea）

背景数据：其团队 1 个月 11,000 个 PR，仅 0.5% 需要回滚。

用户 09:48：「这正是我们 workflow 要试图解决的问题，让这个过程变得自动化。」

### 09:52（不要依赖人点同意）

> 而且，这个过程要依赖于智能体，而不是人，人的注意力是优先的，但是智能体可以并发很多线程的，提交会越来越多，人的注意力会越来越少，所以不要企图依赖于人去审批或者点击"同意"。在大多数情况下，如果一个人总是在点击同意，他注意力会快速下降，变成一个负责不断点击yes的人。

### 09:52（checklist 的设想）

> 很显然，比如我为一个任务定义了一组约束和验收规则，谁去负责验收，会不会忘记。如果纯粹依赖下一个流程的主智能体的记忆或者SKILL，这个流程是否可能被跳过。
> 当然，我们也可以为一个任务定一个一个check list，必须全部打钩之后，这个任务才可以被关闭和完成，强迫整个流程必须完成验收？

### 09:39（跃迁：从调用智能体到调用工作流）

> 我们要从调用一个智能体或者发消息给一个智能体的模式，跃迁到调用一个工作流的范式。这个工作流任务，我们将以任务的视角跟踪一个任务的状态，是可以复用已经存在的工作流模板，也可以在执行一个任务的时候，根据任务的需求让发起的任务的智能体自定义一个高度定制化的工作流，然后追踪这个任务。这个过程是可递归的。
> 工作流，我们之前讨论过，其中的需要智能体组件，这个智能体组件是一个执行节点，依赖一个临时生成的智能体负责处理，也可以依赖于工作空间中已经存在的智能体。
> 比如：task--反重力规划---codex执行---helium负责验收和合并，在这个 过程中，协作的流程依赖于workflow模板定义，每个智能体必须在规定的循环和几轮中交付任务，每个事件都会触发workflow和puddingStudio内的事件引擎，让PuddingStudio控制智能体如何接受任务和订阅事件（message）。我们已经实现了基础设施的消息队列和简化版的workflow，现在，让我们继续增强和往下看看，我们还可以做什么。

### 09:43（触发器与实例/模板）

> 除了主动调用workflow这情况，我们也需要支持触发器。依赖一个外部的事件或PuddingStudio的内部事件（比如定时器、事件）触发一个workflow。
> 先出一张 gap，一个任务对应一个或多个workflow，或者不对应。
> workflow的执行调度可以是同步的，也可以是异步的。
> 一个workflow的智能体，可以激发和新建另一个workflow实例。
> 请注意workflow实例与workflow模板的区别。
> workflow实例是可以编辑的，状态可视化的。

### 09:58（CI/CD 与 OA 工单隐喻；割裂点）

> 智能体之间的协作，应该就像是CI/CD，是依赖流程的。
> 1）负责调度的智能体就像是产品经理，负责与人类协作，收集人类的需求。
> 2）调研和其他的智能体负责产生不同的方案
> 3）这些方案可不可行，不能依赖直觉，必须通过验证。就像是CI/CD会跑一遍的自动化测试流程一样。只不过，这些节点变成了某个智能体。PudingStudio负责处理不同的任务流程，就像是一个给智能体搭建了一套OA办公系统，任务就是工单（包括需要做什么的checklist）。但是我们需要警惕的是，当workflow过度僵化的时候，也会被淘汰。比如现在的扣子编程（另一个workflow的产品）已经不存在了。
> 其实，你可以将任务系统，想象成一个工单系统，一个任务需要被流转，每个智能体可以看到流转给自己的任务和需要做什么。当然，大多数情况下，都是临时生产的智能体。而workflow是工单的契约。
> 但是这里存在一个撕裂点，是以workflow为主，还是以工单为主？但是任务就是工单，工单就是workflow。workflow是可以视化的checklist？工单和任务和workflow是我们如何取舍？

---

## 2. 综合模型（鲸鲸整理）

### 2.1 三个对象的关系

| 概念 | 是什么 | 谁看得到它 |
|---|---|---|
| **任务 / 工单** | 对外主对象：状态、checklist、流转记录、评论 | 人、智能体 |
| **workflow 模板** | 可复用契约：节点、执行者类型、验收条件、失败分支 | 流程管理员 / 发起者 |
| **workflow 实例** | 一次任务背后的运行（由模板实例化或临时定制），**可编辑**、状态可视化 | 平台（调度）、用户（看状态） |

**「工单 = 任务 = workflow 实例」**——工单是人看的面孔，workflow 实例是背后的机器；workflow 模板是可复用的契约。

### 2.2 角色（CI/CD 类比）

- **调度智能体 ≈ 产品经理**：与人类协作、收集需求
- **调研/方案智能体**：产出不同方案
- **验证节点**：可不可行不靠直觉，像 CI 跑测试一样自动验证（节点可以是智能体）
- **大多数执行者**：临时生成的智能体（工单流转到谁，谁做）；常驻智能体用于规划/协调

### 2.3 机制清单

- **触发**：主动调用；外部事件；内部事件（定时器、事件总线）
- **任务 ↔ workflow**：0 / 1 / n
- **调度**：同步 / 异步；持久化、可恢复
- **实例 vs 模板**：模板可复用、可 fork；实例可编辑、可递归（workflow 的智能体可激发并新建另一个 workflow 实例）
- **节点执行者**：常驻 / 每次请求临时 / 随 workflow 临时
- **轮次约束**：maxAttempts / maxRounds / timeout / escalation
- **事件驱动**：message / task / gate / timer 事件触发 workflow 状态推进

### 2.4 从「叮嘱」到「关卡」（硬门禁 checklist）

- 每条约束 → 可机检判据；清单全部通过才允许 `Completed/Closed`
- **谁勾**：平台 gate-run（机检）+ 独立验收智能体（另一上下文）+ 抽检 + TrustLedger；**不是执行者，也不是人**
- **防 yes 机器**：不建人工逐条审批队列；人只做目标/规则设定与真异常裁决（结构化选择题）
- **忘了怎么办**：任务进「待验收」自动派生 gate-run（持久化队列 + 调度），超时/失败自动升级

### 2.5 警惕僵化

- 模板可 fork / 局部改；实例可编辑
- 不走 workflow 的任务合法（0/1/n）
- 节点可增删，但门禁规则不可删
- 先单并发跑通可信闭环，再放并发（接注意力 v2 优先级重排）

---

## 3. Gap 分析摘要（反重力 09:52 实码审计，`master fb6ab89`）

完整文档：`D:\Data\workspaces\default\notes\2026-12-20-workflow-first-gap.md`（14 行能力 × 10 维度）。

**三个最大缺口**

1. **验收/硬门禁可被跳过 + 静默放行**：`SqliteTaskPipelineService.RunL1ChecksAsync` 的 `default:` 分支 `Passed = true, Summary = "检查通过。"`（鲸鲸已读码复核）；DSL 可设 `L1Checks=[]` / `RequireL1Pass=false` / `L2Checker.Enabled=false` 绕过；运行中可把审批降为 `Auto`；与 `PuddingReviews.CheckVerified` 脱钩
2. **触发器/事件总线/定时器/订阅四路断联**：`DispatchTriggerEventAsync` 仅手动 API/工具/`eventEmit`/节点 Hook 调用；`WebhookController`、`CronSchedulerService`、`PuddingScheduling`、`IInternalEventBus`、`TaskEventLedgerTailBridge`、内存易失版 `event_subscribe` 未接 `pipeline_triggers`；节点 Hook 的 `notifyMainAgent`/`webhook` 未实现；`PluginEventDispatchWorker` 注册未托管运行
3. **执行者伪常驻 + 递归与任务控制面割裂**：`mainAgent`/`subAgent` 节点都走 `WorkflowNodeTurnQueue` 派生子代理，未接 Message Fabric 向常驻/CLI 同伴派单收结果；未区分 `persistent` / `ephemeralPerWorkflow` / `ephemeralPerRequest`；`ManagePipelineTool` 硬拦 `DelegationDepth > 0`（子节点无法递归新建 workflow）；`WorkspaceTask` / `TaskAutoDispatch` 未与 `pipeline_runs` 双向闭环

**建议 P0 顺序**

1. 硬门禁止血：`RunL1ChecksAsync` 改 fail-closed + 补 L1 检查；平台不可绕过的 `PipelineMandatoryGatePolicy`；对接 `PuddingReviews.CheckVerified`
2. 节点三态 + 接 Message Fabric：`MessageFabricNodeAdapter`
3. 触发与任务双向闭环：`WorkflowTriggerBridge`（Webhook / 定时器 / `task.*`·`message.*`·`gate.*`·`timer.*` 统一 Outbox，替换内存版 `event_subscribe`）+ `task_workflow_links`（0/1/n workflow 状态反向结算任务卡）

---

## 4. 待回答的问题（下一轮讨论 / 规划）

1. 「任务/工单」主对象与 workflow 实例如何统一建模（同表？1:1 绑定？0/1/n 关系）
2. 实例可编辑的边界：谁可编辑、编辑后状态机如何续跑、审计记录如何保留
3. 触发器事件全集与订阅契约：`task.*` `message.*` `gate.*` `timer.*`；触发器与任务 0/1/n
4. checklist 的形制：谁写、谁勾（平台 gate-run / 独立验收智能体）、证据格式
5. 递归的深度/预算限制
6. 与注意力 v2（门禁 A/B/C、TrustLedger、Exception Inbox）的合并落点
7. 与 12-19 工作流协作契约（9 阶段）的映射

---

*本文件为 2026-12-20 讨论的存档；卡片 `f7b5626a` 为主跟踪卡，`a61bc721` 为硬门禁/checklist 卡。*
