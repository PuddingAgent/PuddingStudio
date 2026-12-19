---
title: PuddingAgent Harness 极简化优化方案（Frontier-First）
author: hyfree
date: 2026-12-18
last_reviewed: 2026-12-18
status: proposed
description: "基于 Microsoft Research FreeHand（The Bitter Lesson Comes to Agent Harnesses）研究结论，面向前沿强模型（不兼容弱模型、不引入双档位或临时 Hook 开关），对 PuddingAgent 运行时的策略层（A1）、执行层（A2）、记忆与上下文层（A3）提出直接收敛的极简化方案与基线对比评测体系。"
categories: [docs, features]
tags: [harness, runtime, freehand, prompt, tools, compaction, optimization]
related_docs:
  - Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md
  - Docs/18_superpowers/specs/2026-06-30-hook-system-v2-design.md
related_files:
  - Source/PuddingRuntime/Services/SystemPromptBuilder.cs
  - Source/PuddingRuntime/Services/Tools/ToolExposurePlanner.cs
  - Source/PuddingRuntime/Services/RuntimeExecutionConfigService.cs
  - Source/PuddingRuntime/Services/AgentLoop/ContextHandoffHook.cs
  - Source/PuddingRuntime/Services/AgentLoop/ToolGuidanceHook.cs
  - Source/PuddingRuntime/Tools/BuiltIns/Shell/HostShellTool.cs
  - Source/PuddingCore/Runtime/SubAgentInvocationContracts.cs
slug: features-puddingagent-harness-simplification-2026-12-18
draft: false
---

# PuddingAgent Harness 极简化优化方案（Frontier-First）

## 1. 背景与核心原则

Microsoft Research 发布的 [FreeHand](https://github.com/microsoft/FreeHand)（项目报告：[microsoft.github.io/FreeHand](https://microsoft.github.io/FreeHand/)，论文 *Freehand: The Bitter Lesson Comes to Agent Harnesses*, arXiv:2612.02442）验证了 Agent Harness 领域的“苦涩教训”：

- **预设即牢笼**：框架在模型看到任务之前预先做出的决定（冗长规则 Prompt、重型工具套件、固定超时、高频 Runtime Reminders、固定阈值自动压缩），对弱模型是“拐杖”，对前沿强模型则是限制发挥的“牢笼”。
- **三原语极简范式**：给前沿模型一个 Shell、可自主管理的上下文记忆、以及每轮客观资源计量（Meter），将策略与执行决策交还给模型；在 5 个基准领域、3 大前沿模型家族的全部 11 组测试中，实现平均分 **+5.1**、成本 **-45%～-49%**、且速度显著领先（竞品慢 17%～62%）。

### PuddingAgent 的定位与边界

1. **明确面向前沿强模型，模型能力下限为 DeepSeek V4.1 Flash**：
   - 项目最低档位模型即为 **DeepSeek V4.1 Flash**，无需考虑小模型、量化模型或其他孱弱模型。
   - 不保留 `Standard / Frontier` 双套 `HarnessProfile`，不为弱模型维护保姆式提示词、常规命令纠偏规则或保守压缩档位，契合仓库 `AGENTS.md` “不为兼容性牺牲性能与可维护性”的架构原则。
   - 不引入用于 A/B 实验的临时 Hook 开关，所有改动直接以单一、清晰的极简 Harness 收敛落地。
2. **不可退让的产品安全与基础设施底线**：
   - **安全与权限边界由 Harness 强制持有**：`AgentFirewall`、`ToolApprovalCommandFirewall`、`PuddingSecretReferences` 凭据隔离不可下放给模型（FreeHand 依赖 Docker/VM 隔离，而 Pudding 运行在用户 Windows 宿主机）。
   - **专用产品能力保留薄封装**：Browser Automation（`PageVersion` 绑定）、Desktop Guardian 运维（`bootstrap_reboot`）、渠道/语音交互与桌面控制保留精简正交接口。
   - **跨会话长期记忆保留但按需加载**：`PuddingMemoryEngine` 的 Library/Book/Chapter 与潜意识管道负责跨会话沉淀，不与单会话工作记忆混淆。

---

## 2. PuddingAgent 现状代码诊断

对 `PuddingRuntime` 与 `PuddingCore` 关键路径逐轴审计结果如下：

| 维度 | 现状实现位置 | 核心问题（静态税与预设牢笼） | 已有可复用基础 |
|---|---|---|---|
| **A1 策略与提醒** | `SystemPromptBuilder.cs`、`ContextHandoffHook.cs`、`ToolGuidanceHook.cs` | 1) 无条件注入飞书语音协议（~34 行）、音频输入协议（~11 行）、生图/飞书发图协议（~23 行）、子代理硬编码委托协议及长段 `MemoryGuidance` / 终端流程处方，在纯 Web/Desktop 编码会话中形成显著静态 Token 税；<br>2) `ContextHandoffHook` 在上下文达 50% 时注入 4 行劝告文本；<br>3) `ToolGuidanceHook` 每次工具结果都运行 `GuidanceEngine` 追加最多 3 条面向弱模型的纠偏建议。 | `IAgentLoopHook` 已定位为建议层；`ContextUsageSnapshotStore`、`ExecutionUsageBudgetTracker`、`AgentTurnTimingCollector` 已具备完整实时遥测。 |
| **A2 工具与执行** | `ToolExposurePlanner.cs`、`RuntimeExecutionConfigService.cs`、`HostShellTool.cs` | 1) 主 Agent 冷启动仅暴露 `search_tools`（及混合模式 `run_code`），连 `shell`/`file_read` 都需要额外 1 轮 LLM 发现往返；<br>2) 发现后按 `ExpandCapabilityBundles` 扩展并只增不减至默认 `24 工具 / 20 KiB`（运行时可配更高）；<br>3) 非主 Agent 的 `CoreToolIds` 默认强绑 15 个管理/插件/诊断类工具（`plugin_*`、`goal_*`、`agent_diagnostics` 等）。 | `HostShellTool` 已支持模型自传 `timeout_seconds`（1–600s）；`ToolExposurePlanner` 与 `PtcTurn`/`PtcHybridHost` 已落地按需曝光与编程式调用底座。 |
| **A3 记忆与压缩** | `SubAgentInvocationContracts.cs`、`ContextCompactionService.cs`、`PuddingMemoryEngine` | `ContextMaintenanceOptions` 默认在 `PrepareRatio=0.75`、`CommitRatio=0.80`、`BlockingRatio=0.85` 触发框架接管的黑盒自动摘要压缩；模型缺少主动按段裁剪历史探索输出的原语。 | `PuddingMemoryEngine` 已有 `ContextSegmentLedger`（分段账本）；`ToolResultContextPolicy` 已有 8 KiB 截断与原文落盘机制。 |

---

## 3. 最终优化方案（分阶段直接收敛）

### 阶段一（P0）：静态前缀极简化 + 客观 Meter 替换劝告式提醒

**目标**：彻底清理无条件静态 Prompt 税，移除面向弱模型的保姆式 Runtime Reminders，改用每轮客观 Meter 状态反馈。

1. **`SystemPromptBuilder.cs` 条件注入与去处方化**
   - **渠道与多模态协议严格按需注入**：
     - `AppendVoiceOutputProtocol`：仅当当前会话渠道为 `feishu` 或可用工具包含 `send_voice` 时注入。
     - `AppendAudioInputProtocol`：仅当本轮输入包含 `[Attached audio notice]` 或启用 `asr` 能力时注入。
     - `AppendImageOutputProtocol`：仅当可用工具包含 `generate_image` / `send_image` 或存在图片附件时注入。
   - **子代理委托协议按需注入**：仅当处于子代理上下文或具备 `spawn_sub_agent` 能力时注入。
   - **环境说明书化**：移除强约束性的操作流程处方（如“长命令必须用 `terminal_start`、短命令只能用 `shell`”以及冗长的 `MemoryGuidance` 逐步指令），压缩为简短的“身份 + 关键路径 + 必要安全/能力边界说明”。

2. **客观 Meter 替换劝告式提醒 Hook**
   - 新增轻量 `RuntimeMeterHook`（实现 `IAgentLoopHook.OnToolResultTransformingAsync`），复用 `ContextUsageSnapshotStore`、`ExecutionUsageBudgetTracker` 与 `AgentTurnTimingCollector`，在工具结果末尾附加单行客观指标：
     `[meter] ctx=34.2% (68k/200k) cache=82% cost=$0.14 elapsed=42s`
   - **直接移除** `ContextHandoffHook` 在 50% 水位时的文本劝告（保留 `context_handoff` 工具本身，由模型结合 `[meter]` 自主决定是否调用）。
   - **收敛 `ToolGuidanceHook`**：下线面向弱模型的常规命令/方言保姆式提示规则，仅保留**连续重复失败 / 死循环止损**硬信号（或直接由现有 `FailedToolCallTracker` / `RepeatedActionGuard` 承担止损职责，避免常规工具输出被追加噪音文本）。

---

### 阶段二（P1）：单一极简工具曝光与执行自由度

**目标**：消除首轮工具发现空转，收紧全局工具定义膨胀，将命令执行与超时决策权彻底交给模型。

1. **主 Agent 冷启动直给最小高杠杆原语**
   - 在 `ToolExposurePlanner.cs` 中，主 Agent 冷启动直接下发最小执行集：`shell` + `search_tools` + `run_code`（若本轮启用 PTC 混合模式），消灭首轮为了找 `shell` 而空转 1 轮 LLM 的延迟与 Token 损耗。
2. **收紧全局工具曝光预算与子代理核心集**
   - 将 `ToolExposureOptions` 默认值统一收紧：`DefaultMaxVisibleTools` 从 `24` 降至 `12`，`DefaultMaxVisibleToolBytes` 从 `20 KiB` 降至 `12 KiB`；收窄 `ExpandCapabilityBundles`，避免发现一个工具就顺带拉起整组低频工具。
   - 精简非主 Agent 的 `CoreToolIds`：移除默认强绑的 `plugin_*`、`goal_*`、`agent_diagnostics`、`list_llm_providers` 等管理面工具，执行型子代理默认只拿最小执行原语，其余按需发现。
3. **放宽 Shell 自控超时上限**
   - 保留 `HostShellTool` 的模型自传 `timeout_seconds` 参数，将单次命令允许上界从 `600s` 放宽至 `1800s`（仍受 `AgentFirewall` 与 Turn 硬超时兜底），让模型按构建/测试/脚本实际耗时自主设定超时。

---

### 阶段三（P2）：上下文自管理主通道 + 自动压缩退居兜底

**目标**：将工作记忆管理（A3）交还给模型，彻底结束 75%/80% 黑盒摘要打断工作流的问题。

1. **基于 `ContextSegmentLedger` 开放上下文自裁剪原语**
   - 复用 `PuddingMemoryEngine` 已有的 `ContextSegmentLedger`（分段账本）与 `ToolResultContextPolicy`（超限原文落盘）。
   - 扩展 `context_handoff` 或新增极简 `context_prune` 工具：允许模型查看当前可折叠的 Segment 列表（ID + Token 占比 + 简短标签），并按 Segment ID 自主折叠/丢弃已完成的探索日志或过期输出，同时可选写入一条结论检查点。
   - **保护不变量**：禁止裁剪系统前缀、当前用户轮次围栏（`[CURRENT USER TURN ...]`）与未完成的工具调用链，原始落盘文件与审计记录保持完整。
2. **自动压缩退居防爆窗最后兜底**
   - 直接将 `ContextMaintenanceOptions` 的默认阈值后移至 `PrepareRatio = 0.88`、`CommitRatio = 0.92`、`BlockingRatio = 0.95`。
   - 正常长任务由模型看 `[meter]` 自主裁剪；仅当模型未主动清理且逼近上下文硬上限时，才由 `ContextCompactionService` 兜底压缩。

---

## 4. 免 Hook 开关的对比评测方案

不往运行时添加任何临时 Hook 开关或实验分支，直接通过 **Git 提交基线隔离 + 既有遥测账本** 完成前后对比评测。

### 4.1 评测方式与环境隔离
- **Baseline（对照组）**：优化前基线 commit 构建产物（输出至 `temp/build/eval-baseline`）。
- **Candidate（实验组）**：P0、P1、P2 各自对应 commit 的构建产物（`temp/build/eval-p0` / `eval-p1` / `eval-p2`）。
- **严格同条件**：使用独立隔离的 `DataRoot` 与测试工作区副本（不触碰 `D:\data`），使用同一模型配置（以 **DeepSeek V4.1 Flash** 作为评测能力下限，并覆盖旗舰模型）、初始代码快照与初始记忆库串行执行。

### 4.2 基准任务集（8–12 个真实高频任务）
每类 2–3 题：
1. **单仓定向 Bug 修复**：定位并修复带单元测试的缺陷（检验首轮延迟与静态前缀瘦身收益）。
2. **跨模块重构与构建验证**：涉及 3–5 个文件改动 + `dotnet build` / `dotnet test`（检验 Shell 超时、工具曝光收紧与 Meter 节流效果）。
3. **长链路诊断与日志分析**：从代码与运行日志定位根因并输出证据（检验 `ContextSegmentLedger` 自主裁剪与防细节丢失效果）。
4. **多步综合任务**：含工具按需发现、文件读写与桌面/外部能力协作（验证精简工具集下按需发现的完整性）。

### 4.3 量化指标与采集来源（直接复用现有遥测）

| 指标维度 | 具体指标 | 现有采集来源 | 预期目标 |
|---|---|---|---|
| **任务质量** | 一次通过率（Pass@1）、验证命令退出码、验收得分 | 测试脚本与 `CompletionPolicy` 终态 | 持平或提升 |
| **静态与总成本** | 首轮 Input Tokens、总 Input/Output Tokens、Prompt Cache 命中率、总费用 | `ExecutionUsageBudgetTracker`、`ContextUsageSnapshotStore` | 静态前缀大幅下降；总成本下降 ≥ 15%～30% |
| **执行速度** | 总 LLM 轮次、端到端耗时、首轮 `search_tools` 空转次数 | `AgentTurnTimingCollector`、`ExecutionJournal`、`StreamPipelineDiagnosticsAccumulator` | 轮次减少、端到端耗时显著下降 |
| **压缩与噪音** | 黑盒自动压缩触发次数、重复失败/无效调用次数 | `ContextCompactionService` 诊断日志、`FailedToolCallTracker` | 黑盒压缩大幅减少，无噪音提醒注入 |

---

## 5. 实施顺序、验收门禁与回滚

1. **分阶段独立提交与验证**：按 P0 → 评测 → P1 → 评测 → P2 → 评测顺序推进；每阶段独立产出评测报告至 `Docs/14_reports/`，并同步记录修改日志至 `Docs/00_changelog/`。
2. **编译与测试门禁**：
   - `dotnet build PuddingRuntime --no-restore` 通过；
   - 补齐 `SystemPromptBuilder` 条件注入、`RuntimeMeterHook`、`ToolExposurePlanner` 冷启动与预算收紧、`ContextSegmentLedger` 裁剪保护不变量的单元测试；
   - 严守单向依赖与 `AgentFirewall` 安全边界测试全绿。
3. **回滚策略**：每阶段原子提交，若某阶段对比评测未达预期，直接按 Git commit 回退，不保留冗余兼容分支。

---

## 6. 裁定记录（2026-12-18）

用户裁定：**只做 `RuntimeMeterHook`（P0 的工具结果末尾 `[meter]` 状态栏，卡 `036abb5f`）**；本方案其余条目（P0 的条件注入去处方化、移除 50% 劝告、收敛 ToolGuidanceHook；P1 的冷启动直给 shell、工具预算收紧、CoreToolIds 精简、shell 600→1800；P2 的 context_prune 与压缩阈值后移；以及 8–12 题对比评测体系）**一律不采纳**——除非能用已积累的数据/日志/轨迹证明是需要的。

2026-12-18 23:1x 实测遥测（`D:\Data\telemetry\harness-*.jsonl`，3 天 / 355 turns / 16 sessions / 3017 rounds，全为 deepseek-flash）：

| 指标 | 实测 | 对方案各条目的含义 |
|---|---:|---|
| compactionMs 非空 | 3 / 355 turns | P2「自动压缩阈值后移」无证据（3 天内仅 3 次压缩） |
| 首轮 promptTokens 中位 / 最大 | 214k / 740k | 静态前缀绝对量大，但含历史恢复，需拆分才能证明 P0 去协议收益 |
| 首轮 cacheHit 中位 / 后续中位 | 0.90 / 0.997 | 前缀缓存命中已高，P0「静态前缀税」的边际收益存疑 |
| prefixChanged 轮次占比 | 5.6% | 前缀基本稳定 |
| changes 词频 | cost_feedback 3017、toolExposure 157、hook_injection 28、compaction 2 | P1「工具曝光/发现致前缀失效」仅约 5% 轮次，证据弱 |
| hookCount 累计 | 3045（约 1/轮） | 需看具体 hook 才有噪音结论 |
| contextStagesMs 累计 top | memory_recall 930s（最大），pinned_memory 3.4s，static 2.7s | 耗时大头是 memory_recall，不是 static 提示词 |

