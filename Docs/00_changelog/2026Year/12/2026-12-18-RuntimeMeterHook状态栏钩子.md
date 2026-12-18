---
title: RuntimeMeterHook 运行时客观状态栏钩子
author: hyfree
date: 2026-12-18
last_reviewed: 2026-12-18
status: archived
description: "新增 RuntimeMeterHook，复用现有遥测源在非控制面工具结果末尾附加客观状态栏 [meter]，JSON 安全、缺字段省略、异常静默、默认全量启用。"
categories: [docs, changelog]
tags: [harness, agent-loop, telemetry, hooks]
related_docs: []
related_files: [Source/PuddingRuntime/Services/AgentLoop/RuntimeMeterHook.cs, Source/PuddingRuntime/Services/AgentLoop/IAgentLoopHook.cs, Source/PuddingRuntime/Services/AgentLoop/code_map.md, Source/PuddingRuntime/Services/AgentExecution/ExecutionUsageBudgetTracker.cs, Source/PuddingRuntime/Services/AgentExecution/AgentTurnTimingCollector.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs, Source/PuddingRuntime/DependencyInjection.cs, Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs, Source/PuddingRuntimeTests/Services/AgentLoop/RuntimeMeterHookTests.cs, Source/PuddingRuntimeTests/Services/RuntimeServiceExtensionsTests.cs, Source/PuddingRuntimeTests/Tools/Presentation/ToolCallPresentationEmissionTests.cs, Tests/PuddingHost.Tests/Hosting/PuddingApplicationHostCompositionTests.cs]
slug: changelog-runtime-meter-hook-2026-12-18
draft: false
---

# RuntimeMeterHook 运行时客观状态栏钩子

协作卡 `036abb5f0306422491f8768bb941f0e5`（Harness 极简化 P0 第一刀），基线 `dda320d`。

## 变更摘要

- 新增 `Source/PuddingRuntime/Services/AgentLoop/RuntimeMeterHook.cs`（实现 `IAgentLoopHook.OnToolResultTransformingAsync`），复用既有遥测源在每次非控制面工具结果末尾附加一行客观状态栏：`[meter] ctx=34.2% (68k/200k) cache=82% cost=$0.14 elapsed=42s`。
  - 复用 `ContextUsageSnapshotStore.TryGet(sessionId, out usage)` + `AgentLoopContext.EffectiveInputLimit` 输出 `ctx`；
  - 复用 `ExecutionUsageBudgetTracker`（经 `AgentLoopContext.UsageBudget` 注入，补齐 `PricingKnown`/`HasCacheObservation`/`HasCostObservation` 只读观测属性）输出 `cache` 与 `cost`；
  - 复用 `AgentTurnTimingCollector`（`AgentLoopContext.Timings`，增加可选 `TimeProvider?` 构造参数便于无等待单测）输出 `elapsed`；
  - 任一字段缺数据直接省略不填假值（例如未报缓存命中率不伪造 `cache=0%`，未配置单价不伪造 `cost=$0.00`）；全部字段缺失时原样返回；
  - 排除目录/交接/协议/PID 控制面工具（`search_tools`、`agent_skill`、`skill_hub`、`context_handoff`、`compact_session`、`terminal_execute`/`terminal_cancel`/`terminal_input`、`goal_*`、`plugin_*`、`request_tool_approval`、`list_tool_approvals`、`classifier_status`、`task_goal_start`、`bootstrap_reboot`、`subconscious_trigger`、`sleep`）；
  - JSON 对象输出以 `_meter` 字段写入并保持合法 JSON，JSON 数组与超大 JSON（>64 KiB）不改写，纯文本末尾换行追加；仅修改 `SkillResult.Output`，异常全链路静默返回原结果。
- 未改动 `HarnessTelemetryHook.cs`，未引入 Frontier/Standard 档位或额外配置开关；在 `Source/PuddingRuntime/DependencyInjection.cs` 与 `Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs` 默认注册 `RuntimeMeterHook`。
- 更新 `Source/PuddingRuntime/Services/AgentLoop/code_map.md`。

## 验证

- `RuntimeMeterHookTests`（22/22）：覆盖全字段精确格式、JSON 对象/数组/括号前缀纯文本、缺字段省略与真零值区分、15 类控制面工具不注入、时钟抛错/已释放账本/取消令牌/空参异常静默、失败工具保留状态位与超大 JSON 跳过。
- `AgentLoop` 命名空间全部测试（186/186）、合并定向回归（`AgentLoop` + `ToolCallPresentationEmissionTests`（含新增 Buffered/Streaming 真实主循环端到端遥测接线 2 项）+ `RuntimeServiceExtensionsTests` + `ExecutionUsageBudgetTrackerTests` + `HarnessTelemetryTests`，共 237/237）、`PuddingHost.Tests` 组合根测试（2/2）全部通过，合计 239/239，0 失败、0 跳过。
- 变异取红：
  1. 移除 `IsControlPlaneTool(toolName)` 控制面排除守卫：编译通过，`RuntimeMeterHookTests` 15 失败 / 7 通过（`ControlPlaneTools_AreNotInjected` 全红）。
  2. 移除 `TryFormatCost` 中的 `!tracker.HasCostObservation` 守卫：编译通过，`RuntimeMeterHookTests` 1 失败 / 21 通过（`MissingFields_AreOmittedWithoutFabricatingZeroes` 捕获伪造的 `cost=$0.00`）。
  恢复两处变异后复跑全部用例绿灯通过。

未修改主树，未部署或重启服务。
