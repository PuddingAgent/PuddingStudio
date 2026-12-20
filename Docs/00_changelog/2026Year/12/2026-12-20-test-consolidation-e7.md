---
title: E7 Pudding.AgentWebApi.IntegrationTests 测试合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "Web API 与 Agent 宿主集成测试共用串行测试进程。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.AgentWebApi.IntegrationTests/Pudding.AgentWebApi.IntegrationTests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-e7-2026-12-20
draft: false
---

# E7 Pudding.AgentWebApi.IntegrationTests 测试合并

Phase 3 保留旧工程与旧友元，新增 `Tests/Pudding.AgentWebApi.IntegrationTests`。Web API 与 Agent 宿主集成测试共用串行测试进程。

以 `a57043f` 的原工程为合并前对照，另列 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)。离线范围 `TestCategory!=Live`。逐组件筛选与三轮整组 TRX 逐条核对测试类、含参数的用例名、次数及结果，边界测试按新旧类名映射。

| 原工程 | 冻结总数 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 实跑总数 |
|---|---:|---:|---:|---:|
| PuddingWebApiTests | 264 | 269 / 0 / 0 | 269 / 0 / 0 | 269 |
| PuddingAgent.IntegrationTests | 43 | 43 / 0 / 0 | 43 / 0 / 0 | 43 |
| 合计 | 307 | 312 / 0 / 0 | 312 / 0 / 0 | 312 |

保持宿主测试独立，合并工程与单组件筛选使用隔离输出。主线 WebApi 测试新增 5 条，fb6ab89 的标题压缩失败在当前新旧工程均未出现。
