---
title: E1 Pudding.CodeIntelligence.Tests 测试合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "代码智能与检索探针单独运行，隔离 Roslyn 和 MSBuild 注册。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.CodeIntelligence.Tests/Pudding.CodeIntelligence.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-e1-2026-12-20
draft: false
---

# E1 Pudding.CodeIntelligence.Tests 测试合并

Phase 3 保留旧工程与旧友元，新增 `Tests/Pudding.CodeIntelligence.Tests`。代码智能与检索探针单独运行，隔离 Roslyn 和 MSBuild 注册。

以 `a57043f` 的原工程为合并前对照，另列 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)。离线范围 `TestCategory!=Live`。逐组件筛选与三轮整组 TRX 逐条核对测试类、含参数的用例名、次数及结果，边界测试按新旧类名映射。

| 原工程 | 冻结总数 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 实跑总数 |
|---|---:|---:|---:|---:|
| PuddingCodeIntelligenceTests | 154 | 154 / 0 / 0 | 154 / 0 / 0 | 154 |
| PuddingRetrievalEvalProbeTests | 7 | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| 合计 | 161 | 161 / 0 / 0 | 161 / 0 / 0 | 161 |

生产闭包检查与测试工程显式引用检查继续生效。此工作树已有提取脚本的 TypeScript 依赖，fb6ab89 的三条提取失败在当前旧工程和合并工程均通过。
