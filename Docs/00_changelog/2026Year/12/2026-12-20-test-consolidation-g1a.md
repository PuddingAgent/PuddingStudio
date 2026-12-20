---
title: G1 第一批领域与治理测试双轨合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "领域、基础库和跨平台工具的 MSTest 单元测试按组件隔离依赖检查。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.Components.Tests/Pudding.Components.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g1a-2026-12-20
draft: false
---

# G1 第一批领域与治理测试双轨合并

任务 `4bf011783ecb41529321d4cb6826bef7`。保留全部原工程和旧友元。按 [Phase 0 基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json) 及旧 TRX 核对测试类、含参数的用例名、出现次数与结果，按源工程映射边界类改名。

30 个领域工程进入 MSTest.Sdk 4.0.1 和 VSTest 套件。三轮整组和逐组件筛选均为 814 条通过。部分私有测试桩改用含组件或用途的名字，避免类型名筛选误命中其他工程的联网用例。会话读模型的原友元白名单同步精确增加新套件。HubShim 脚本通过独立目录复制。并行保存测试在整组并发下两次遇到 Windows 文件替换拒绝访问，现只隔离该方法，保留同一作用域内 12 个任务并发写入及全部断言。另做 10 轮交接组件复跑，均通过。

复核命令为 `dotnet test Tests/Pudding.Components.Tests --filter "TestCategory!=Live" --logger trx`。

| 原工程 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 总数 |
|---|---:|---:|---:|
| PuddingAgentConfigurationTests | 13 / 0 / 0 | 13 / 0 / 0 | 13 |
| PuddingAgentDelegationTests | 5 / 0 / 0 | 5 / 0 / 0 | 5 |
| PuddingAgentHubTests | 13 / 0 / 0 | 13 / 0 / 0 | 13 |
| PuddingAgentRuntimeBridgeTests | 10 / 0 / 0 | 10 / 0 / 0 | 10 |
| PuddingAgentsTests | 24 / 0 / 0 | 24 / 0 / 0 | 24 |
| PuddingAgentWorkTests | 6 / 0 / 0 | 6 / 0 / 0 | 6 |
| PuddingAuthorizationTests | 15 / 0 / 0 | 15 / 0 / 0 | 15 |
| PuddingCapabilityCatalogTests | 10 / 0 / 0 | 10 / 0 / 0 | 10 |
| PuddingContextTests | 10 / 0 / 0 | 10 / 0 / 0 | 10 |
| PuddingContextHandoffTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| PuddingContextPolicyTests | 59 / 0 / 0 | 59 / 0 / 0 | 59 |
| PuddingConversationReadModelTests | 193 / 0 / 0 | 193 / 0 / 0 | 193 |
| PuddingEventingTests | 25 / 0 / 0 | 25 / 0 / 0 | 25 |
| PuddingExecutionResourcesTests | 35 / 0 / 0 | 35 / 0 / 0 | 35 |
| PuddingGoalPolicyTests | 22 / 0 / 0 | 22 / 0 / 0 | 22 |
| PuddingHubShimTests | 18 / 0 / 0 | 18 / 0 / 0 | 18 |
| PuddingInvocationPipelineTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| PuddingMcpTests | 10 / 0 / 0 | 10 / 0 / 0 | 10 |
| PuddingModelEvaluationTests | 4 / 0 / 0 | 4 / 0 / 0 | 4 |
| PuddingModelsTests | 33 / 0 / 0 | 33 / 0 / 0 | 33 |
| PuddingOperatorAccessTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| PuddingPipelineDslTests | 74 / 0 / 0 | 74 / 0 / 0 | 74 |
| PuddingPipelinePolicyTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| PuddingPipelineRoutingTests | 18 / 0 / 0 | 18 / 0 / 0 | 18 |
| PuddingReviewsTests | 23 / 0 / 0 | 23 / 0 / 0 | 23 |
| PuddingSchedulingTests | 55 / 0 / 0 | 55 / 0 / 0 | 55 |
| PuddingToolGuidanceTests | 80 / 0 / 0 | 80 / 0 / 0 | 80 |
| PuddingToolsTests | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| PuddingWorkspaceTests | 12 / 0 / 0 | 12 / 0 / 0 | 12 |
| PuddingWorkspaceIsolationTests | 4 / 0 / 0 | 4 / 0 / 0 | 4 |
