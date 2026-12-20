---
title: G1 第三批渠道与工具测试合并及全组验收
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "领域、基础库和跨平台工具的 MSTest 单元测试按组件隔离依赖检查。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.Components.Tests/Pudding.Components.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g1c-2026-12-20
draft: false
---

# G1 第三批渠道与工具测试合并及全组验收

任务 `4bf011783ecb41529321d4cb6826bef7`。保留全部原工程和旧友元。按 [Phase 0 基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json) 及旧 TRX 核对测试类、含参数的用例名、出现次数与结果，按源工程映射边界类改名。

加入渠道、工具和浏览器等 16 个工程，新增离线用例 1,293 条。最终 57 个工程的组件筛选和三轮整组均为 2,542 条，2,533 通过、9 跳过、0 失败。沿用基线的离线范围，排除 3 条 Live。DeepSeekWeb、Slack 和 Ptc 由原程序集串行改为类级串行。SSH 夹具使用独立目录。Browser.Automation 的逐类计数在本组件命名空间内验证，保留每个类的冻结值。浏览器门禁证据改从合并后的目录取用例。

定向提交门禁也会选中 Live 类。为保持双轨离线验证，两个 DeepSeekWeb 入口均在显式设置 `PUDDING_DEEPSEEK_LIVE=0` 时先跳过，避免查询本机凭据或联网，未设置时保持原行为。

首次提交门禁在旧 Ptc 工程中复现了覆盖率插桩导致的依赖断言失败。同一程序集关闭覆盖率时通过，开启后 Coverlet 会添加 .NET 框架外观程序集 `netstandard`。新旧两份 `PtcProtocolTests` 均将其列为允许的框架引用，保留编译期对项目和包引用的禁令以及运行时宿主隔离断言。开启覆盖率后两份 Ptc 测试各 70 条全过。

冻结基线中 `PuddingSshTests.SshResourceLeaseTests.StageWorkerPoolFull_ReturnsBusyWithoutConnecting` 曾在 4 秒超时。未修改原 SSH 工程的测试代码，独立复跑 301 条全过。身份获取阶段也会占用 worker，新测试等到假连接确实阻塞再发第二个请求，仍用 4 秒超时并核对拒绝原因。按该次 TRX 和合并后逐条比对，结果一致。下表保留冻结时的结果。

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
| PuddingCodexServiceTests | 4 / 0 / 0 | 4 / 0 / 0 | 4 |
| PuddingDeepSeekWebTests | 46 / 0 / 0 | 46 / 0 / 0 | 46 |
| PuddingDingTalkTests | 20 / 0 / 0 | 20 / 0 / 0 | 20 |
| PuddingFinanceTests | 101 / 0 / 0 | 101 / 0 / 0 | 101 |
| PuddingHomeAssistantTests | 102 / 0 / 0 | 102 / 0 / 0 | 102 |
| PuddingHtmlTests | 20 / 0 / 0 | 20 / 0 / 0 | 20 |
| PuddingLinuxToolsTests | 4 / 0 / 0 | 4 / 0 / 0 | 4 |
| Pudding.PtcTests | 70 / 0 / 0 | 70 / 0 / 0 | 70 |
| PuddingSlackTests | 37 / 0 / 0 | 37 / 0 / 0 | 37 |
| PuddingSpeechTests | 28 / 0 / 0 | 28 / 0 / 0 | 28 |
| PuddingSshTests | 300 / 0 / 1 | 301 / 0 / 0 | 301 |
| PuddingBrowser.AuthorizationTests | 49 / 0 / 0 | 49 / 0 / 0 | 49 |
| PuddingBrowser.AutomationTests | 427 / 0 / 0 | 427 / 0 / 0 | 427 |
| PuddingComputer.AutomationTests | 55 / 0 / 0 | 55 / 0 / 0 | 55 |
| PuddingComputer.BenchmarkTests | 20 / 0 / 0 | 20 / 0 / 0 | 20 |
| PuddingComputer.ConnectionTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
