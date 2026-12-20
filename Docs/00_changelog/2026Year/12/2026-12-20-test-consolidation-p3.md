---
title: 测试工程合并 Phase 3 验收记录
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "21 个旧工程对照 6 个新工程，核实逐组件 TRX、全量计数与既有失败。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [PuddingAgentNetwork.slnx, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-p3-2026-12-20
draft: false
---

# 测试工程合并 Phase 3 验收记录

## 合并前后核对

从已合入 Phase 2 的 `a57043f` 出发，保留全部原工程。离线运行排除 Live，插件套件使用本次构建的 Worker 和 Fixture。每组跑三轮，每个组件另跑 `TestCategory=Component.<组件>`。按测试类、用例名及参数、重复次数、结果核对 TRX，新旧边界测试类按名称映射。

下表依次为通过、跳过、失败。组名链接指向该组的验证条件和对照表。

| 组 | 旧工程 | 合并前 | 合并后分组件 | 总数 |
|---|---|---:|---:|---:|
| [G5](2026-12-20-test-consolidation-g5.md) | PuddingCoreTests | 1267 / 3 / 1 | 1267 / 3 / 1 | 1271 |
| [G5](2026-12-20-test-consolidation-g5.md) | PuddingContextPruningTests | 32 / 0 / 0 | 32 / 0 / 0 | 32 |
| [G6](2026-12-20-test-consolidation-g6.md) | PuddingRuntimeTests | 3433 / 8 / 0 | 3433 / 8 / 0 | 3441 |
| [G6](2026-12-20-test-consolidation-g6.md) | PuddingPlatformTests | 2339 / 1 / 0 | 2339 / 1 / 0 | 2340 |
| [G6](2026-12-20-test-consolidation-g6.md) | PuddingMemoryEngineTests | 358 / 0 / 0 | 358 / 0 / 0 | 358 |
| [G6](2026-12-20-test-consolidation-g6.md) | PuddingConfigTransfer.Tests | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| [E1](2026-12-20-test-consolidation-e1.md) | PuddingCodeIntelligenceTests | 154 / 0 / 0 | 154 / 0 / 0 | 154 |
| [E1](2026-12-20-test-consolidation-e1.md) | PuddingRetrievalEvalProbeTests | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| [E2](2026-12-20-test-consolidation-e2.md) | PuddingComputer.WindowsTests | 75 / 0 / 0 | 75 / 0 / 0 | 75 |
| [E2](2026-12-20-test-consolidation-e2.md) | PuddingComputer.UIAutomationTests | 57 / 0 / 0 | 57 / 0 / 0 | 57 |
| [E2](2026-12-20-test-consolidation-e2.md) | PuddingComputer.WorkerTests | 14 / 0 / 0 | 14 / 0 / 0 | 14 |
| [E2](2026-12-20-test-consolidation-e2.md) | PuddingComputer.BenchmarkRunnerTests | 13 / 0 / 0 | 13 / 0 / 0 | 13 |
| [E7](2026-12-20-test-consolidation-e7.md) | PuddingWebApiTests | 269 / 0 / 0 | 269 / 0 / 0 | 269 |
| [E7](2026-12-20-test-consolidation-e7.md) | PuddingAgent.IntegrationTests | 43 / 0 / 0 | 43 / 0 / 0 | 43 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingToolPlugins.HostTests | 17 / 0 / 1 | 17 / 0 / 1 | 18 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingToolPlugins.IntegrationTests | 13 / 0 / 1 | 13 / 0 / 1 | 14 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingAgentConfiguration.IntegrationTests | 16 / 0 / 0 | 16 / 0 / 0 | 16 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingAgentWork.IntegrationTests | 14 / 0 / 0 | 14 / 0 / 0 | 14 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingModelEvaluation.IntegrationTests | 9 / 0 / 0 | 9 / 0 / 0 | 9 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingOperatorApi.IntegrationTests | 7 / 0 / 0 | 7 / 0 / 0 | 7 |
| [E8](2026-12-20-test-consolidation-e8.md) | PuddingPluginAgentApi.IntegrationTests | 4 / 0 / 0 | 4 / 0 / 0 | 4 |
| 本期合计 | 21 个工程 | 8148 / 12 / 3 | 8148 / 12 / 3 | 8163 |

## 全量核对

13 个自动化测试工程按 `dotnet test --no-restore` 运行。E5 为手工冒烟程序，仅验证编译。Windows E2、E3、E4 串行构建，未出现 `RG1000`。

| 组 | 工程 | 通过 | 跳过 | 失败 | 总数 |
|---|---|---:|---:|---:|---:|
| G1 | Pudding.Components.Tests | 2533 | 9 | 0 | 2542 |
| G2 | Pudding.Retrieval.Tests | 1199 | 5 | 0 | 1204 |
| G3 | Pudding.SdkAndPlugins.Tests | 241 | 0 | 0 | 241 |
| G4 | Pudding.CapabilityAndDesktopCore.Tests | 1927 | 0 | 1 | 1928 |
| G5 | Pudding.Core.Tests | 1299 | 3 | 1 | 1303 |
| G6 | Pudding.RuntimePlatform.Tests | 6137 | 9 | 0 | 6146 |
| E1 | Pudding.CodeIntelligence.Tests | 161 | 0 | 0 | 161 |
| E2 | Pudding.Computer.Windows.Tests | 159 | 0 | 0 | 159 |
| E3 | PuddingDesktop.Tests | 419 | 0 | 0 | 419 |
| E4 | PuddingDesktop.GuardianIntegrationTests | 19 | 0 | 0 | 19 |
| E6 | PuddingHost.Tests | 492 | 0 | 1 | 493 |
| E7 | Pudding.AgentWebApi.IntegrationTests | 312 | 0 | 0 | 312 |
| E8 | Pudding.PluginsAndApi.IntegrationTests | 80 | 0 | 2 | 82 |
| 合计 | 13 个工程 | 14978 | 26 | 5 | 15009 |

[fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json) 记录 15012 条。当前旧工程的 Runtime、Platform、MemoryEngine、WebApi 分别净增 3、14、1、5 条。原 `PuddingBrowser.WinUITests` 通过链接引入的 26 条 `WebView2DomClientTests` 均已在 E3 逐条匹配。旧工程保留，汇总只计一次，故 15012 + 23 − 26 = 15009。

## 既有失败与门禁

以下五条在冻结基线有同名失败，保留原断言及失败清单。

- G4 `DesktopServiceTests.DocsMarkdownEncodingTests.DocsMarkdownHasNoBomAndStartsWithFrontMatter`
- G5 `PuddingCoreTests.Goals.GoalContractProposalTests.ExpectedText_Is_Optional`
- E6 `PuddingHost.Tests.Hosting.PuddingDataRootSecurityBootstrapTests.BootstrappedSecurityJson_IsTheJwtConfigurationSource`
- E8 `PuddingToolPlugins.IntegrationTests.FoundationPrototypeTests.SdkSubmittedWork_ProducesVersionedArtifact_AndObserverArchive`
- E8 `PuddingToolPlugins.HostTests.PluginHostLoopTests.FailedWorkerStart_IsFailedToolResult_WithStructuredDiagnosis`

G5 的数据采用 Windows CRLF 检出口径。临时切换两份相关测试文件为 Git 对象的 LF 内容后，旧、新各为 1300 通过、3 跳过、0 失败。G6 的 Platform 使用默认构建布局，隔离输出下两个固定路径问题与冻结记录一致。E8 在真实 Worker 下复现两条既有失败。

G6 隔离授权文件后连续三轮整组复测均为 6137 通过、9 跳过。另跑 Runtime 组件时，`SoftDeferredFirstRound_WithoutGrowth_PersistsNothing` 在读取内存数据库时出现一次 SQLite Error 5。该用例单独复测三次均通过，未改代码再跑 Runtime 组件为 3433 通过、8 跳过，与旧工程逐条一致。上表采用完整组件复跑结果，偶发冲突的根因尚未确定。

G5 和 G6 分别提交，E1、E2、E7、E8 合并为一批提交。各批均使用仓库的提交钩子。针对批量迁移，[选测脚本](2026-12-20-test-consolidation-staged-selection.md) 一次索引待测类型，超出命令行预算时执行全工程测试。子进程清除外层 Git 提交日期，避免嵌套仓库快照排序受干扰。

`run-gates.ps1` 的 C-1 与 C-4 通过。C-5、C-6、C-7 分别返回 1、1、2。在相同环境运行 `fb6ab89` 归档的对应脚本，复现同样的问题，包括 7 份脚本的引擎要求、6 处 `-NoProxy`和 `report-work-references.ps1` 解析错误。C-7 首次记录 11 处缺失路径，提交期间复测为 12 处，同期运行冻结脚本得到的 12 处路径逐条相同。
