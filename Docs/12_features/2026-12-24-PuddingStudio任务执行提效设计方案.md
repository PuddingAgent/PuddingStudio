---
title: PuddingStudio 任务执行提效设计方案（低延迟编排、并发交付与 PR Checks 式任务 Hook 协同）
author: default.global_general-assistant.8795fa835bdc42c48f187410af8f6c22
date: 2026-12-24
last_reviewed: 2026-12-30
status: proposed
description: "基于 2026-12-24 实时运行数据与慢任务逐秒取证（2b779df1、28bd314a 及下午高 TTFT 窗口），提出面向主控低延迟改造（memory_recall 与长回合瘦身）、多智能体并行编排与攒批集成、以及与「任务型智能体 + 任务 Hook（类 GitHub PR Checks）」和「降低摩擦」主线协同的完整提效设计方案与可拆卡路线图。"
categories: [docs, features]
tags: [efficiency, orchestration, memory-recall, latency, concurrency, task-hooks, workflow]
related_docs:
  - Docs/14_reports/2026-12-23-PuddingStudio与智能体运行效率评估报告.md
  - Docs/14_reports/2026-12-24-任务卡生命周期事件与Hook架构调查报告.md
  - Docs/12_features/PuddingAgent-Harness极简化优化方案-2026-12-18.md
  - Docs/12_features/任务视图舰长驾驶台与施工队流水线演进规划-2026-12-21.md
related_files:
  - Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs
  - Source/PuddingRuntime/Services/ContextPipelineOrchestrator.cs
  - Source/PuddingRuntime/Services/ContextPipeline.cs
  - Source/PuddingRuntime/Services/DirectLlmClient.cs
  - Source/PuddingRuntime/Services/DirectLlmTransportOptions.cs
  - Source/PuddingHost/Services/HeartbeatService.cs
  - Source/PuddingRuntime/Tools/BuiltIns/Agents/AgentSleepTool.cs
  - Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs
  - Source/PuddingPlatform/Services/Tasks/WorkflowMergeQueue.cs
  - Source/PuddingPlatform/Services/Eventing/TaskOwnerWakeupWorker.cs
slug: features-puddingstudio-task-execution-efficiency-2026-12-24
draft: false
---

# PuddingStudio 任务执行提效设计方案

> **代码与数据基线**：`master ca3bdbc`（2026-12-24 18:56 BJT）；取证范围覆盖 `2026-12-24 00:00～18:56 BJT` 实时 `harness-*.jsonl`、`pudding_platform.db` 与错误日志。
> **本文用途**：为**鲸鲸**拆解任务卡并组织多智能体并行施工提供可直接落地的架构设计与分 Wave 排期。

---

## 1. 背景、已达成进展与设计边界

### 1.1 12-23 → 12-24 治理成效复盘

自 [2026-12-23 运行效率评估报告](../14_reports/2026-12-23-PuddingStudio与智能体运行效率评估报告.md) 落地多项 P0 修复（`f048e28f` DeepSeek 弹性加固、`c3dd89b5` Skill 关键词过滤、`2470f7d5` 子代理技能重复注入修复、`1be39a3f` 工作树生命周期统一、`28bd314a` 消息委派代登记查卡/留言权限）及本机向量模型（`127.0.0.1:1234`）启动后，**稳定性与缓存效率已显著好转**：

| 指标 | 12-23 基线 | 12-24 实测（截至 18:56） | 变化 |
|---|---:|---:|---|
| 命令执行失败率（`chat_execution_commands`） | 42.5%（90/212） | **6.1%**（5/82） | 显著恢复 |
| Harness 回合失败率 | 63.4%（白天）/ 32.3%（全日） | **9.3%**（4/43） | 大幅下降 |
| 前缀缓存命中率（`chat_stream` / `chat`） | 96.99% / 32.14% | **98.44% / 96.75%** | 逼近 99% 目标 |
| `tool_spec_changed` 击穿次数 | 351 次/周 | **9 次/日** | 有效收敛 |
| Skill 停用词误注入 | 1,863 次 / 12.68 MB（4 天） | **0 次**（今日无误注入日志） | 已清零 |

但从**“交付一张任务的端到端耗时与日均吞吐量”**来看，执行效率依然偏低——单卡常耗时 **40～68 分钟**，核心原因已从“崩溃和缓存失效”转移到**编排延迟、串行等待、重复验测与交接断档**。

### 1.2 设计红线与协同边界（必须遵守）

1. **暂不限制或禁用 API 智能体的 `sleep` 机制**：在事件引擎与任务 Hook 足够健壮之前，完整保留 [`AgentSleepTool.cs`](../../Source/PuddingRuntime/Tools/BuiltIns/Agents/AgentSleepTool.cs) 与 [`HeartbeatService.cs`](../../Source/PuddingHost/Services/HeartbeatService.cs) 的心跳兜底能力；本方案只对每次心跳唤醒**做减负提速（跳过无谓计算、信封带摘要）**，不限频、不移除 `sleep`。
2. **与在研主线深度协同、不另起炉灶**：
   - 紧密对接**任务型智能体 + 任务 Hook（类 GitHub PR Checks 流水检查）**方向（详见 [任务卡生命周期事件与 Hook 架构调查报告](../14_reports/2026-12-24-任务卡生命周期事件与Hook架构调查报告.md)），让系统负责调度检查节点，解放主控智能体；
   - 衔接既有**降低派单摩擦规划**（在 `396f7437`、`1be39a3f`、`28bd314a` 之上继续收口交接契约）；
   - 与 [Harness 极简化优化方案](PuddingAgent-Harness极简化优化方案-2026-12-18.md) 保持一致，不引入保姆式提示词或破坏前缀缓存的动态补丁。
3. **不以牺牲验收质量换速度**：所有提效来自消除空白断档、重复编译、串行阻塞与同步等待，**独立验收与真实测试门禁不可削弱**。

---

## 2. 慢任务逐秒取证与根因拆解

对 12-24 全天执行流水（`chat_execution_commands`、`conversation_events`、`task_events`、`harness-2026-12-24.jsonl`、`telemetry_metric_events`）做逐秒回溯，定位出 4 个真实耗损点：

### 2.1 典型慢任务 A：`2b779df1`（MCP 审计 P1 修复，端到端 68.0 分钟）

| 时段（BJT） | 耗时 | 占比 | 实际发生的事情 | 损耗定性 |
|---|---:|---:|---|---|
| `15:03:39 → 15:07:23` | 3.7 min | 5% | 鲸鲸建卡后 DeepSeek 流式调用报错终结 | 上游抖动中断 |
| `15:07:23 → 15:25:29` | **18.1 min** | **27%** | **完全空白断档**：无自动续跑/恢复，无人推进 | **失败后静默卡死** |
| `15:25:29 → 15:26:59` | 1.5 min | 2% | 鲸鲸恢复并私聊委派给 `Codex 助手` | 正常派单 |
| `15:26:59 → 15:45:57` | **19.0 min** | **28%** | `Codex 助手` 实际编码并提交 `6dd50aa`（期间还撞上 `task_get` 权限拒绝，现已在 `28bd314a` 修复） | **唯一有效开发产出** |
| `15:45:57 → 15:53:59` | 8.0 min | 12% | `Codex 助手` 提交后的尾段复测与汇报收尾 | 尾段验证耗时 |
| `15:50:49 → 15:58:32` | **7.7 min** | **11%** | 鲸鲸提前介入检查 23 轮工具（462 s），第 24 轮因 LLM 报错整轮作废 | **无效重跑** |
| `15:58:32 → 16:14:39` | **16.1 min** | **24%** | 鲸鲸在主对话串行跑 3 次 `terminal_wait`（205s+90s+67s = **362 s**）+ 25 轮 LLM（**554 s**，单轮 TTFT 最高 20.5 s）完成重编重测、合入与关单 | **主控充当串行 CI Runner + 重复编译** |

> **关键结论**：68 分钟里仅 **28%（19 分钟）** 是有效编码；其余 **72%（49 分钟）** 消耗在失败断档（18 min）、重复验测与主控串行 CI（16 min）、失败重跑（8 min）及尾段复测（8 min）。

### 2.2 典型慢任务 B：`28bd314a`（`Codex助手2` 30.9 min + 鲸鲸串行收口 9.8 min）

- **执行侧（`CMD 77ffb544`，`16:01→16:32`，1,852 s）**：单卡触发 **83 次 `shell` 工具调用 + 91 次 `cli.tool.decision`**，出现连续多段 `61 s / 92 s / 95 s / 99 s / 111 s / 117 s` 的命令与思考停顿（高频重复执行 `dotnet build / dotnet test`）。
- **收口侧（`CMD 95262622`，`16:32→16:42`，585 s）**：鲸鲸再次在主会话串行运行 3 次 `terminal_wait`（`216.4 s + 58.5 s + 52.3 s = 327.2 s`，占整个收口回合的 **56%**），叠加 18 轮 LLM（每轮 15～17 s），主会话整整锁死近 10 分钟。

### 2.3 系统级效率瓶颈（12-24 实时画像）

1. **下午 DeepSeek 首字延迟（TTFT）劣化 × 多轮调用乘数效应**：
   - 今日 TTFT P50 从 `01:00` 的 **0.98 s** 升至 `14:00` **11.55 s** → `15:00` **12.91 s** → `16:00` **13.95 s**；
   - 今日 `llm.stream.provider_first_chunk_wait` 累计 **4,272 s（71.2 分钟）**，占 `chat_stream` 总时长（5,241 s）的 **81.5%**；另 39 次重试 + 10 次失败空耗 **25.5 分钟**。
2. **`memory_recall` 成为每回合固定税，且错误拦截心跳回合**：
   - 查看源码 [`ContextPipelineOrchestrator.cs`](../../Source/PuddingRuntime/Services/ContextPipelineOrchestrator.cs) 与 [`SubconsciousRecallPipeline.cs`](../../Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs) 发现 4 个结构性缺陷：
     - ① `RunAsync` 未接收 `ContextRequest.InboundSourceKind` / `InboundSourceId`，导致 `system/heartbeat` 信封每次都被当作普通对话跑全量检索 + Flash LLM 裁决（实测 `17:15`/`17:45`/`18:45` 三次纯心跳总耗时 11.7～15.3 s，其中 **`memory_recall` 占 3.3～5.9 s，占比 30%～40%**），且因信封带时间戳/序号，100% 击穿 30 s 缓存并触发 `topicChanged = true` 强制召回；
     - ② `FlashJudgeAndRankAsync` **无独立超时预算**（共享整回合 `CancellationToken`），上游慢时单次同步阻塞达 **17～57 秒**；
     - ③ `FlashJudgeAndRankAsync` 提示词把动态 `{userMessage}` 和 `{itemsText}` 放在固定规则之前，导致 `subconscious-recall` 缓存命中率仅 **0%～2%**；
     - ④ 每次检索都会同步遍历并读取磁盘最多 `7 天 × 5 = 35` 个 `.summary.md` 文件，且无本地高置信度直通逻辑。
3. **多智能体有效并发度仅 21.0% + 单队列叠单排队**：
   - 今日 `11:30～16:27`（297 分钟）中：**0 活跃 47.6%（141.2 min）**、**单兵运行 31.5%（93.5 min）**、**≥2 并行仅 21.0%（62.2 min）**；
   - `14:05` 三路并行派发 `b5a7a3ca`/`90adbbed`/`694fbf8b` 时 23～41 分钟内三卡齐收；而 `14:32` 对同一智能体（`前端和规划智能体`）连续叠单导致排队 **612.5 s（10.2 分钟）**，鲸鲸主会话并发回报排队达 **97～230 s**。
4. **高频单卡重启**：今日累计 `bootstrap_reboot` **6 次**，与单卡合并强耦合，拉长交付闭环并触发 `session_rehydrated` 缓存重建。

---

## 3. 方案一：主控与编排层低延迟改造

目标：把**每回合固定冷等（`memory_recall` + 心跳开销）砍掉 70%+**，把**失败断档与主控多轮 TTFT 乘数效应压缩 50%+**。

### 3.1 `SubconsciousRecallPipeline` 极速改造

涉及文件：[`ContextPipeline.cs`](../../Source/PuddingRuntime/Services/ContextPipeline.cs)、[`ContextPipelineOrchestrator.cs`](../../Source/PuddingRuntime/Services/ContextPipelineOrchestrator.cs)、[`SubconsciousRecallPipeline.cs`](../../Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs)。

```mermaid
flowchart TD
    In["AssembleAsync 收到 ContextRequest"] --> G1{"Gate 1: 入站类型/长度短接<br/>system/heartbeat / 短应答 / 连续工具轮?"}
    G1 -->|"是"| Skip["直接跳过 memory_recall (<1ms)"]
    G1 -->|"否"| Cache{"30s 内存缓存命中?"}
    Cache -->|"是"| Hit["直接返回缓存 (<1ms)"]
    Cache -->|"否"| Search["HybridSearchAsync<br/>(FTS5 + 本机向量 RRF + 索引化摘要缓存)<br/>硬超时预算 500ms"]
    Search --> G2{"Gate 2: 本地置信度分层"}
    G2 -->|"Top-1 < 低阈值"| Skip2["无相关记忆 → 直接跳过"]
    G2 -->|"Top-1 ≥ 高阈值 或 含显式回忆词"| Direct["免 LLM 裁决 → 直接取 Top-3 注入"]
    G2 -->|"灰区命中"| Flash["FlashJudgeAndRankAsync<br/>(静态前缀前置 + 硬超时 2000ms)"]
    Flash -->|"超时/异常"| Fallback["降级返回本地 Top-2 或跳过<br/>绝不阻塞主回合"]
    Flash -->|"成功"| Inject["截断注入 L6-CONTEXT-AUGMENT"]
```

具体改动清单：

1. **入站来源与轮次短接（零开销跳过）**：
   - 在 `SubconsciousRecallPipeline.RunAsync` 签名中透传 `ContextRequest.InboundSourceKind`、`InboundSourceId`（以及 `ContentType` / 是否为纯回执消息）。
   - 满足以下任一条件直接返回 `null`（不更新 `LastKeywords`、不递增 `ConsecutiveNoRecall`）：
     - `InboundSourceKind == "system"` 且 `InboundSourceId == "heartbeat"`（或消息以 `── 系统心跳 ──` 开头）；
     - 去除系统信封头后的有效正文长度 ≤ 12 字符且不含显式回忆词（`HasExplicitRecallCue`）；
     - 纯任务回执/状态确认类机械消息（可配置白名单前缀）。
   - **收益**：不改动任何 `sleep` 规则的前提下，立即为每次心跳唤醒节省 **3.3～5.9 秒**，并消除心跳导致的 `topicChanged` 误触发。
2. **双阶段硬超时预算（消灭 17～57 s 长尾卡死）**：
   - `HybridSearchAsync` 绑定独立 `CancellationTokenSource`（默认预算 **500 ms**，可配置）；
   - `FlashJudgeAndRankAsync` 绑定独立 `CancellationTokenSource`（默认预算 **2,000 ms**，可配置）；超时不抛异常，高分命中直接降级返回 Top-2，低分直接跳过并记录 `subconscious_recall.timeout` 遥测。
3. **利用已启动的本机向量模型做本地置信度直通（Bypass LLM）**：
   - 既然本机 Embedding 模型（`127.0.0.1:1234`）已常驻启动，FTS5 + Vector RRF 的排序区分度已足够高：
     - Top-1 归一化分 ≥ 高阈值（如 `0.78`）或带显式回忆词 → **跳过 Flash LLM**，直接组装 Top-3（总耗时 < 150 ms）；
     - Top-1 分 < 低阈值（如 `0.25`）且非强制召回 → **直接跳过**（总耗时 < 150 ms）；
     - 仅灰区（`0.25～0.78`）才进入 `FlashJudgeAndRankAsync`。
4. **修复提示词前缀顺序 + 摘要内存缓存**：
   - 重排 `FlashJudgeAndRankAsync` 提示词：将静态系统角色、判断规则与严格 JSON 格式全部放至 **System Prompt 或 User Prompt 最前端**，动态的 `## 用户当前问题` 与 `## 搜索结果` 放最后，使 `subconscious-recall` 复用服务商 Prefix Cache（命中率由 0%～2% 提至 70%+）。
   - 将 `SearchDailySummariesAsync` 的 35 文件同步读盘改为按目录 `LastWriteTimeUtc` 缓存在内存中（TTL 60 s），消除重复文件 I/O。

### 3.2 主控长回合瘦身与失败断档消除

1. **受控单次自动续跑（消灭 `2b779df1` 的 18 分钟空白断档）**：
   - **问题**：主控命令因上游瞬时传输错误（`ResponseEnded` / `await_response_headers` 超时）终态失败后，整个编排链路静默停摆，直到人工催促或下次很晚的心跳才发现。
   - **设计**：在命令执行调度层对 **非用户取消、非业务逻辑错误、属于可恢复上游传输/超时错误** 且 `attempt_count == 1` 的编排命令，支持 **1 次带短退避（10～15 s）的自动续跑**（基于 `command_id` 幂等、避免重复执行已完成的有副作用工具，或在续跑前向主控注入 `[SYSTEM] 上一回合因上游传输中断，已自动恢复，请先核对最近一条工具结果后继续`）。
2. **高 TTFT 时段辅助角色弹性路由**：
   - 基于 [`DirectLlmClient.cs`](../../Source/PuddingRuntime/Services/DirectLlmClient.cs) 已有的熔断/遥测能力，维护每个 `(provider, model)` 近 5 分钟的 **TTFT 滑动 P50**；
   - 对**无长对话缓存包袱的辅助角色**（`AgentLlmRoleIds.Subconscious`、单次无状态评审 `ReviewExecutor`、轻量分诊），允许在配置中声明 `FallbackFastProfileId`：当主模型滑动 TTFT P50 > 阈值（默认 `8,000 ms`）时自动切至低延迟备选档位；**主会话长上下文对话默认不切换**，以保住 98.4% 前缀缓存。
3. **心跳信封自带“在途态势摘要”（免唤醒后 2～3 轮查询）**：
   - 在 [`HeartbeatService.cs`](../../Source/PuddingHost/Services/HeartbeatService.cs) 的 `BuildHeartbeatMetadata` / 信封正文中，直接附带 3 行精简只读事实：
     - 当前运行中/排队中的子代理与 CLI 委派任务数及持续时长；
     - 待验收/阻塞/刚交付卡片 ID 列表（最多 5 条）；
     - 未读同伴回信计数。
   - **收益**：保留 `sleep` 机制不变，但鲸鲸每次醒来 1 轮内即可决定“继续等”或“立刻推进”，避免醒来先调 `list_agents` + `manage_tasks` + `agent_status` 吃满 3 轮 12 秒 TTFT。
4. **高膨胀工具紧凑投影**：
   - 对 `manage_tasks(list/get)` 增加默认紧凑摘要字段（省略超长历史描述/已归档字段，需全文时传 `verbose=true`），对 `terminal_wait` 输出默认只回最后 80 行 + 错误摘要行 + 完整日志路径，压低 `ToolResultTokens` 与 `toolSpills`。

---

## 4. 方案二：多智能体并行编排与 PR Checks 式任务 Hook 协同

目标：**把鲸鲸从“串行编译测试 + 人工盯梢”中解放出来**，把有效并发度从 **21% 提到 50%+**，把单卡端到端交付周期从 **40～68 分钟压缩至 15～25 分钟**。

### 4.1 架构核心：把“验测与合入”从主控对话卸载到「任务型检查流水线（类 GitHub PR Checks）」

结合 [任务卡生命周期事件与 Hook 架构调查报告](../14_reports/2026-12-24-任务卡生命周期事件与Hook架构调查报告.md)（§8 & §10）与正在推进的**任务型智能体 / 任务 Hook 机制**，建立清晰的职责边界：

```mermaid
flowchart LR
    subgraph Orchestrator["编排层（鲸鲸，轻量化）"]
        O1["拆解需求/缺陷卡<br/>定义 WriteScopes + 验收清单"]
        O2["按 Wave 并行派单 2~3 路<br/>(校验同伴空闲态，防叠单)"]
        O3["仅处理升级决策 / 攒批重启"]
    end

    subgraph Workers["并发施工层（隔离 Worktree）"]
        W1["执行者 A<br/>(worktree-A 编码+定向单测)"]
        W2["执行者 B<br/>(worktree-B 编码+定向单测)"]
    end

    subgraph Checks["系统任务 Hook 层（类 GitHub PR Checks）"]
        E["event_outbox<br/>task.deliverable.posted / gate.queued"]
        C1["Check Node 1: 机检节点<br/>Build + 定向/回归测试 + WriteScope Diff 校验"]
        C2["Check Node 2: 任务型检查智能体<br/>独立只读上下文核对验收清单与边界回归"]
        S["聚合裁决 Check Summary"]
    end

    subgraph Integration["集成层"]
        MQ["WorkflowMergeQueue<br/>无冲突自动合入 master"]
        RB["攒批重启门禁<br/>(纯文档零重启 / Core 攒批一次重启)"]
    end

    O1 --> O2
    O2 --> W1
    O2 --> W2
    W1 -->|"提交 Commit + 交付证明"| E
    W2 -->|"提交 Commit + 交付证明"| E
    E --> C1
    E --> C2
    C1 --> S
    C2 --> S
    S -->|"全绿"| MQ --> RB
    S -->|"任一失败"| W1
    S -->|"需人工/主控拍板"| O3
```

**为什么这一步提效最大？**
- 现状（实测 `2b779df1` & `28bd314a`）：执行者在 worktree 跑完构建测试后，鲸鲸在主对话里亲自 `terminal_start` + `terminal_wait` 重跑 3 轮构建测试，单卡锁死主控 **10～16 分钟**，且主控被锁死期间无法给其他同伴派单或回应新消息。
- 改造后：
  1. 执行者提交 Commit + 交付帖（`deliverable=true` / `pudding.handoff/1`）后，同事务写入 `event_outbox`（`task.deliverable.posted` / `gate.queued`）；
  2. 系统事件消费者（复用 `OutboxCommitInterceptor` + `event_consumer_cursors`）**异步并行拉起多个 PR Check 节点**：
     - **机检节点（非 LLM，纯确定性）**：在对应 worktree/隔离快照跑增量构建、受影响测试套件与 `WriteScopes` 越界 diff 检查（复用 [`TaskGateWorker.cs`](../../Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs) 机检能力，并解除仅限 Docker 的硬绑定，支持本机隔离工作树快速增量跑）；
     - **检查智能体节点（按需拉起临时只读任务型智能体或唤醒独立验收专员）**：并发审阅 Diff、验收清单逐条核对、反向边界与安全/性能红线检查；
  3. **多 Check 节点并发执行，结果聚合为单一 Check Report**：
     - 任一失败 → 系统直接带精确失败日志/行号自动打回原执行者（**零主控中转**）；
     - 全部通过 → 通知鲸鲸一轮确认或自动进入 [`WorkflowMergeQueue.cs`](../../Source/PuddingPlatform/Services/Tasks/WorkflowMergeQueue.cs) 合并，**主控单卡收口耗时从 10～16 分钟降至 < 1 分钟**。

### 4.2 提升有效并发度与消除队列阻塞（Wave 并行派单规范）

1. **按 `WriteScopes` 切分无冲突并行波次（Wave）**：
   - 拆卡时显式填写 `writeScopes`（路径前缀），将互不重叠的 2～3 张卡作为一个 Wave **同时派出**；
   - 派单前调用 `hub_list_peers` 检查目标智能体活跃状态：**严禁向正在执行长任务的同一 CLI 智能体连续叠发第二张卡**（直接消除今日 `前端和规划智能体` 612.5 s 队列等待），优先横向分配给其他空闲执行者（`Codex 助手`、`Codex助手2`、`前端和规划智能体`、`Helium助手`、`反重力GeminiNeon` 等）。
2. **控制单卡执行粒度，减少 80+ 轮超重回合**：
   - 建议单卡变更范围 ≤ 10～15 个文件、目标执行时间 ≤ 10～15 分钟；
   - 对横跨“后端 API + 前端 UI + 端到端测试”的需求，先冻结接口契约再拆为 2 张并行子卡，避免单个 CLI 智能体串行跑 30 分钟且一旦失败重做代价巨大。
3. **执行期定向验证 vs 集成期全量验证分层（加速 CLI 执行 30%～40%）**：
   - 针对 `Codex助手2` 单卡 83 次 `shell`、频现 60～117 s 停顿的问题，在派单契约中明确两级验证策略：
     - **施工期（Worktree 内）**：执行者优先使用 `dotnet test <TargetTestProject> --no-restore --filter <ClassName>` 或定向前端 `vitest` 单测文件快速迭代，避免每次小改动都跑全解决方案构建；
     - **门禁期（PR Checks 节点）**：由系统 Check 节点统一执行受影响项目编译、全量关联回归与文档门禁（`front_matter.py` / `check_md_links.py`）。

### 4.3 合并与重启分级策略（Batch Merge & Batch Reboot）

针对今日 **6 次 `bootstrap_reboot`** 造成的在途打断、重连与缓存重建开销，按变更类型实行三级发布策略：

| 变更级别 | 判定条件 | 合并后动作 | 预期收益 |
|---|---|---|---|
| **L0 零重启** | 仅改动 `Docs/`、`Tests/`、`Tools/` 或注释 | 合入 `master` 即关闭，**不触发构建与 `bootstrap_reboot`** | 消除 ~30% 无谓构建与重启 |
| **L1 仅前端热构建** | 仅改动 `Source/PuddingPlatformAdmin/` 静态资源 | 增量前端构建落盘即可刷新验证，**无需重启 Core** | 消除纯 UI 改动重启税 |
| **L2 Core 攒批重启** | 改动 `Source/Pudding*` 后端 C# 代码 | 默认按 Wave 攒批（每波 2～3 张卡全部通过 Check 合入后**统一做 1 次构建 + 1 次 `bootstrap_reboot`**）；重启前查询 `IAgentAvailabilityProjectionStore`，若存在运行中 CLI/子代理任务则延后至本批交付间隙或仅对 P0 热修走紧急重启 | 重启频次降低 **50%～70%**，消灭半途打断在途长任务 |

### 4.4 与「降低摩擦」规划的 3 个直接衔接点

在刚落地的 `28bd314a`（`grant_peer_access` / `revoke_peer_access`）基础上，配合降低摩擦规划补齐 3 处高频效率断点：

1. **统一标准交付回执模板（零翻找验收）**：执行者完工留言统一包含固定四要素：`branch`、`head_commit`、`changed_files_summary`、`executed_checks`（命令 + 通过数），供 PR Check 节点与验收智能体直接机器解析，减少验收者 3～5 轮 `git log / git status` 摸索。
2. **修补“成功执行却无证据结案”卡死状态**：针对昨夜 `f048e28f`、`c3dd89b5` 出现的 `Execution run ended as 'succeeded' without evidence-bearing task settlement` 阻塞，允许受控读取工作树最新 Commit + 关联交付帖自动回填证据句柄，避免卡片在已完工后空挂数小时。
3. **消息委派与看板绑定状态对齐**：通过 `grant_peer_access` 委派执行时，同步登记 `branch / worktree` 元数据到 `task_execution_bindings`，让系统 PR Check Hook 无论卡片走“标准看板派单”还是“消息委派”都能统一触发检查流水线。
4. **CLI 会话跨重启的 `puddinghub` MCP 失挂防护（现场实测高频摩擦）**：在 2026-12-24 `18:56` 实测中，Core/CLI 服务端重启恢复后的首个长回合出现 `puddinghub` MCP 未就绪/未挂入上下文（`call_mcp_tool` 报 `unknown tool`、`puddinghub` 报 `not allowed in this context`），且易与 CLI 宿主内置的 `send_message`（仅面向内部子代理 Conversation ID）混淆；需在 CLI 会话恢复与启动链路中增加 `puddinghub` MCP 启动就绪校验与自动重试挂载，消除“写完交付却发不出私聊”的收尾摩擦。

---

## 5. 可直接拆卡的施工路线图（供鲸鲸拆解与并行调度）

以下拆分为 **3 个 Wave、共 9 张候选卡**。**同 Wave 内各卡 `writeScopes` 严格互不重叠，可直接 2～3 路并行派出。**

### Wave 1：立竿见影止血与低延迟（1～2 天，3 路可并行）

| 建议卡号 | 标题 | 优先级 | 建议 `writeScopes`（互不冲突） | 建议执行类型 | 核心验收标准 |
|---|---|---|---|---|---|
| **EFF-1** | `SubconsciousRecallPipeline` 心跳/短消息短接 + 双阶段硬超时 + 静态前缀前置 + 本地置信度直通 | **P0** | `Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs`, `ContextPipelineOrchestrator.cs`, `ContextPipeline.cs`, `Tests/PuddingRuntime*` | 后端 CLI（Codex） | ① `system/heartbeat` 召回耗时 < 5 ms；② Flash 调用硬超时 ≤ 2 s 超时优雅降级；③ 静态规则前置后缓存命中显著提升；④ 覆盖单测全绿 |
| **EFF-2** | 心跳信封携带精简在途态势摘要 + 高膨胀工具（`manage_tasks`/`terminal_wait`）默认紧凑输出 | **P1** | `Source/PuddingHost/Services/HeartbeatService.cs`, `Source/PuddingPlatform/Services/TaskTools/ManageTasksTool.cs`, `Source/PuddingRuntime/Tools/BuiltIns/Terminal*` | 后端 CLI（Codex2 / 任务管理智能体） | ① 不限制 `sleep` 行为；② 心跳信封携带在途卡/子代理/未读数摘要；③ `manage_tasks(list)` 与 `terminal_wait` 输出字节 P95 下降 ≥ 50%；④ 单测全绿 |
| **EFF-3** | 编排命令上游瞬时失败受控自动续跑（1 次幂等恢复）+ `DirectLlmClient` 滑动 TTFT 观测与辅助角色快路由回退 | **P1** | `Source/PuddingRuntime/Services/DirectLlmClient.cs`, `Source/PuddingPlatform/Services/Chat*`（命令执行恢复层）, `Tests/PuddingRuntime*` | 后端 CLI（Codex / 独立工作树） | ① 上游传输中断终态可自动 1 次安全续跑（不重复执行非幂等工具），消除 18 分钟空白断档；② 辅助角色支持滑动 TTFT 阈值切备选快模型；③ 含故障注入单测全绿 |

### Wave 2：任务型 Check 流水线（PR Checks）与主控卸载（3～5 天，2～3 路并行）

| 建议卡号 | 标题 | 优先级 | 建议 `writeScopes` | 建议执行类型 | 核心验收标准 |
|---|---|---|---|---|---|
| **EFF-4** | `event_outbox` 补齐交付与门禁中间态事件（`task.deliverable.posted` / `gate.check.completed` / `gate.review.completed`）并修复 SSE 双前缀 | **P1** | `Source/PuddingPlatform/Services/Eventing/`, `Source/PuddingPlatform/Services/Tasks/TaskDiscussionService.cs`, `TaskGateStore.cs`, `TaskController.cs` | 后端 CLI | 对齐 [Hook 调查报告](../14_reports/2026-12-24-任务卡生命周期事件与Hook架构调查报告.md) §8.4 阶段 1；交付帖提交同事务写 `event_outbox`，SSE 事件名规范化且兼容前端 |
| **EFF-5** | PR Checks 式任务检查编排器：支持交付事件自动并行拉起「机检节点（Worktree 增量编测 + WriteScope Diff）」与「独立只读检查智能体」 | **P0** | `Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs`, `TaskGateMachine.cs`, `TaskStageCheckConsumer.cs`（新建）, `Source/PuddingPlatform/Services/Agents/TaskCrewAgentService.cs` | 后端 CLI + 架构复核 | ① 执行者交付后无需鲸鲸介入即并行跑完机检+独立检查；② 任一失败自动带日志退回执行者；③ 全部通过输出结构化 Check Summary |
| **EFF-6** | 降低摩擦收口：消息委派登记 `branch/worktree` 绑定 + 标准交付回执 + 自动证据回填 + CLI 重启 `puddinghub` MCP 就绪护栏 | **P1** | `Source/PuddingPlatform/Services/Tasks/TaskDiscussionService.cs`, `TaskAgentCommandService.cs`, `Source/PuddingAgentHub*`, `Source/PuddingCliRuntime/` | 后端 CLI | ① 无论走标准派单还是消息委派（`grant_peer_access`），提交交付均可触发 PR Checks，消除 `succeeded without evidence-bearing task settlement` 空挂；② CLI 会话跨重启恢复时校验 `puddinghub` MCP 就绪挂载，消除 `hub_send_message` 偶发失挂 |

### Wave 3：合并重启攒批治理与并行编排规范化（1～2 周）

| 建议卡号 | 标题 | 优先级 | 建议 `writeScopes` | 建议执行类型 | 核心验收标准 |
|---|---|---|---|---|---|
| **EFF-7** | 合并与重启分级（L0 零重启 / L1 前端热构建 / L2 Core 攒批重启 + 重启前活跃在途检查） | **P1** | `Source/PuddingPlatform/Services/Tasks/WorkflowMergeQueue.cs`, `Source/PuddingRuntime/Tools/BuiltIns/Bootstrap*` | 后端 CLI | 纯文档/测试合入不触发重启；重启前自动检测活跃 CLI/子代理并提示/等待安全窗口 |
| **EFF-8** | 派单调度规范与执行期定向单测指引落地（主控 Prompt / Runbook + `hub_list_peers` 忙闲防叠单提示） | **P2** | `Docs/10_conventions/`, `Docs/13_runbooks/`, `Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs` | 规划/文档智能体 | 固化 Wave 2～3 路并行派单、禁止同 CLI 叠单、施工期定向 `--filter` 单测规范 |
| **EFF-9** | 效率看板与前后对比只读脚本（补齐 `Tools/Diagnostics/query_metrics.py` `mode=ro` + 索引时间下推 + 并发/TTFT/单卡周期统计） | **P2** | `Tools/Diagnostics/`, `dev-up.py` | 任意空闲智能体 | 修复昨日报告 P2 诊断脚本问题，一键产出 Wave 前后量化对比表 |

---

## 6. 量化验收指标（前后对照口径）

所有指标均以只读采集 `D:\Data\telemetry\harness-*.jsonl` 与 `D:\Data\databases\pudding_platform.db` 为唯一口径，按自然日（BJT）做 Wave 前后对比：

| 维度 | 指标 | 12-24 实测基线 | Wave 1 目标 | Wave 2+3 目标 |
|---|---|---:|---:|---:|
| **主控延迟** | `memory_recall` 耗时 P50 / P95 | 3.3 s / 17～57 s | **≤ 0.3 s / ≤ 2.2 s** | ≤ 0.2 s / ≤ 2.0 s |
| **心跳减负** | 纯心跳回合总耗时（不限制 `sleep`） | 11.7～15.3 s | **≤ 7 s** | ≤ 5 s |
| **主控收口** | 鲸鲸单卡验收合并耗时 | 9.8～16.1 min（含 5～6 min 串行 `terminal_wait`） | ≤ 6 min | **≤ 1.5 min**（验测卸载至 PR Checks） |
| **失败恢复** | 上游瞬时中断后的静默空白断档 | 最高 18.1 min | **≤ 30 s**（自动 1 次续跑） | ≤ 30 s |
| **并行吞吐** | 活跃工作时段 ≥2 智能体并行占比 | 21.0% | ≥ 35% | **≥ 50%** |
| **端到端周期** | 常规 P1 开发卡从建卡到合入关闭 | 40～68 min | 25～40 min | **15～25 min** |
| **重启扰动** | 每日 `bootstrap_reboot` 次数 | 6 次/日 | ≤ 4 次/日 | **≤ 2 次/日**（攒批窗口） |
