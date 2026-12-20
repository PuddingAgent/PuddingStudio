---
title: E8 Pudding.PluginsAndApi.IntegrationTests 测试合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "插件宿主、Worker 与 HTTP API 共用串行集成测试及头像配置。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.PluginsAndApi.IntegrationTests/Pudding.PluginsAndApi.IntegrationTests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-e8-2026-12-20
draft: false
---

# E8 Pudding.PluginsAndApi.IntegrationTests 测试合并

Phase 3 保留旧工程与旧友元，新增 `Tests/Pudding.PluginsAndApi.IntegrationTests`。插件宿主、Worker 与 HTTP API 共用串行集成测试及头像配置。

以 `a57043f` 的原工程为合并前对照，另列 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)。离线范围 `TestCategory!=Live`。逐组件筛选与三轮整组 TRX 逐条核对测试类、含参数的用例名、次数及结果，边界测试按新旧类名映射。

| 原工程 | 冻结总数 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 实跑总数 |
|---|---:|---:|---:|---:|
| PuddingToolPlugins.HostTests | 18 | 17 / 0 / 1 | 17 / 0 / 1 | 18 |
| PuddingToolPlugins.IntegrationTests | 14 | 13 / 0 / 1 | 13 / 0 / 1 | 14 |
| PuddingAgentConfiguration.IntegrationTests | 16 | 16 / 0 / 0 | 16 / 0 / 0 | 16 |
| PuddingAgentWork.IntegrationTests | 14 | 14 / 0 / 0 | 14 / 0 / 0 | 14 |
| PuddingModelEvaluation.IntegrationTests | 9 | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| PuddingOperatorApi.IntegrationTests | 7 | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| PuddingPluginAgentApi.IntegrationTests | 4 | 4 / 0 / 0 | 4 / 0 / 0 | 4 |
| 合计 | 82 | 80 / 0 / 2 | 80 / 0 / 2 | 82 |

原七个 MTP 工程在新套件中使用 VSTest，仅复制一份 `Config/agent-avatars.json`。新旧计数均使用隔离目录及本次构建的真实 Worker 和 Fixture。常规提交钩子使用其默认插件环境，完整计数以显式提供夹具的 TRX 为准。

两条失败与 fb6ab89 的冻结 TRX 相同。第一条期望 worker_missing，实际 capability_denied。第二条期望 replay.Delivered 为 1，实际为 3。未调整断言或失败白名单。

- `PuddingToolPlugins.HostTests.PluginHostLoopTests.FailedWorkerStart_IsFailedToolResult_WithStructuredDiagnosis`

- `PuddingToolPlugins.IntegrationTests.FoundationPrototypeTests.SdkSubmittedWork_ProducesVersionedArtifact_AndObserverArchive`
