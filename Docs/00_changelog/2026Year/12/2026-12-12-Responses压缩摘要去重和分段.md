---
title: 2026-12-12 Responses 压缩摘要去重和分段
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "按 Responses 实际编码计算摘要分段，并省去原生续传项中已有的完整回复副本。"
categories: [docs, changelog]
tags: [responses, context, compaction]
related_docs: [Docs/14_reports/2026-12-12-DeepSeek冷启动和压缩后上下文实测.md, Docs/07_architecture/前缀缓存友好的会话压缩.md]
related_files: [Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Compaction.cs, Source/PuddingRuntime/Services/BoundedCompactionSummary.cs, Source/PuddingRuntimeTests/Services/BoundedCompactionSummaryTests.cs]
slug: changelog-2026-12-12-responses-summary-dedup
draft: false
---

# 2026-12-12 Responses 压缩摘要去重和分段

## 变更

- [压缩调用](../../../../Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Compaction.cs) 传入摘要模型所用协议。[分段生成](../../../../Source/PuddingRuntime/Services/BoundedCompactionSummary.cs) 对 Responses 请求按实际外层 JSON 编码计算字节数，覆盖首次分段、重试与归并。仍执行每段 128 KiB 限制。
- 仅当助手原生续传项中含有逐字相同的完整回复时，才在摘要材料中省去外层正文副本。原始历史与原生项保持不变。[回归测试](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingRuntime/Services/BoundedCompactionSummaryTests.cs) 覆盖修改后的可见正文、无效原生项、其他协议及中文跨段还原。

## 验证与范围

- PuddingRuntimeTests 预算校正阶段扩展测试 170 项通过。本次摘要优化后定向测试 49 项通过，覆盖分段、续传、流式和普通长历史、增长与持久化。两组有交集。
- [DeepSeek 实测报告](../../../14_reports/2026-12-12-DeepSeek冷启动和压缩后上下文实测.md) 记录了两次独立的真实模型调用实验。相同 336 条合成消息，按[前缀缓存友好的会话压缩](../../../07_architecture/前缀缓存友好的会话压缩.md)策略覆盖前 110 条。摘要调用从 26 次减到 10 次，输入从 324,690 降到 240,297 tokens。下一用户回合实际占用 435,725，按输入预算剩余 499,251 tokens，仍可回答最早的编号。
- 使用隔离构建和合成对话，未部署到日常实例，未做 Desktop 生命周期验收。
- 预算计量提交的仓库检查中，定向执行 737 项，均通过。另有 7 项插件测试受环境限制未执行。宿主无匹配项后回退全量运行，460 项通过，登录配置用例 `BootstrappedSecurityJson_IsTheJwtConfigurationSource` 为[已登记基线](../../../../TestScripts/staged-test-baseline.json)失败，未修改该模块。
