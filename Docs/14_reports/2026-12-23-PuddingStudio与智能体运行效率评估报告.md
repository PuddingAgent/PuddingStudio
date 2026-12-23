---
title: PuddingStudio 与智能体运行效率评估报告
author: default.global_general-assistant.8795fa835bdc42c48f187410af8f6c22
date: 2026-12-23
last_reviewed: 2026-12-23
status: active
description: "基于 2026-12-16 至 2026-12-23 生产运行日志、SQLite 账本、Harness 遥测与技能注入数据的综合效率评估，覆盖 LLM 成本与前缀缓存、回合延迟拆解、工具与子代理效能、平台存储/调度/错误聚类以及诊断脚本自检。"
categories: [docs, reports]
tags: [efficiency, telemetry, cache, latency, agents, diagnostics]
related_docs: [Docs/README.md, Docs/08_how_debuge/README.md, Docs/08_how_debuge/15-按日期归档的诊断记录.md, Docs/13_runbooks/定时巡检.md, Docs/14_reports/2026-12-20-桌面操作152次工具调用效率评估.md]
related_files: [Tools/Maintenance/inspect-house.ps1, Tools/Diagnostics/pudding_paths.py, Tools/Diagnostics/query_metrics.py, Tools/Diagnostics/audit_task_board.py, dev-up.py]
slug: reports-puddingstudio-agent-efficiency-20261223
draft: false
---

# PuddingStudio 与智能体运行效率评估报告

> **核心结论（先看三件事）**：
> 1. **近 48 小时运行稳定性急剧恶化**：Harness 回合失败率从 12-16～12-20 的 **0.0%～3.0%** 飙升至 12-22 的 **52.3%（139/266）** 与 12-23 的 **63.4%（85/134）**，直接诱因是 DeepSeek 上游连接提前重置（`transport.response_headers_reset` / SSL 失败）叠加首字延迟（TTFT）劣化 **8.6 倍**（P50 由 983 ms 升至 8,441 ms），且缺少上游退避/熔断机制。
> 2. **缓存命中率 96.99% 距 99% 目标仍有 2 个百分点缺口，且成本高度集中于两处可治理失血点**：7 个完整自然日累计消耗 **21.63 亿 Token / ¥157.30**；前缀稳定时命中率已达 **98.99%**，但仅占 3.4% 请求的 `tool_spec_changed` 造成了 **52.5% 的缓存未命中与 29.0% 的总费用（¥45.67）**，另有仅占 0.94% Token 的非流式后台 `chat`（记忆召回、压缩重放、技能提取）消耗了 **12.4% 的总费用（¥19.45）**。
> 3. **平台后台存在多项高成本静默内耗**：`memory_recall` 占上下文组装耗时的 **98.0%**（每回合固定等待 P50 3.27 s～4.00 s）；Skill 关键词因包含 `"in"` / `"on"` / `"ID"` / `"OS"` 等停用词/短词 4 天误注入 **12.68 MB**；`pudding_platform.db` 达 **12.23 GB**（含 **47.0% / 5.75 GB** 可回收空闲页）且用量日聚合已滞后 **12 天**；`PuddingDesktop.Guardian` 处于 `STALE_ADOPTION` 失管状态；现有 Python 诊断工具链因根 `dev-up.py` 转发 shim 缺少 `__main__` 守卫而批量不可用。

---

## 1. 评估范围、数据来源与口径说明

本次评估严格遵循[诊断记录口径约定](../08_how_debuge/15-按日期归档的诊断记录.md)，**全部为只读采集**（所有 SQLite 连接使用 `file:...?mode=ro` + `PRAGMA query_only=ON`，未执行 `dbstat` 全库扫描或在线 `backup()`，未修改生产配置或重启服务）。

| 维度 | 取证口径与实际样本 |
|---|---|
| 采集时刻与代码基线 | `2026-12-23 15:30～15:40 BJT (UTC+8)`，仓库 HEAD `d6a63fe` |
| 主评估窗口（完整 7 日） | 北京时间 `2026-12-16 00:00:00` 至 `2026-12-22 23:59:59`（UTC `[2026-12-15 16:00:00, 2026-12-22 16:00:00)`） |
| 当日观察窗口（不完整） | 北京时间 `2026-12-23 00:00:00` 至 `15:35 BJT`，与完整 7 日分开列示、不混算 |
| 结构化账本 | `D:\Data\databases\pudding_platform.db`（12.23 GB）、`llm_usage.db`（余额对账）、`pudding_memory.db`（1.15 GB）、`code-index\code_index.db`（3.10 GB） |
| 遥测与日志 | `D:\Data\telemetry\harness-2026-12-16..23.jsonl`（1,299 条回合）、`D:\Data\skill-usage\skill-usage-20261220..23.jsonl`（1,863 条注入）、`D:\Data\logs\system\`、`D:\Data\logs\error\`（91 文件 / 3,501 条错误） |
| 账本隔离原则 | Gateway 账本（`llm_gateway_usage_events`）作为总量与费用唯一真源；`TokenUsageEvents` 仅作归因拆解，绝不与 Gateway 叠加 |

---

## 2. 平台基础设施、启动与资源效率

### 2.1 运行进程资源与 Guardian 失管风险

在 24 逻辑核主机上对核心进程进行 10 秒双段增量采样（2×5 s），并对比 `inspect-house.ps1` 快照：

| 进程 | PID | 启动时间 (BJT) | 10s 整机 CPU% | 累计 CPU (s) | 工作集 (MB) | 私有内存 (MB) | 状态说明 |
|---|---:|---|---:|---:|---:|---:|---|
| `PuddingAgent` (Core) | 6984 | 12-23 15:13:02 | **1.03%** | 512.1 | **885.7** | 719.0 | 8 分钟内 WS 从 737.6 → 763.0 → 885.7 MB 持续爬升，单核占用约 25% |
| `PuddingDesktop` (Shell) | 8568 | 12-23 15:13:01 | 0.01% | 8.6 | 264.2 | 215.8 | 空闲期 CPU 表现健康 |
| `PuddingDesktop.Guardian` | 1768 | 12-23 13:43:40 | 0.01% | 48.4 | 104.9 | 70.0 | **异常：`STALE_ADOPTION`（`adopt=26968`），未监管当前 PID 8568** |
| `codex`（5 实例合计） | 多 PID | 13:44～14:24 | 0.24% | 54.4 | 1,154.0 | 710.5 | 外部 CLI 助手常驻进程，其中 2 个实例工作集 343～402 MB |
| `msedgewebview2`（多进程） | 多 PID | — | <0.05% | — | ~1,650+ | — | 含历史累计 CPU 97.6 s / 77.6 s 的渲染子进程（未隔离非 Pudding 进程） |

> **关键发现**：`inspect-house.ps1` 的 `guardian` 探针直接检出 `STALE_ADOPTION (guardian=1768 adopt=26968)`，当前 Guardian 实际处于空转状态，若 Desktop 异常退出将无法拉起恢复。

### 2.2 Core 启动频次与分阶段耗时

解析 12-16～12-23 系统日志中的 `[StartupPhase]` 埋点，共检出 **41 次完整启动**（12-20：7 次、12-21：8 次、**12-22：16 次**、12-23 截至 15:30：**10 次**，重启频率极高）。

| 指标 / 启动阶段 | 正常区间 (ms) | 最慢样本 (ms) | 占比与归因 |
|---|---:|---:|---|
| 端到端 `ready` 总耗时 | **5,089 ～ 7,280** | **101,155**（12-22 14:13） | 常规约 5～7 s；异常峰值超过 100 s |
| `server-started`（全部 HostedService 启动） | 2,942 ～ 3,488 | **71,808** | 恒定占启动耗时 **50%～60%**，是最大瓶颈 |
| `schema-ConnectorStreamProjectionSchemaBootstrapper` | 515 ～ 1,726 | 1,804 | 部分启动触发长达 1.5 s+ 的表结构检查/校验 |
| `jieba-backfill` | 335 ～ 2,019 | **8,151** | 每次启动都执行回填探测，磁盘争用时膨胀至 8 s |
| `schema-AppUserSchemaBootstrapper` | 487 ～ 940 | 3,246 | 启动期稳定占 0.5 s 左右 |

### 2.3 存储膨胀与数据库健康度

`D:\Data` 总占用 **26.55 GB / 92,814 文件**（D 盘剩余 233.9 GB / 50.2%）。前 6 大目录如下：

| 目录 / 数据库 | 体积 | 文件数 | 健康评估与核心风险 |
|---|---:|---:|---|
| `databases/`（合计） | **16.51 GB** | 11 | 占整个 `D:\Data` 的 **62.2%** |
| └ `pudding_platform.db` | **12.23 GB**（WAL 17.5 MB） | 1 | **47.0%（5.75 GB / 1,471,318 页）为可回收 freelist 空闲页**；`conversation_events` 166.6 万行 |
| └ `code-index\code_index.db` | **3.10 GB** | 1 | 含 **16.9% 空闲页**；主项目 `PuddingAgent` 自 2026-10-06 起停留在 `Registering`（索引中断未完成） |
| └ `pudding_memory.db` | **1.15 GB**（WAL 4.0 MB） | 1 | `CompositionSnapshots` 达 **140,466 行**、`Messages` 46,144 行，但 `Memories=0`、`MemoryFacts=0` |
| `workspaces/` | **4.73 GB** | **66,543** | 小文件密集，显著放大索引与杀毒/目录遍历开销 |
| `runtime/` | **3.85 GB** | 13,964 | CLI 会话绑定与运行态产物持续累积 |
| `browser/` | 990.3 MB | 6,492 | 浏览器 Profile 缓存 |
| `fulltext-index/` | 464.6 MB | 169 | 全文索引目录 |
| `logs/` | 295.7 MB | 2,206 | 含 19 个单文件 1～5.4 MB 的 `compaction` 诊断 JSONL |

**数据治理红线告警**：`llm_usage_daily_aggregates` 最新日期停留在 **`2026-12-11`（已滞后 12 天）**。按 `inspect-house.ps1` 机制说明，若在未补齐日聚合前触发明细裁剪，**12-12 至今的全部成本历史将永久丢失**。

### 2.4 8 日错误日志聚类（3,501 条错误）

12-16～12-23 共扫描 91 个错误日志文件，累计 **3,501 条** `[ERR]` 记录（12-22 单日峰值 **916 条**，12-23 截至 15:30 已 **562 条**）：

| 排名 | 组件 Tag | 错误数 | 占比 | 实证根因 |
|---:|---|---:|---:|---|
| 1 | `SessionChunkIndexer` | **1,602** | **45.8%** | 持续连接本地 Embedding 端点 `127.0.0.1:1234` 被拒绝（`SocketException 10061`），每条消息均反复失败落盘 |
| 2 | `RoslynCSharpIndexer` | **519** | **14.8%** | `No instances of MSBuild could be detected`（`MSBuildLocator.RegisterDefaults()` 失败），C# 语义索引批量失效 |
| 3 | `AgentExecutionService` | **463** | **13.2%** | DeepSeek 流式请求传输重置（`ResponseEnded`）与 SSL 建连失败引发回合终态报错 |
| 4 | `MessageDeliveryDispatcher` | **425** | **12.1%** | 向 CLI 智能体派单时触发 `UnauthorizedAccessException`（“当前账号无权使用此智能体绑定的 CLI 安装” / “无法核实发信账号”） |
| 5 | `DirectLlmClient` | **251** | **7.2%** | `provider=deepseek` 在 `await_response_headers` 阶段重试 3/3 全部失败（单次耗时 51～228 s） |
| 6 | `ConnectorHost` | **88** | **2.5%** | `slack:edab99866cbc45ff954bdd944365b972` 凭据文件缺失/无效，每次重启必报 |
| 7 | `McpClient` | **84** | **2.4%** | 连接 `127.0.0.1:5100`（独立 `PuddingCodexService`）被拒，每次重启必报 |

---

## 3. LLM 成本、Token 结构与前缀缓存效率

### 3.1 完整 7 日与当日 Gateway 账本汇总（含真实余额对账）

以 `llm_gateway_usage_events` 为唯一总量口径，按北京时间自然日聚合，并与 `llm_usage.db` 的 DeepSeek 真实账户余额（`LlmBalanceCurrencySample`）交叉核对：

| 北京时间日期 | 请求数 | Prompt Tokens | Completion Tokens | Cache Hit Tokens | Cache Miss Tokens | 缓存命中率 | 本地账本 (¥) | 余额实扣 (¥) | 对账偏差 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-12-16 | 852 | 78,297,363 | 387,117 | 74,330,752 | 3,966,611 | 94.93% | 8.29 | 11.08* | 含跨日采样起始偏移 |
| 2026-12-17 | 397 | 38,865,143 | 177,000 | 36,624,764 | 2,240,379 | 94.24% | 4.06 | 5.01* | 含其他外部调用/偏移 |
| 2026-12-18 | 2,287 | 610,278,730 | 1,369,380 | 590,937,216 | 19,341,514 | 96.83% | 52.25 | (含充值) | 当日充值余额 24.6→272.1 |
| 2026-12-19 | 871 | 250,629,513 | 594,288 | 244,366,975 | 6,262,538 | 97.50% | 13.53 | 13.61 | **-0.6%** |
| 2026-12-20 | 2,319 | 510,140,130 | 1,318,201 | 491,505,152 | 18,634,978 | 96.35% | 33.74 | 33.80 | **-0.2%** |
| 2026-12-21 | 1,415 | 310,131,351 | 558,248 | 304,349,312 | 5,782,039 | **98.14%** | 19.52 | 19.51 | **+0.05%** |
| 2026-12-22 | 1,928 | 359,127,162 | 897,194 | 350,390,528 | 8,736,634 | 97.57% | 25.90 | 25.94 | **-0.15%** |
| **完整 7 日合计** | **10,069** | **2,157,469,392** | **5,301,428** | **2,092,504,699** | **64,964,693** | **96.99%** | **157.30** | — | 12-19～22 精度 >99.4% |
| *2026-12-23 (至 15:35)* | *922* | *118,023,050* | *357,583* | *113,349,248* | *4,673,802* | *96.04%* | *12.18* | *9.79 (DeepSeek)* | *含 3 次 gpt-6.2-sol ¥1.90* |

> **关键观察**：
> - 完整 7 日内 100% 计费流量均走 `deepseek/deepseek-flash`；12-23 新增 3 次 `fastrouter/gpt-6.2-sol` 子代理调用（56 万 Prompt Token，**缓存命中率 0.0%**，单次均价 ¥0.63，合计 ¥1.90）。
> - **极端集中度**：鲸鲸主会话 `3f52368a35ef49ab834991e897e8715f` 在完整 7 日内发出 8,567 次请求，占全平台 **99.0% 的总 Token（21.41 亿）** 和 **93.1% 的费用（¥146.52）**，单会话缓存命中率 **97.26%**。
> - **操作类型成本倒挂**：`chat_stream`（8,735 次，占 99.06% Token）命中率 **97.56%**、花费 ¥137.84；而 `chat` 非流式调用（1,334 次，**仅占 0.94% Token**）命中率仅 **32.14%**，却花费 **¥19.45（占总费用 12.37%）**。

### 3.2 缓存未命中归因（`TokenUsageEvents` + `context_layer_metric_events`）

使用 `TokenUsageEvents`（完整 7 日 10,235 条归因记录，**仅用于归因，不与 Gateway 叠加**）按 `PrefixChangeReason` 拆解：

| `PrefixChangeReason` | 请求数 | 请求占比 | Prompt Tokens | Cache Miss Tokens | Miss 占比 | 命中率 | 归因费用 (¥) | 费用占比 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **`tool_spec_changed`** | **351** | **3.4%** | 97,904,309 | **34,101,941** | **52.5%** | **65.17%** | **45.67** | **29.0%** |
| `(null/unchanged)` | 9,468 | 92.5% | 2,046,886,769 | 20,653,941 | 31.8% | **98.99%** | 96.72 | 61.5% |
| **`compaction_replay`** | **323** | **3.2%** | 8,344,020 | **7,592,021** | **11.7%** | **9.01%** | **11.68** | **7.4%** |
| `session_rehydrated` | 77 | 0.8% | 2,955,308 | 1,557,292 | 2.4% | 47.31% | 2.12 | 1.3% |
| `compaction_checkpoint` | 3 | 0.03% | 1,022,479 | 947,471 | 1.5% | 7.34% | 0.95 | 0.6% |
| 其他（`system_prompt`/`history_anchor`） | 13 | 0.1% | 160,002 | 111,746 | 0.2% | 30.16% | 0.13 | 0.1% |

按上下文分层（`context_layer_metric_events`，12-16 至今共 9,579 次快照）下钻，根因非常清晰：

| 上下文层 | 非历史层 Token 占比 | P50 Tokens | P95 Tokens | Max Tokens | 变更率 | 不同 Hash 数 | 主要变更原因 |
|---|---:|---:|---:|---:|---:|---:|---|
| **`L1-TOOL-DEFINITIONS`** | **64.24%** | **11,243** | **33,840** | **34,074** | **3.73%** | **198** | `tool_spec_changed` (357) |
| `L0-STATIC` | 26.06% | 7,176 | 7,176 | 15,165 | 0.01% | 28 | 高度稳定 |
| `L9-CURRENT` | 3.49% | 1,130 | 1,438 | 59,032 | 11.27% | 1,069 | `history_changed` (1,080) |
| `L4-PINNED` | 1.67% | 456 | 486 | 486 | 0.01% | 3 | 高度稳定 |
| `L0-AGENTS-ROSTER` | 1.07% | 279 | 310 | 669 | 0.13% | 25 | 低频变化 |
| `L6-CONTEXT-AUGMENT` | 0.59% | 242 | 470 | 569 | **9.95%** | 329 | `layer_hash_changed` (566) |
| `L9-TOOL-CATALOG` | 0.33% | 248 | 289 | 484 | **7.33%** | 18 | `tool_spec_changed` (238) |
| `L9-TASK-GUIDANCE` | 0.37% | 437 | 667 | 1,473 | **6.51%** | 53 | `layer_hash_changed` (165) |

**深度诊断**：
1. **`L1-TOOL-DEFINITIONS` 位于最前部且持续膨胀/抖动**：当长会话上下文已累积到 200K～500K Token 时，哪怕中段 `search_tools` 追加或调整 1 个工具定义，`L1-TOOL-DEFINITIONS` 的 Hash 变化也会瞬间击穿其后全部历史消息的 KV Prefix Cache，单次冷启即损失 10 万～50 万缓存命中 Token。
2. **后台辅助调用几乎零缓存**：`subconscious_memory`（984 次，命中率 **6.85%**，¥6.17，其中 `subconscious-recall:6a8` 793 次命中率仅 **2.06%**）和 `agent_compaction_llm`（323 次，命中率 **9.01%**，¥11.68）合计消耗 **¥17.85（11.3% 总成本）**。
3. **工具输出占历史上下文的 41.1%**：在带分项统计的 9,088 条记录中，`HistoryMessageTokens` 合计 20.93 亿，其中 `ToolResultTokens` 高达 **8.60 亿（41.1%）**、`ConversationTokens` 12.30 亿（58.8%），过大的原始工具回执长期驻留历史并被逐轮重传。

---

## 4. 智能体执行链路、工具与技能效率

### 4.1 回合成功率与耗时拆解（Harness 遥测）

| 指标 | 完整 7 日（12-16～12-22，n=1,165） | 当日不完整（12-23 至 15:35，n=134） | 变化趋势 |
|---|---:|---:|---|
| 回合终态分布 | Done **996 (85.5%)** / Failed **156 (13.4%)** / Cancelled 13 | Done **45 (33.6%)** / Failed **85 (63.4%)** / Cancelled 4 | **严重劣化**（12-22 失败率 52.3% → 12-23 63.4%） |
| 单回合总耗时 P50 / P95 / Max | 25.5 s / 416.1 s / **5,644.1 s (94 min)** | **103.3 s** / **599.5 s** / 1,462.6 s | P50 恶化 **4.1×** |
| 每回合轮数 / 工具数 P50 (P95, Max) | 4 轮 (27, 153) / 3 工具 (28, 152) | 3 轮 (27, 54) / 2 工具 (33, 55) | 轮数稳定，单轮耗时剧增 |
| **首字延迟 `providerTtftMs` P50 / P95** | **983 ms / 7,500 ms** | **8,441 ms / 40,819 ms** | **P50 劣化 8.6×，P95 劣化 5.4×** |
| 模型耗时占比 (`modelMs`) | 38.97%（44,771 s） | **71.63%**（15,693 s） | 上游慢/重试吞噬了 7 成时间 |
| 工具耗时占比 (`toolMs`) | **47.40%**（54,458 s） | 19.86%（4,351 s） | 正常期工具是第一大耗时项 |
| **压缩耗时占比 (`compactionMs`)** | **8.11%**（仅 7 次合计 **9,321 s**） | 0.0%（0 次） | **单次压缩 P50 23.2 min、Max 55.1 min！** |
| **上下文组装占比 (`contextAssembleMs`)** | 3.91%（4,497 s，P50=3.30 s） | **7.65%**（1,675 s，P50=4.06 s，P95=**54.2 s**） | **98.0%～99.6% 耗时全在 `memory_recall`** |
| 请求准备 (`llmPrepareMs`) | 1.40%（P50=503 ms，Max=250.6 s） | 0.76%（P50=334 ms，P95=6.12 s） | 整体可控，长历史有明显尾延迟 |
| 历史加载 (`historyLoadMs`) | 0.20%（P50=123 ms，P95=724 ms） | 0.11%（P50=153 ms，P95=262 ms） | 表现优秀 |

**三大核心链路瓶颈解析**：
1. **`memory_recall` 是每回合必经的 3～54 秒延迟墙**：在 1,165 次回合的 `contextStagesMs` 中，除 `memory_recall`（P50 3,272 ms、P95 6,720 ms、Max 59,910 ms）外，其余 9 个阶段（`static`、`pinned_memory`、`skills`、`agent_roster`、`tools` 等）P50 合计不足 **10 ms**。而 `memory_recall` 同步调用 LLM 且 12-23 上游波动时 P95 飙至 **54.19 s**，直接把“收到消息 → 发出首轮主模型请求”的冷等待拉长到近 1 分钟。
2. **极长同步压缩阻塞回合达 23～55 分钟**：完整 7 日仅触发 7 次非零 `compactionMs`，却累计阻塞 **2.59 小时**（例如 12-18 两次分别 3,304.8 s 与 1,590.8 s、12-19 一次 1,393.0 s、12-22 一次 2,187.1 s，12-20 两次耗时 588.8 s / 244.8 s 后依然以 `Failed` 告终），且期间对应 `compaction_replay` 产生 323 次低缓存请求。
3. **LLM 流式重试空耗严重**：`telemetry_metric_events` 显示近 8 天 `llm.chat_stream` 发生 **647 次重试**（平均耗时 37.5 s/次，累计空等约 **6.7 小时**）和 **229 次最终失败**（平均等满 **80.5 s** 后失败）。12-22 凌晨 02:00～05:00 BJT（UTC 18:00～21:00）连续 4 小时保持每小时 19～21 次失败，系统仍在无退避地持续重试。

### 4.2 工具调用效率与失败模式（9,465 次执行）

基于 `telemetry_metric_events (tool.execution)` 与 Harness 工具明细（12-16～12-23，总计 **9,465 次调用、461 次失败 / 4.87%、累计执行耗时 60,540.9 s = 16.82 小时**）：

| 工具名 | 调用次数 | 失败次数 | 失败率 | 累计耗时 (s) | 耗时占比 | P50 (ms) | P95 (ms) | Max (ms) | 输出体积 (MB) | 超大输出数 | 主要问题特征 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| `terminal_wait` | 243 | 0 | 0.00% | **28,782.5** | **47.54%** | **59,958** | 456,173 | 607,074 | 0.71 | 25 | 阻塞式等待占近半数工具时长 |
| `shell` | **3,909** | **279** | **7.14%** | **27,980.2** | **46.22%** | 638 | 40,456 | 621,340 | **6.04** | **98** | `exit_1`(124)、`timeout`(52)、`syntax`(35)；`toolSpills` 第一名 |
| `terminal_start` | 348 | 0 | 0.00% | 1,872.0 | 3.09% | 3,099 | 10,158 | 142,242 | 0.89 | 15 | 启动终端命令 |
| `query_session_logs` | 30 | 1 | 3.33% | **908.1** | 1.50% | **36,582** | 48,810 | 63,994 | 0.00 | 0 | **单次检索中位数 36.6 秒**，疑似大范围磁盘/索引慢查 |
| `computer_snapshot` | 41 | 7 | **17.07%** | 473.6 | 0.78% | 964 | **55,012** | 90,892 | 0.23 | 5 | 高失败率 + 55 秒长尾 |
| `search_grep` | 549 | 18 | 3.28% | 195.9 | 0.32% | 198 | 987 | 31,977 | 0.71 | 6 | 偶发大范围慢扫 |
| `computer_step` / `act` / `input` | 162 | 21 | **12.96%** | 122.1 | 0.20% | 38～1,094 | 1,510～2,583 | 3,081 | 0.20 | 0 | 桌面操控三件套失败率 8.1%～17.4% |
| `manage_tasks` | **1,165** | **78** | **6.70%** | 31.6 | 0.05% | 11 | 108 | 508 | **5.03** | **110** | **超大输出次数第一（110 次 / 5.03 MB）**，易撑爆上下文 |
| `file_read` | 788 | 10 | 1.27% | 7.0 | 0.01% | 3 | 9 | 2,303 | 2.58 | 9 | 极快且稳定 |
| `goal_read` | 96 | 0 | 0.00% | 2.8 | 0.00% | 13 | 48 | 980 | **2.04** | **96** | **100% 触发超大输出（96/96）**，平均单次 22 KB |
| `save_memory` | 14 | 7 | **50.00%** | 7.7 | 0.01% | 58 | 3,040 | 3,040 | 0.01 | 0 | 一半调用失败 |
| `read`（幻觉工具名） | 10 | 10 | **100.0%** | — | — | — | — | — | — | — | 模型反复误调 `read`（应为 `file_read`），全部 `not_found` |

> **关键发现**：
> - `terminal_wait` + `shell` 合占 **93.76%** 的工具执行时间；其中 `shell` 的 **52 次超时** 和 **35 次语法错** 是可直接通过提示词约束与预检压缩的纯浪费。
> - `manage_tasks`（110 次超大，5.03 MB）与 `goal_read`（96/96 次 100% 超大，2.04 MB）输出缺乏默认摘要/分页裁剪，直接推高 `ToolResultTokens`（占历史 41.1%）并触发 `toolSpills`（7 日 220 次 + 今日 51 次）。

### 4.3 Skill 自动注入严重误匹配（上下文污染源）

分析 `D:\Data\skill-usage\skill-usage-20261220..23.jsonl`（4 天累计 **1,863 次事件**，100% 为 `injected`，全部命中鲸鲸 `6a8`，累计注入 **12.68 MB** 文本）：

- **全局最高频触发词竟是英文停用词与 2 字母缩写**：`"on"` (53)、`"in"` (53)、`"ID"` (53)、`"to"` (38)、`"not"` (38)、`"as"` (38)、`"DI"` (38)、`"UI"` (34)、`"OS"` (34)！
- **典型误注入案例**：
  - `fix-missing-wpf-static-resource-in-appxaml`：仅靠 `"in"` 匹配 **53 次**，注入 **263.5 KB**；
  - `web-view2-os-input-diagnostic`：仅靠 `"OS"` 匹配 **34 次**，单次 16.4 KB，共注入 **556.8 KB**；
  - `harden-filesystem-operations-with-strict-id-and-path-validation`：仅靠 `"ID"` 匹配 **53 次**，共注入 **526.4 KB**；
  - `add-regression-tests-and-mutation-test-security-fixes-before-commit`：命中 `"and"` 等词 **53 次**，单次 **22.5 KB**，共注入 **1.19 MB**。
- **直接后果**：不仅白白消耗 Token、干扰模型注意力，还会频繁引起上下文增量变化与提前触达压缩阈值。

---

## 5. 多智能体、子代理、任务看板与调度效率

### 5.1 各智能体命令吞吐与等待/执行画像（`chat_execution_commands`）

完整 7 日共产生 **1,348 条执行命令**（`succeeded` 1,164 / 86.4%、`failed` 182 / 13.5%、`cancelled` 2）；今日（不完整）**148 条**（`succeeded` 56 / 37.8%、`failed` 87 / 58.8%、`running` 3、`waiting_child` 1、`pending` 1）。

| 智能体 | 类型 | 7 日命令数 | 排队 P50 (s) | 排队 P95 (s) | 执行 P50 (s) | 执行 P95 (s) | 效率特征 |
|---|---|---:|---:|---:|---:|---:|---|
| 鲸鲸 (`6a8`) | API (`deepseek-flash`) | **1,043** (77.4%) | 1.04 | 14.46 | 26.9 | 434.4 | 绝对主力；今日 P50 升至 103.3 s，最大排队 69.6 min |
| 前端和规划智能体 (`87f0...`) | Antigravity | 69 | 0.93 | 98.13 | 364.1 | 2,048.4 | 中长任务型，单次中位 6.1 min |
| Codex 助手 (`fb16...`) | Codex CLI | 58 | 0.96 | **482.44** | **1,082.3** | **3,601.5** | 单次重型（中位 18 min），P95 贴近 3,600 s 硬超时 |
| 密评工具开发助手 (`8b30...`) | API | 37 | 0.94 | 1.99 | 43.2 | 88.2 | 排队低、耗时平稳 |
| Codex助手2 (`1ab2...`) | Codex CLI | 34 | 1.57 | **1,153.59** | **1,131.7** | **3,600.8** | 排队 P95 近 19.2 min，同样触达 3,600 s 超时上限 |
| 任务管理优化智能体 (`778e...`) | Codex CLI | 14 | 1.43 | 115.60 | **1,580.0** | 3,476.7 | 单次中位 26.3 min |
| Helium助手 (`24c4...`) | Antigravity | 10 | 1.47 | 55.03 | 115.0 | 1,977.3 | 轻量调用 |

> **附注**：经 `hub_list_peers` 核对，当前 3 个 Antigravity 系同伴（`Helium助手`、`前端和规划智能体`、`Claude助手`）的 `quota_health.state` 均为 `disabled`，Codex/DSH 助手均为 `unknown`，仅鲸鲸（`deepseek`）处于 `healthy`（余额 ¥169.45）。

### 5.2 子代理（`sub_agent_runs`）与 `execution_runs` 遗留状态

- **全历史 1,910 次子代理运行**：`completed` 1,334 次（**69.8%**，均耗时 8.6 min / 42.6 轮），`failed` 411 次（**21.5%**，均耗时 9.9 min / 49.9 轮），`interrupted` 79 次（4.1%，均时长 3.3 小时），`budget_exhausted` 42 次（2.2%，均 **132.9 轮** / 23.8 min），`cancelled` 23 次，`timed_out` 20 次。
- **近期 `workspace-task-agent` 连续 3 次全部因压缩拦截失败**（12-22 1 次 + 12-23 2 次）：全部在第 10 轮（仅 18～25 秒）报错“*上下文已达到配置的压缩阈值，但整理尚未完成；已暂停模型请求*”，对应看板缺陷卡 `2470f7d5`（*子代理上下文每轮膨胀约 85k token，压缩无候选被拦*）。
- **`execution_runs` 未闭合记录**：全库仍有 **89 条 `lease_lost` 且 `completed_at IS NULL`** 的历史记录（近 8 天新增 35 条 `lease_lost`），需避免被监控/投影误判为活跃占用。

### 5.3 任务看板、调度器与消息投递队列

1. **五分钟调度器 100% 空转**：12-16～12-23 共执行 **2,124 次 `task_scheduler_scan_runs`**（平均 1.40 s、P50 199 ms、P95 596 ms，但出现过 **819.5 s / 13.7 分钟** 的异常长扫描！），结果 **`eligible=0`、`started=0`（100.0% 零派发）**，仅执行了 51 次 `repaired`。当前看板状态分布为 `Draft(5)`、`NeedsRework(2)`、`Completed(76)`、`Cancelled(205)`、`Archived(78)`、`Status=12(54)`，没有处于 `Ready` 且开启自动派发的有效任务。
2. **看板脏数据较历史基线明显反弹**（复刻 `audit_task_board.py` 只读审计项）：
   - `Completed(8)` 缺 `TaskCompleted(10)` 事件：**0**（已清零，优于原基线 31）；
   - `task_execution_bindings` 中 `execution_id` 或 `session_id` 为空：**85**（较原基线 33 **上升 +158%**）；
   - 停留在 `Assigned(0)/Accepted(1)` 的 `task_assignment_attempts`：**36**（与原基线持平，长期未清理）；
   - `task_assignment_attempts.status = 4`（疑似异常泄漏）：**103**（较原基线 19 **上升 +442%**）。
3. **消息投递队列（`message_deliveries`）滞留与死信**：
   - **`queued` 滞留 17 条**：最久一条自 **`2026-07-23` 已滞留 153 天**（8 条发往 `user/owner` 或飞书 `ou_...`，9 条发往历史 `external_agent/external-pat_*` 测试目标），`attempt_count=0`，永远无人消费。
   - **`dead_letter` 114 条**：其中 **96 条（84.2%）** 集中发生在近期发往 4 个 CLI 同伴（`Codex 助手` 33、`Codex助手2` 29、`任务管理优化智能体` 18、`前端和规划智能体` 16），失败原因均为 CLI 发送方校验/权限拒绝；这直接导致看板上仅有的 2 个活跃任务（`2470f7d5`、`e4bb7070`）双双退回 `NeedsRework (delivery_terminal_without_execution)`。
4. **Goal 引擎与潜意识后台**：
   - 全库 27 个 `goal_runs`（最后活跃于 2026-09-20）仅 **2 个 Completed（7.4%）**，17 个 `Failed`、7 个 `BudgetExhausted`、1 个 `Cancelled`；合计消耗 1.27 亿输入 Token，但 `cost` 列全部为 `0.0`（费用回写未闭环）。
   - `pudding_memory.db` 中 `SubconsciousJobs` 1,756 条完成率 **99.8%**（仅 3 条死信），`DreamRuns` 48 次完成 46 次（95.8%）；但 `Memories` 和 `MemoryFacts` 两表均为 **0 行**（说明当前记忆体系已迁移至 `Books/Chapters/MemoryPreferences` 或相关表未写入），而 `telemetry_metric_events` 中 `subconscious_job.schedule_skip.summary` 在 8 天内高频触发 **2,090 次**。

---

## 6. 现有诊断与分析工具链自检

在本次评估中实测了仓库提供的分析工具与脚本，发现 **4 项影响日常巡检与数据准确性的工程问题**：

| 工具 / 资产 | 现象与实测结果 | 根因定位 |
|---|---|---|
| `Tools/Diagnostics/pudding_paths.py` 及所有引用脚本 | 运行 `query_metrics.py`、`inspect_schema.py`、`audit_task_board.py` 均直接报错 `usage: dev-up.py` 或尝试占用 80 端口 | 根 [dev-up.py](../../dev-up.py) 转发 shim 在模块顶层无条件调用 `runpy.run_path(..., run_name="__main__")`；而 [pudding_paths.py](../../Tools/Diagnostics/pudding_paths.py) `_load_dev_up_module()` 通过 `exec_module` 导入它，导致导入即执行 |
| 项目根 `.venv` | `.venv\Scripts\python.exe` 执行即报错 | 虚拟环境硬编码指向不存在的 `C:\Users\huany\...\Python312\python.exe`，与当前环境 `C:\Users\hyfree\...\pythoncore-3.14-64\python.exe` 不匹配 |
| [query_metrics.py](../../Tools/Diagnostics/query_metrics.py) | 未在 12.2 GB 现网库上直接裸跑 | ① `sqlite3.connect(db_path)` 未设 `mode=ro` 与 `PRAGMA query_only=ON`；② 全部查询未在 SQL `WHERE` 子句下推时间范围，而是全表扫描加载到 Python 再过滤 `_within_days`，在大库上极易造成内存飙升与 I/O 争用 |
| [inspect-house.ps1](../../Tools/Maintenance/inspect-house.ps1) | Windows PowerShell 5.1 下报 `ReflectionTypeLoadException`；切至 `pwsh` 正常运行 | 脚本头声明 `#Requires -Version 5.1`，但加载的 Core 伴生 `Microsoft.Data.Sqlite.dll` 为 `.NET 10`，.NET Framework 4.8 无法加载 |
| 遥测字段完整性 | `telemetry_metric_events` 中 `llm.chat_stream` 按模型聚合呈 `deepseek/?` | `dimensions_json` 缺少 `model_id` 字段，且首块耗时独立落在 `llm.stream.provider_first_chunk_wait` |

---

## 7. 优先级优化路线图与预期收益

### P0 — 立即止血（1～3 天内，直接修复高失败率、失管与高额浪费）

1. **治理 DeepSeek 上游传输失败与无退避重试**
   - **动作**：在 `DirectLlmClient` / `AgentExecutionService` 为 `transport.response_headers_reset`、`ResponseEnded`、SSL 建连失败增加**分层超时（缩短 `await_response_headers` 失败探测阈值，避免单次白等 80.5 s）**、**服务商级指数退避与短时熔断**，并排查本机代理/TLS 连接池复用（`PooledConnectionLifetime` / HTTP/1.1 vs HTTP/2 闲置连接重置）是否是 12-22 起大量 `ResponseEnded` 的主因。
   - **预期收益**：将回合失败率从 52%～63% 恢复至基线 <3%，消除每小时 20 次无意义重试空耗。
2. **修复 Skill 自动注入关键词匹配（阻断停用词污染）**
   - **动作**：为 Skill 关键词匹配增加**英文/中文停用词黑名单**、**最小词长/整词边界校验（`\b`）**与**单回合注入字节上限**，禁止 `"in"` / `"on"` / `"to"` / `"not"` / `"as"` / `"ID"` / `"OS"` 等单凭 2 字母子串命中即注入 10～23 KB 技能正文。
   - **预期收益**：削减 60%～80% 无效 Skill 注入（4 天可省 7～10 MB 上下文文本），降低历史膨胀与压缩触发频率。
3. **补齐用量日聚合 + 恢复 Guardian 监管 + 止噪 4 类启动/后台报错**
   - **动作**：① 调用一次 `GET /api/stats/tokens/series?yearMonth=2026-12` 补齐 12-12 至今的 `llm_usage_daily_aggregates`，消除成本历史丢失风险；② 执行 `Tools/Dev/redeploy-desktop.ps1 -Apply` 消除 Guardian `STALE_ADOPTION`；③ 禁用或补齐 `slack:edab9986...` 凭据、为未启动的 `127.0.0.1:1234`（Embedding）和 `127.0.0.1:5100`（MCP）增加**启动退避/断路器**（消除 1,686 条/周无效错误日志与连接风暴）；④ 修复 `RoslynCSharpIndexer` MSBuild 探测路径并清理卡在 `Registering` 的主仓索引状态。
4. **排查并修复 CLI 智能体私聊/派单 `UnauthorizedAccessException` 与子代理 85k 膨胀压缩死锁**
   - **动作**：优先推进看板已有缺陷卡 `e4bb7070`（CLI 派单/发信身份校验失败导致 96 条死信）与 `2470f7d5`（`workspace-task-agent` 10 轮即因压缩无候选失败）。

### P1 — 本周高收益效率优化（目标：缓存命中率 ≥99%、首响缩短 ≥50%、成本降 25%～35%）

1. **稳定 `L1-TOOL-DEFINITIONS` 前缀，冲击 99% 缓存命中率**
   - **动作**：对高频主力会话（如鲸鲸 `6a8`）固定核心工具集合或将按需发现的工具描述移至后置动态段/延迟绑定，减少会话中段 `tool_spec_changed` 触发次数（当前 351 次/周吞噬 **¥45.67**，占总成本 **29.0%**）。
   - **预期收益**：仅将 `tool_spec_changed` 减半即可每周节省约 **¥20～25**，推动整体缓存命中率从 **96.99%** 跃升至 **98.5%～99.1%**。
2. **`memory_recall` 异步化/缓存化/按需化，砍掉每回合 3.3 s 固定等待**
   - **动作**：`memory_recall` 当前占上下文组装耗时 **98.0%** 且缓存命中率仅 **2.06%**。建议：① 对短间隔连续工具回合或简短指令跳过 LLM 召回（改走本地 FTS/BM25 快速初筛 + 命中缓存）；② 为 `subconscious-recall` 固定静态系统提示前缀以提升缓存命中率；③ 为同步召回设置严格超时上限（如 3 s，避免 54 s 尾延迟拖死主回合）。
   - **预期收益**：主回合首响冷等待降低 **2.5～3.3 s（P95 降幅 >85%）**，并节省大部分 `subconscious-recall` 费用。
3. **收敛同步压缩耗时（23～55 分钟 → 分钟级）与 `compaction_replay` 成本**
   - **动作**：核查 7 次耗时 244 s～3,304 s 的压缩诊断日志，拆分超长单批压缩为增量滚动窗口，避免单次阻塞用户回合近 1 小时；同时检查 `compaction_replay`（323 次、命中率 9.01%、¥11.68）是否可复用热前缀摘要路径。
4. **收敛高膨胀工具输出与慢工具**
   - **动作**：为 `manage_tasks`（110 次超大）、`goal_read`（100% 超大）与 `deepseek_search`（100% 超大）增加默认紧凑投影/字段裁剪；排查 `query_session_logs` P50 高达 **36.6 s** 的索引/扫描根因；在系统提示中显式纠正模型误调 `read`（应为 `file_read`），并限制 `shell` 无界递归与无超时命令。
5. **在停机窗口回收 5.75 GB 数据库空闲页与清理历史积压**
   - **动作**：停机窗口执行 `pudding_platform.db` 与 `code_index.db` 的离线 `VACUUM`（可回收约 **6.27 GB**）；清理 17 条滞留最长 153 天的 `message_deliveries(queued)`、89 条历史 `execution_runs(lease_lost)`，并排查 `task_execution_bindings` 空行（85）与 `attempts.status=4`（103）持续增长的写入源头。

### P2 — 可观测性与工具链修复（1～2 周内）

1. **修复诊断脚本链**：
   - 给根 [dev-up.py](../../dev-up.py) 增加 `if __name__ == "__main__":` 守卫（或让 [pudding_paths.py](../../Tools/Diagnostics/pudding_paths.py) 直接读取 `Tools/Dev/dev-up.py` 而不执行入口）；
   - 改造 [query_metrics.py](../../Tools/Diagnostics/query_metrics.py)：强制 `mode=ro` + `PRAGMA query_only=ON`，并将 `--days` 下推至 SQL 索引范围条件（显式区分空格/`T` 时间格式）；
   - 重建 `.venv` 并更新 [inspect-house.ps1](../../Tools/Maintenance/inspect-house.ps1) 的 Shell 版本检查（明确要求 `pwsh` 7+ 或给出友好提示）。
2. **补齐遥测与账本闭环**：
   - 在 `telemetry_metric_events` 的 `llm.chat_stream` / `llm.chat` 事件中补齐 `model_id`；
   - 修复 `goal_runs.cost` 始终为 `0.0` 的回填链路；
   - 为 `task_scheduler_scan_runs` 排查并限制 819.5 s 异常长扫描，对无 `Ready` 任务的空工作区降低扫描开销。

---

## 8. 附录：关键证据索引

- 巡检基线：`pwsh -NoProfile -File Tools/Maintenance/inspect-house.ps1 -DataRoot D:\Data`（2026-12-23 15:33 BJT 实测输出）。
- 数据库只读核对：`D:\Data\databases\pudding_platform.db`（`llm_gateway_usage_events`、`TokenUsageEvents`、`context_layer_metric_events`、`telemetry_metric_events`、`chat_execution_commands`、`execution_runs`、`sub_agent_runs`、`workspace_tasks`、`task_execution_bindings`、`task_assignment_attempts`、`task_scheduler_scan_runs`、`goal_runs`、`message_deliveries`）、`D:\Data\databases\llm_usage.db`、`D:\Data\databases\pudding_memory.db`、`D:\Data\databases\code-index\code_index.db`。
- 遥测与日志核对：`D:\Data\telemetry\harness-2026-12-16.jsonl` ～ `harness-2026-12-23.jsonl`、`D:\Data\skill-usage\skill-usage-20261220.jsonl` ～ `20261223.jsonl`、`D:\Data\logs\system\pudding-202612*.log`、`D:\Data\logs\error\pudding-error-202612*.log`。
