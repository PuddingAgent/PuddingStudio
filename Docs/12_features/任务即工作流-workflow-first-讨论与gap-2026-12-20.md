---
title: 任务即工作流（Workflow-First）与工单体系 —— 讨论记录与 Gap 汇总
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-30
status: proposed
description: "记录 2026-12-20 关于 Workflow-First、硬门禁 Checklist 与工单体系的讨论原话、综合模型、实码 Gap 审计摘要及阻塞 P0 落地的关键架构决策。"
categories: [docs, features]
tags: [workflow, workflow-first, hard-gate, checklist, ticket, multi-agent, gap-analysis]
related_docs:
  - Docs/12_features/工作流-智能体协作契约-问题清单-2026-12-19.md
related_files:
  - Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs
  - Source/PuddingRuntime/Services/Pipelines/ManagePipelineTool.cs
  - Source/PuddingCore/Orchestration/AgentOrchestrationModels.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AgentOrchestrationRevisionApiController.cs
slug: features-task-as-workflow-first-discussion-and-gap-2026-12-20
draft: false
---

# 任务即工作流（Workflow-First）与工单体系 —— 讨论记录与 Gap 汇总（2026-12-20）

> 来源：用户 09:34–09:58 的口述与截图；鲸鲸整理；反重力 workflow-first gap 分析（实码审计）；2026-12-20 评审修订。
> 相关卡片：`f7b5626a`（task↔workflow，本主题主卡）、`a61bc721`（硬门禁/checklist）、`cb81915c`（注意力负载 v2）、`4bf01178`（测试工程合并，无关）。
> 关联文档：`Docs/12_features/工作流-智能体协作契约-问题清单-2026-12-19.md`（12-19 契约访谈）；外部工作区笔记（`default` workspace，尚未入库）：`notes/2026-12-20-workflow-first-gap.md`（反重力 gap 表）、`notes/2026-12-20-attention-load-plan-v2.md`。

---

## 1. 用户原话（2026-12-20，按主题归类）

### 硬门禁的缘起（09:34）

> 目前的我们的PuddingStudio还像是一个大杂烩和群聊软件，一个智能体完成任务之后，完全依赖依赖他的自主性去完成审查和校验，或者依赖另一个智能体，如果一个任务完成之后，另一个智能体忘了，那么门禁就没有执行，而不是依赖一个工作流pipe。

配图原则：「每纠正 AI 一次 → 改成一道它绕不过去的关卡，而不是往文档里加一行字」「叮咛是软的，关卡是硬的」。

### 方法论参考：两张演讲图（09:47 / 09:49）

Lauren Tan 演讲方法论五条：

1. **你给它看什么，它就长成什么**（AI 不听你说的，它只抄你给它看的；你的东西像一座花园，要除草）
2. **能定死的，就别靠叮嘱**（「别写太长」→ 把输出格式定死成一张表；「别瞎编数据」→ 每个数字带出处，没有就打回）
3. **别让 AI 给自己找借口**（别信它说的，看它做的）
4. **少花力气干活，多花力气检查**
5. **先做对，再放量**（don't automate a bad idea）

背景数据：其团队 1 个月 11,000 个 PR，仅 0.5% 需要回滚。

用户 09:48：「这正是我们 workflow 要试图解决的问题，让这个过程变得自动化。」

### 不要依赖人点同意（09:52）

> 而且，这个过程要依赖于智能体，而不是人，人的注意力是优先的，但是智能体可以并发很多线程的，提交会越来越多，人的注意力会越来越少，所以不要企图依赖于人去审批或者点击"同意"。在大多数情况下，如果一个人总是在点击同意，他注意力会快速下降，变成一个负责不断点击yes的人。

（注：原文「人的注意力是优先的」照录，疑为「有限的」的笔误。）

### Checklist 的设想（09:52）

> 很显然，比如我为一个任务定义了一组约束和验收规则，谁去负责验收，会不会忘记。如果纯粹依赖下一个流程的主智能体的记忆或者SKILL，这个流程是否可能被跳过。
> 当然，我们也可以为一个任务定一个一个check list，必须全部打钩之后，这个任务才可以被关闭和完成，强迫整个流程必须完成验收？

### 跃迁：从调用智能体到调用工作流（09:39）

> 我们要从调用一个智能体或者发消息给一个智能体的模式，跃迁到调用一个工作流的范式。这个工作流任务，我们将以任务的视角跟踪一个任务的状态，是可以复用已经存在的工作流模板，也可以在执行一个任务的时候，根据任务的需求让发起的任务的智能体自定义一个高度定制化的工作流，然后追踪这个任务。这个过程是可递归的。
> 工作流，我们之前讨论过，其中的需要智能体组件，这个智能体组件是一个执行节点，依赖一个临时生成的智能体负责处理，也可以依赖于工作空间中已经存在的智能体。
> 比如：task--反重力规划---codex执行---helium负责验收和合并，在这个 过程中，协作的流程依赖于workflow模板定义，每个智能体必须在规定的循环和几轮中交付任务，每个事件都会触发workflow和puddingStudio内的事件引擎，让PuddingStudio控制智能体如何接受任务和订阅事件（message）。我们已经实现了基础设施的消息队列和简化版的workflow，现在，让我们继续增强和往下看看，我们还可以做什么。

### 触发器与实例/模板（09:43）

> 除了主动调用workflow这情况，我们也需要支持触发器。依赖一个外部的事件或PuddingStudio的内部事件（比如定时器、事件）触发一个workflow。
> 先出一张 gap，一个任务对应一个或多个workflow，或者不对应。
> workflow的执行调度可以是同步的，也可以是异步的。
> 一个workflow的智能体，可以激发和新建另一个workflow实例。
> 请注意workflow实例与workflow模板的区别。
> workflow实例是可以编辑的，状态可视化的。

### CI/CD 与 OA 工单隐喻与割裂点（09:58）

> 智能体之间的协作，应该就像是CI/CD，是依赖流程的。
> 1）负责调度的智能体就像是产品经理，负责与人类协作，收集人类的需求。
> 2）调研和其他的智能体负责产生不同的方案
> 3）这些方案可不可行，不能依赖直觉，必须通过验证。就像是CI/CD会跑一遍的自动化测试流程一样。只不过，这些节点变成了某个智能体。PudingStudio负责处理不同的任务流程，就像是一个给智能体搭建了一套OA办公系统，任务就是工单（包括需要做什么的checklist）。但是我们需要警惕的是，当workflow过度僵化的时候，也会被淘汰。比如现在的扣子编程（另一个workflow的产品）已经不存在了。
> 其实，你可以将任务系统，想象成一个工单系统，一个任务需要被流转，每个智能体可以看到流转给自己的任务和需要做什么。当然，大多数情况下，都是临时生产的智能体。而workflow是工单的契约。
> 但是这里存在一个撕裂点，是以workflow为主，还是以工单为主？但是任务就是工单，工单就是workflow。workflow是可以视化的checklist？工单和任务和workflow是我们如何取舍？

（注：原文 `PudingStudio` 照录，系 `PuddingStudio` 笔误。）

### GitHub Issue / PR 范式与智能体 OA 系统（补充定调）

> 就像是github 的issue、和PR，需要按照一个规定的流程（而不是通过一个聊天系统），完成流程采用合入PR，一个自动化的过程，从调研、排版、敲定方案、设计、编码、测试、回归测试、单元测试、自动化测试、合并代码。
> 虽然，聊天系统可以让智能体完成协作，但是无法保证一个任务可以被追溯，可以确定性保护单元测试和某个必要的测试过程已经被某个智能体确定性的执行，并签署确定的意见。
> 也无法保证，如果这个任务或者说PR被合入主分支之前，经过人类的签署。
> 传统的workflow过度僵化，丧失了智能体的灵活性，所以，我们要做的是一个给智能体使用的OA办公系统和开发任务编排系统。

（注：原文「排版」照录，疑为「排期」的笔误；「采用合入PR」疑为「才允许合入PR」。附 PuddingStudio 当前任务卡界面截图：已有 `任务概述 / 讨论 / 执行记录 / 交付物 / 活动记录` 与右上角 `验收完成 / 关闭任务` 按钮，但验收条款仍停留在自由文本中，缺少结构化的 Checks 与签署门禁。）

### Checklist × Workflow、多任务并发与千级规模约束（补充追问）

> 下一步，是如何做？
> 是一个checklist，将是github设置一个PR需要经过哪些节点或流程或者智能体检视？
> 还是一个workflow，其实设置一个workflow的本质就是，这个任务需要经过哪些节点才可以被合入？
> 多任务的并发如何处理，如何分配和分派？任务之间的依赖性和冲突性如何解决？
> 是否需要一个调度节点（调度智能体）？
> 本质上，常驻型智能体可以负责任务调度，每个节点生成一个临时的只鞥难题负责编码和节点要求的工作？
>
> 比如，我们要支持1000个任务的并行执行，如果PuddingStudio不做规划，那么就会爆炸。

（注：原文「只鞥难题」照录，系「智能体」笔误。附 `执行记录` Tab 截图：当前显示「没有工作流运行记录。返回讨论」，印证任务卡尚未与工作流运行实例默认绑定。）

---

## 2. 综合模型（修订版）

### 2.0 核心设计目标：GitHub Issue/PR + CI/CD 式的智能体 OA 与开发任务编排系统

- **目标范式（确定性流水线 + PR 保护机制）**：像 GitHub 的 Issue / PR + Actions + Branch Protection 一样运行——任务从调研、排期、敲定方案、设计、编码、单元测试、回归/自动化测试到合并代码，阶段拓扑、输入/输出契约、必跑 Checks、签署意见与失败回退分支全部**显式声明，由平台引擎确定性推进**。
- **淘汰旧范式（群聊/私聊隐式流转）**：明确告别「靠聊天系统群发/私发消息接力流转任务」的模式。聊天系统无法提供三项确定性保障：
  1. **全链路可追溯**：每个阶段、产物、变更与决策绑定在工单/PR 上；
  2. **必跑验证与签署留痕**：确定性保证单元测试、回归测试等必要过程已由指定节点/智能体执行，并留下结构化签署意见（PASS/FAIL + 证据）；
  3. **高风险边界的人类签署保障**：当策略要求某类任务或 PR 合入主分支前必须经人类签署时，平台能确定性拦截未签署的合入。
- **反僵化定位（智能体 OA + 开发任务编排）**：区别于传统写死每一步动作的僵化 workflow，**边界确定、节点内自治**——平台只锁死工单流转契约、必跑 Checks 与签署门禁，智能体在各节点内部保留充分的推理、工具调用与局部编排灵活性。
- **消息通道的唯一定位**：`Message Fabric` 等消息基础设施仅作为**平台引擎向常驻 / CLI 执行节点派发 Job 与回收结果的传输层**（类似 CI Controller ↔ Runner），控制权始终归流水线引擎，不允许智能体通过私聊/群聊绕过流水线自由交接任务。

### 2.1 三个对象的关系（收敛 1:1 与 0/1/n 语义）

| 概念 | 定位与职责 | 与其它对象的关系 | 谁看得到它 |
|---|---|---|---|
| **任务 / 工单（Task）** | **对外主对象与聚合根**：持有状态、验收 Checklist、流转记录、评论与终态关闭权 | 挂载 `0 / 1 / n` 个 workflow 实例 | 人、智能体 |
| **workflow 模板（Template）** | **可复用契约**：节点、执行者类型、默认门禁/验收条件、失败分支 | 可被实例化或 fork | 流程管理员 / 发起者 |
| **workflow 实例（Run）** | **任务背后的执行体**（由模板实例化或临时定制），可局部编辑、状态可视化 | 隶属于某个任务（`0..N`），向任务的 Checklist 写入机检与验收证据 | 平台（调度）、用户（看状态） |

- **如何化解「工单 vs workflow」以及「Checklist vs Workflow」的撕裂点**：
  - **Checklist（规则层 / GitHub Branch Protection Required Checks）**与 **Workflow（执行层 / GitHub Actions）**不是二选一，而是投影联动关系：任务套用 Workflow 模板时，平台**自动将模板中的必过门禁投影成任务卡的 Checklist**；各节点跑完/验收签署后自动点亮对应 Check 并挂接证据。Workflow 节点可局部增删或重跑，但任务级 Required Checks **只增不减**，全部通过才解锁关闭/合入。
  - 在 **1:1 场景**下，工单是人/智能体看到的面孔，workflow 实例是背后的机器；在 **0 场景**下，轻量任务无需绑定 workflow 仍可合法存在；在 **n 场景**下（拆成多阶段 run 或失败重跑 run），多个实例统一向**任务级 Checklist** 写入证据并由 Checklist 决定终态。

### 2.2 三层分工（宏观调度 / 确定性引擎 / 临时 Runner）

- **常驻智能体（宏观调度 / Tech Lead / 产品经理）**：拥有长期上下文，只在**流水线外与异常时**介入——收集人类需求、拆解任务卡、声明 `depends_on` 与 `affected_scopes`、选择/定制 Workflow 模板、在流程熔断时重规划。**不充当流水线内的传话筒**。
- **平台流水线引擎（确定性编排器，纯代码无 LLM）**：负责**流水线内**的全部状态推进——节点过门禁自动触发下一节点、失败按失败边回退、超时重试或熔断转 Exception Inbox。
- **临时智能体（Ephemeral Runner）**：由引擎按节点声明动态拉起，干完交 artifact 即销毁：
  - `ephemeralPerWorkflow`：用于编码、补测、修单测等需要保留局部上下文的连续执行；
  - `ephemeralPerRequest`：用于审阅、QA 验收等需要绝对干净上下文、杜绝顺从偏见的独立判定。

### 2.3 机制清单

- **触发**：主动调用；外部事件（Webhook）；内部事件（定时器、事件总线）
- **任务 ↔ workflow**：`0 / 1 / n`（任务为主对象，Checklist 为终态契约）
- **调度**：同步 / 异步；持久化、可恢复
- **实例 vs 模板**：模板可复用、可 fork；实例可局部编辑、可递归（节点智能体可激发并新建子 workflow 实例）
- **节点执行者**：常驻（`persistent`） / 每次请求临时（`ephemeralPerRequest`） / 随 workflow 临时（`ephemeralPerWorkflow`）
- **轮次与预算约束**：`maxAttempts` / `maxRounds` / `timeout` / `maxRecursionDepth` / 单根任务成本与回退次数上限 / `escalation`
- **事件驱动**：`message.*` / `task.*` / `gate.*` / `timer.*` 事件触发 workflow 状态推进

### 2.4 从「叮嘱」到「关卡」（GitHub PR Checks 式硬门禁与签署）

- **终态门禁（Branch Protection 语义）**：每条约束 → 可机检判据；任务卡上的所有必填 Checks 与必要签署全部满足前，平台锁死 `验收完成 / 关闭任务 / 合入主分支` 动作（将目前写在任务描述自由文本中的「验收/还差」升级为结构化的 Checks & Sign-off 面板）
- **谁勾与签署（身份隔离）**：平台 gate-run（机检：单测/回归/构建/静态检查）+ 独立验收智能体（另一上下文，给出结构化签署意见）；**平台层硬禁止执行者对自身产出调用审批/打钩**
- **证据隔离**：独立验收智能体**只消费机检原始产物**（git diff、命令退出码、测试/性能报告 artifact），不以执行者的文字自述作为通过依据（「别信它说的，看它做的」）
- **人类签署的精准边界（防 yes 机器）**：常规中间步骤不建人工逐条审批队列；人类只介入三类位置——**目标/规则设定、真异常裁决（Exception Inbox），以及策略明确要求的高风险终态签署（如合入主分支前的最终 Sign-off）**
- **忘了怎么办**：任务进「待验收」自动派生 gate-run（持久化队列 + 调度），超时 / 失败自动升级

### 2.5 警惕僵化与不可降级边界

- **灵活度边界**：模板可 fork / 局部改；实例可编辑；不走 workflow 的任务合法（`0/1/n`）
- **单调不降级（Monotonic Gate）**：运行时编辑实例允许增删执行节点、调整路由或**追加**检查项，但**平台存储/引擎层硬禁止**任何智能体删除或弱化 Task 级强制门禁、跳过必填 L1 检查或把审批模式降级为 `Auto`
- **递归与回退熔断**：在放开子节点递归建 workflow 与失败回退边前，必须绑定最大递归深度、单边最大回退次数、单根任务总轮次/Token 上限，触发熔断后挂起并转交 Exception Inbox，防止无人工介入时的活锁与无限消耗
- **先做对再放量**：先单并发跑通可信闭环，再按 1 → 10 → 100 → 1000 阶梯放量（接注意力 v2 优先级重排）

### 2.6 多任务并发、依赖冲突与规模化防爆炸规划（1 → 1000 演进底座）

若目标支持 **1000 个任务并行**，必须在底座规划阶段堵住 **6 个爆炸点**：

| 爆炸点 | 失控表现 | 防爆炸架构规划 |
|---|---|---|
| **1. 物理资源爆炸** | 1000 任务同时开 1000 个 worktree / 进程 / 内存状态机，磁盘与句柄打满 | **逻辑并发 ≠ 物理并发**：1000 任务在数据库内为持久化状态机；物理层采用**有界 Runner 池 + 租约式 Worktree 池**（如 `WorkspaceIsolationLease`），节点结束即释放，拿不到槽位就持久化排队 |
| **2. 模型限流与成本爆炸** | 1000 路并发触发 API 429 雪崩；少量任务卡死循环烧光预算 | **按 `routeKey` 令牌桶限流 + 硬预算熔断 + 机检前置**：每任务/根目标绑定 `maxTokens / maxTurns / maxRetries`；能用 L1 编译/单测拦掉的错误绝不唤醒 L2 智能体 |
| **3. 合并冲突雪崩** | 1000 分支基于旧 `master` 修改，合入 10 个后其余 990 个陷入无限 rebase 与全量重测 | **Task DAG + Scope 锁 + 批处理 Merge Queue**：① 任务卡声明 `depends_on`，上游未合入则下游 `Waiting` 不占槽位；② 声明 `affected_scopes`，同模块重叠任务自动串行；③ **开发并行、合入串行**，高并发下采用 Batch Merge Train（5–10 个绿灯任务打包验证，全绿原子合入，变红二分剔除）+ diff 增量测试 |
| **4. 常驻调度单点溢出** | 1000 张卡流水账全灌给 1 个常驻智能体，上下文溢出且串行阻塞 | **引擎接管常规流转 + 按 Epic/模块分治**：99% 状态跃迁零 LLM 参与；顶层常驻智能体只看 Epic 聚合进度与升级异常 |
| **5. 人类注意力崩盘** | 10% 异常即 100 个弹窗，人类沦为点 yes 机器 | **风险分级 + 异常根因聚类**：低风险任务 L1+L2 全自动闭环；仅高风险主干合入触发人类签署；同类根因失败聚类成 **1 张 Exception Inbox 卡片**裁决 |
| **6. 存储写锁与 UI 卡死** | 高频日志打爆 SQLite 写锁，前端全量渲染 1000 卡卡死 | **冷热分离 + 聚合视图**：数据库只存控制面轻状态（任务/Check/租约/索引），高频执行日志落盘 JSONL/Artifact；前端默认按「待签署 / 异常聚类 / 队列健康度 / Epic 折叠」展示 |

**分阶段演进节奏**：
- **1 任务底座（第一天必选）**：状态机持久化、fail-closed 硬门禁 + 身份/证据隔离 + 预算熔断、控制面与日志冷热分离。
- **10–100 任务加装**：有界 Runner/Worktree 池、按 `routeKey` 限流、`depends_on` DAG + `affected_scopes` 串行化 + 单条串行 Merge Queue。
- **100–1000 任务加装**：Batch Merge Train（含二分剔除）+ 增量测试、异常根因聚类、分布式 Runner 扩展。

---

## 3. Gap 分析摘要（实码审计，`master fb6ab89` 基准 + 评审补充复核）

完整 gap 表位于外部工作区笔记 `notes/2026-12-20-workflow-first-gap.md`（`default` workspace，14 行能力 × 10 维度，后续可按需同步入库）。

### 四个核心缺口

1. **验收 / 硬门禁可被跳过 + 静默放行**：
   - `SqliteTaskPipelineService.RunL1ChecksAsync`（`SqliteTaskPipelineService.cs:1983-2007`）存在两处 fail-open 漏洞：一是 `default:` 分支直接返回 `Passed = true, Summary = "检查通过。"`；二是 `CommandExitZero` 分支带守卫 `when !string.IsNullOrWhiteSpace(check.Command)`，导致空/空白命令不会报错，而是静默落入 `default:` 放行；
   - DSL 可设 `L1Checks=[]` / `RequireL1Pass=false` / `L2Checker.Enabled=false` 绕过；运行中 `ManagePipelineTool` 可修改门禁或将审批降为 `Auto`；与 `PuddingReviews.CheckVerified` 脱钩。
2. **触发器 / 事件总线 / 定时器 / 订阅四路断联**：
   - `DispatchTriggerEventAsync` 仅由手动 API / 工具 / `eventEmit` / 节点 Hook 调用；
   - `WebhookController`、`CronSchedulerService`、`PuddingScheduling`、`IInternalEventBus`、`TaskEventLedgerTailBridge`、内存易失版 `event_subscribe` 未接 `pipeline_triggers`；
   - 节点 Hook 的 `notifyMainAgent` / `webhook` 未实现；`PluginEventDispatchWorker` 已注册但未托管运行。
3. **执行者伪常驻 + 递归与任务控制面割裂**：
   - `mainAgent` / `subAgent` 节点均走 `WorkflowNodeTurnQueue` 派生子代理，未接 Message Fabric 向常驻 / CLI 同伴派单收结果；未区分 `persistent` / `ephemeralPerWorkflow` / `ephemeralPerRequest`；
   - `ManagePipelineTool.cs:120` 硬拦 `context.DelegationDepth > 0`（子节点无法递归新建 workflow）；
   - `WorkspaceTask` / `TaskAutoDispatch` 未与 `pipeline_runs` 双向闭环。
4. **双轨编排栈未收敛（评审复核新增）**：
   - 仓库内同时存在两套工作流/编排模型：`SqliteTaskPipelineService`（`pipeline_runs` / `pipeline_triggers`，本篇审计对象）与 `pudding.agent-orchestration/v2`（`Source/PuddingCore/Orchestration/AgentOrchestrationModels.cs`、`AgentOrchestrationRevisionApiController.cs`，12-19 契约草案所基于的 schema）。在启动大规模改造前必须明确唯一主干或分层边界。

### 建议 P0 顺序（含前置门控）

1. **P0-1 硬门禁止血（立即可做，无前置阻塞）**：
   - `RunL1ChecksAsync` 改为 fail-closed（`default:` 返回 `Passed = false`），并在 DSL 保存校验期直接拒绝空命令 / 空必填检查；
   - 落地平台层不可绕过且**单调不降级**的 `PipelineMandatoryGatePolicy` + 执行者/验收者身份隔离校验；
   - 对接 `PuddingReviews.CheckVerified`。
2. **P0-2 节点三态 + Runner 派发传输层 + 递归熔断（依赖 ADR-2 确认主干引擎）**：
   - 落地节点三态与 `MessageFabricNodeAdapter`（定位为平台引擎向常驻/CLI Runner 派单收结果的受控传输适配器，而非智能体间自由群聊交接）；
   - 在放开 `ManagePipelineTool.cs:120` 的 `DelegationDepth > 0` 限制前，先落地递归深度、回退次数与总轮次/成本熔断阈值。
3. **P0-3 触发桥接与任务双向闭环**：
   - **可先行**：`WorkflowTriggerBridge`（Webhook / 定时器 / `task.*`·`message.*`·`gate.*`·`timer.*` 统一 Outbox，替换内存版 `event_subscribe`）；
   - **依赖 ADR-1 拍板后再动工**：`task_workflow_links` 与基于任务级 Checklist 的 `0/1/n` 状态结算。

---

## 4. 待决事项（收敛路径）

### 4.1 阻塞性架构决策（进入 P0-2 / P0-3 前必须拍板）

1. **ADR-1 数据主权、Checklist 投影与任务 DAG**：确认「Task 持有 Checklist、终态关闭权、`depends_on` 与 `affected_scopes`；Workflow 模板自动投影 Required Checks；Workflow Instance（`0..N`）向 Checklist 写证据」，并明确多 run 证据合并与控制面/日志冷热分离边界。
2. **ADR-2 唯一编排引擎收敛**：明确 `SqliteTaskPipelineService` 与 `pudding.agent-orchestration/v2` 的定位（二选一收敛，或明确上下层编译/执行映射），避免双轨重复建设。
3. **ADR-3 平台层门禁、并发池与合入队列不变量**：明确运行时实例编辑的单调不降级边界、执行/验收身份隔离与高风险人类签署策略、递归/回退/成本熔断阈值、有界 Runner/Worktree 池限流与串行 Merge Queue 规则。

### 4.2 次级细化问题（可随实施迭代）

1. **Checklist 与证据形制**：谁写（用户 / 调度智能体 / 模板默认）、谁勾（平台 gate-run / 独立验收智能体）、机检原始产物的统一 artifact schema。
2. **触发器事件全集与订阅契约**：`task.*`、`message.*`、`gate.*`、`timer.*` 的事件 payload 规范及触发器与任务 `0/1/n` 的绑定方式。
3. **与注意力 v2 的合并落点**：门禁 A/B/C 分级、TrustLedger 抽检权重、熔断后进入 Exception Inbox 的结构化裁决协议。
4. **12-19 九阶段契约落地**：将「调研 → 设计方案 → 审阅 → 编码 → 测试用例 → 环境测试 → QA → 代码合并 → 提交 push」落为首个端到端验收模板。

---

*本文件为 2026-12-20 讨论的存档与评审修订稿；卡片 `f7b5626a` 为主跟踪卡，`a61bc721` 为硬门禁/checklist 卡。*
