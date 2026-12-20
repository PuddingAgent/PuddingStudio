---
title: G1 第二批基础库与 Harness 测试双轨合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "领域、基础库和跨平台工具的 MSTest 单元测试按组件隔离依赖检查。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.Components.Tests/Pudding.Components.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g1b-2026-12-20
draft: false
---

# G1 第二批基础库与 Harness 测试双轨合并

任务 `4bf011783ecb41529321d4cb6826bef7`。保留全部原工程和旧友元。按 [Phase 0 基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json) 及旧 TRX 核对测试类、含参数的用例名、出现次数与结果，按源工程映射边界类改名。

加入 11 个基础库与 Harness 工程，新增离线用例 435 条。累计三轮均为 1,249 条，1,240 通过、9 跳过、0 失败。9 条均来自原分词工程。保留内嵌资源名，隔离 CLI 与分词夹具，复用共享 Unicode 样本。实时代理原测试的友元白名单同步精确增加新套件。

复核命令为 `dotnet test Tests/Pudding.Components.Tests --filter "TestCategory!=Live" --logger trx`。

| 原工程 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 总数 |
|---|---:|---:|---:|
| PuddingCliQuotaTests | 24 / 0 / 0 | 24 / 0 / 0 | 24 |
| PuddingCliRuntimeTests | 49 / 0 / 0 | 49 / 0 / 0 | 49 |
| PuddingCrypto.Tests | 42 / 0 / 0 | 42 / 0 / 0 | 42 |
| PuddingDiagnosticsTests | 33 / 0 / 0 | 33 / 0 / 0 | 33 |
| PuddingHarnessAuditTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| PuddingLlmUsageTests | 33 / 0 / 0 | 33 / 0 / 0 | 33 |
| PuddingLlmUsageStorageTests | 12 / 0 / 0 | 12 / 0 / 0 | 12 |
| PuddingRealtimeAgentTests | 76 / 0 / 0 | 76 / 0 / 0 | 76 |
| PuddingSecretReferencesTests | 15 / 0 / 0 | 15 / 0 / 0 | 15 |
| PuddingTokenizationTests | 24 / 9 / 0 | 24 / 9 / 0 | 33 |
| HarnessAgent.Core.Tests | 109 / 0 / 0 | 109 / 0 / 0 | 109 |
