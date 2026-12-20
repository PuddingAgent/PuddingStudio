---
title: G3 SDK 与插件测试双轨试点
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "12 个 MTP 测试工程与合并后的 VSTest 套件逐条比对，保留迁移前的独立入口。"
categories: [docs, changelog]
tags: [tests, consolidation, sdk, plugins]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.SdkAndPlugins.Tests/Pudding.SdkAndPlugins.Tests.csproj, PuddingAgentNetwork.slnx, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g3-2026-12-20
draft: false
---

# G3 SDK 与插件测试双轨试点

任务 `4bf011783ecb41529321d4cb6826bef7`。基于 [Phase 0](2026-12-20-test-consolidation-p0.md) 的 [TRX 清单](../../../14_reports/2026-12-20-test-consolidation-baseline.json)，将 27 个源文件复制到 `Tests/Pudding.SdkAndPlugins.Tests`，保留旧项目、命名空间及旧友元。给 `AgentConfigurationClient` 和 `ReviewAudit` 增加新测试友元。主解新增试点和 `Samples/AgentConfigurationClient`，共 214 项，路径均存在。

## 测试守恒

`dotnet test Tests/Pudding.SdkAndPlugins.Tests --artifacts-path temp/build/g3final --logger trx` 连续 3 轮均为 241 通过、0 跳过、0 失败。逐项追加 `--filter "TestCategory=Component.<名称>"`，按类全名、含参数的 TRX 用例名、结果及出现次数逐条比对。旧用例全部保留，差异 0。参数行展开使 Runtime 多 10 条、AgentConfigurationClient 多 15 条。

| 组件名称 | 旧工程通过 | 新工程筛选通过 |
|---|---:|---:|
| Pudding.Api.Sdk | 25 | 25 |
| Pudding.ToolPlugins.AgentSdk | 19 | 19 |
| Pudding.ToolPlugins.Runtime | 35 | 35 |
| AgentConfigurationClient | 40 | 40 |
| AgentDirectoryClient | 17 | 17 |
| AgentModelPolicyClient | 16 | 16 |
| AgentWorkClient | 15 | 15 |
| CapabilityCatalogClient | 18 | 18 |
| ExecutionBudgetClient | 17 | 17 |
| GoalDecisionPresenter | 9 | 9 |
| ModelEvaluationClient | 18 | 18 |
| ReviewAudit | 12 | 12 |
| 合计 | 241 | 241 |

## 迁移与验证

- 统一方法级并行和进程边界检查。限定 3 个与示例命名空间冲突的 SDK 类型，给私有测试桩和局部变量换用明确名称，避免暂存门禁将 `record with` 识别成类型声明。定向选择恰好命中 12 个旧工程和新工程。
- 首次并行执行时，`HostToolMountTests` 在关联令牌收到异步取消之前就放行了回调。新副本等待取消通知并在 finally 中释放，保留原断言并检查取消后仍在排空。未改生产逻辑。
- `dotnet build PuddingAgentNetwork.slnx -t:Rebuild --artifacts-path temp/build/consolidation-verify -m:1 -p:RuntimeIdentifiers=win-x64` 返回 1。原版 `fb6ab89` 独立重编 `PuddingPipelineRouting` 同样失败。SDK 11.0.101 在 Clean 阶段加入两个传递契约引用，旧检查将它们当成直接引用。
- 同一主解和还原参数下，按原配置分别执行 `dotnet clean` 和 `dotnet build` 均退出 0，构建 2,965 个警告，0 个错误。G3 中 18 个 MSTEST0037 是沿用旧断言触发的提示。
- 诊断时用 `CustomAfterMicrosoftCommonTargets` 仅为 `PuddingPipelineRouting` 设置 `DisableTransitiveProjectReferences=true`。全解 Rebuild 0 错误、3,178 警告，输出的 G3 套件 241/241。此设置未提交。
- `TestScripts/run-gates.ps1` 的 C-1/C-4 通过，C-5/C-6/C-7 仍有 Phase 0 记录的旧问题。未修改门禁判据或已知失败清单。回滚试点只需撤销本提交。
