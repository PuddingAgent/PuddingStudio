---
title: 2026-12-16 PTC 短答与单次 Worker 预热
author: hyfree
date: 2026-12-16
last_reviewed: 2026-12-16
status: archived
description: "PTC 成功返回完整结果后接受非空短答，首个程序使用本轮已完成启动自检的隔离进程。"
categories: [docs, changelog]
tags: [ptc, deepseek, runtime]
related_docs: [Docs/14_reports/2026-12-16-PTC真实DeepSeek只读对照.md, Docs/12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md]
related_files: [Source/Pudding.Ptc/PtcRunner.cs, Source/Pudding.Ptc/Worker/worker.cjs, Source/Pudding.PtcTests/PtcProcessTests.cs, Source/PuddingRuntime/Services/AgentExecution/PtcTurn.cs, Source/PuddingRuntime/Tools/Platform/PtcReadOnlyBridge.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs, Source/PuddingRuntimeTests/Services/PtcLoopTests.cs]
slug: changelog-2026-12-16-ptc-concise-answers-worker
draft: false
---

# 2026-12-16 PTC 短答与单次 Worker 预热

PTC 成功返回完整结果后接受非空短答，首个程序使用本轮已完成启动自检的隔离进程。

## 改动

- [PtcRunner](../../../../Source/Pudding.Ptc/PtcRunner.cs) 增加一次性预备进程。等待期间占用程序槽，执行或释放后归还。预算仍按实际执行扣减。启动时由 [Worker](../../../../Source/Pudding.Ptc/Worker/worker.cjs) 验证 TypeScript 和临时隔离上下文，实际程序使用新上下文。
- [PtcTurn](../../../../Source/PuddingRuntime/Services/AgentExecution/PtcTurn.cs) 和[只读桥](../../../../Source/PuddingRuntime/Tools/Platform/PtcReadOnlyBridge.cs) 将自检进程交给首个根调用，直接回答、拒绝或取消时释放。后续程序各自冷启动。首个程序的结束审计增加 `workerReadyMs`。
- [流式循环](../../../../Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs) 仅在 PTC 成功、有显式输出且未截断时豁免非空短答的长度重试。保留空回复及其他模式的保护。

## 验证与未完成项

先独立构建并运行 Windows 组件测试，48 项通过。接入后运行 PtcLoopTests 与 PtcReadOnlyBridgeTests，43 项通过。包含二次消费拒绝、占满与释放、取消、预算不足、双循环短答、空白与缺少输出。真实模型和耗时对照待完成搜索接入后一并验证。

关联[前次实测](../../../14_reports/2026-12-16-PTC真实DeepSeek只读对照.md)与[设计方案](../../../12_features/PuddingAgent-PTC编程式工具调用设计方案-2026-12-16.md)。

更正（2026-12-16）：首次仓库门禁发现默认测试输出目录保留旧版启动脚本，11 项桥接测试均被完整性校验拦下。[桥接测试](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Tools/PtcReadOnlyBridgeTests.cs) 改用生产的按组件版本选包逻辑，保留哈希验证。独立复测 43 项通过。
