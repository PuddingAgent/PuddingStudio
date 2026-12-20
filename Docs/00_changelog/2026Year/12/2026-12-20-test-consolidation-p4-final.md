---
title: 测试工程合并 Phase 4 终验记录
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "汇总旧工程退役、主解与探针解覆盖、13 个工程离线测试守恒和仍在阻断的既有门禁。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [PuddingAgentNetwork.slnx, PuddingProbes.slnx, TestScripts/check-slnx-coverage.ps1, TestScripts/test-pudding-suite-gates.ps1]
slug: changelog-test-consolidation-p4-final-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 终验记录

## 交付范围

以 [Phase 3 双轨核对](2026-12-20-test-consolidation-p3.md) 为删除前对照。删除点 `bf87f07` 与 `8ac9125` 树一致，标签为 `pre-test-consolidation-delete`。正常执行提交钩子。测试迁移未引入新的失败，综合门禁仍有既有失败。

- [旧工程删除](2026-12-20-test-consolidation-p4-retire.md) 实际移除 115 个迁移源和 1 个 WinUI 链接工程。115 个来源合为 10 个工程，合并净减 105。E3、E4、E5、E6 原位保留。
- [解决方案](2026-12-20-test-consolidation-p4-solutions.md) 主解 170 项，含生产 137、测试和冒烟 14、夹具 5、示例 10、工具 4。探针解 8 项，另有 1 个 MiniProject 测试输入。覆盖扫描 179 项，重挂、漏挂、错组、死链均为零。
- [门禁及选测](2026-12-20-test-consolidation-p4-coverage.md)、[专项脚本](2026-12-20-test-consolidation-p4-special.md)、[交付清单](2026-12-20-test-consolidation-p4-delivery.md)、[必测套件](2026-12-20-test-consolidation-p4-suites.md)、[SSH 探针](2026-12-20-test-consolidation-p4-probe.md)、[评测路径](2026-12-20-test-consolidation-p4-paths.md)、[规程及地图](2026-12-20-test-consolidation-p4-docs.md) 分步提交。

## 13 个工程的离线 TRX

MSTest 排除 Live，xUnit 跑整组。E5 是构建冒烟入口，不计入 TRX。E8 指定本次构建的 Worker 与 Fixture。与双轨归档逐项比对类名、带参数的用例名和重复次数，各组均无新增或缺失。相对 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)，15,012 项加上期间净增的 23 项，扣除已由 E3 覆盖的 26 项 WinUI 重复用例，得到 15,009 项。

| 组 | 工程 | 通过 | 跳过 | 失败 | 总计 |
|---|---|---:|---:|---:|---:|
| G1 | Pudding.Components.Tests | 2533 | 9 | 0 | 2542 |
| G2 | Pudding.Retrieval.Tests | 1199 | 5 | 0 | 1204 |
| G3 | Pudding.SdkAndPlugins.Tests | 241 | 0 | 0 | 241 |
| G4 | Pudding.CapabilityAndDesktopCore.Tests | 1928 | 0 | 0 | 1928 |
| G5 | Pudding.Core.Tests | 1300 | 3 | 0 | 1303 |
| G6 | Pudding.RuntimePlatform.Tests | 6137 | 9 | 0 | 6146 |
| E1 | Pudding.CodeIntelligence.Tests | 161 | 0 | 0 | 161 |
| E2 | Pudding.Computer.Windows.Tests | 159 | 0 | 0 | 159 |
| E3 | PuddingDesktop.Tests | 419 | 0 | 0 | 419 |
| E4 | PuddingDesktop.GuardianIntegrationTests | 19 | 0 | 0 | 19 |
| E6 | PuddingHost.Tests | 492 | 0 | 1 | 493 |
| E7 | Pudding.AgentWebApi.IntegrationTests | 312 | 0 | 0 | 312 |
| E8 | Pudding.PluginsAndApi.IntegrationTests | 80 | 0 | 2 | 82 |
| 合计 | 13 个工程 | 14980 | 26 | 3 | 15009 |

G6 另用 `--list-tests --filter TestCategory=Live` 枚举出 3 条外部调用用例，仅列出名称，未执行。计入这三条时共 6,149 项。G1 至 G6 在 PuddingAgent、PuddingDesktop 原进程持续运行时均返回 0。

三条失败在冻结基线和双轨结果中均有同名记录。相较双轨的 5 条失败，G4 的文档元数据与 G5 的换行符问题已修复。暂存门禁的 23 个失败名逐项不变。

- E6 `BootstrappedSecurityJson_IsTheJwtConfigurationSource`
- E8 `FailedWorkerStart_IsFailedToolResult_WithStructuredDiagnosis`
- E8 `SdkSubmittedWork_ProducesVersionedArtifact_AndObserverArchive`

## 构建与门禁

| 入口 | 实测结果 |
|---|---|
| 主解 Build 和探针解 Build | 返回 0，均有警告。13 个测试工程串行构建 13/13 |
| 主解 Rebuild | 返回 1。仅 `PuddingPipelineRouting.csproj` 的 workflow DSL 边界报错，与 fb6ab89 同现。C# 编译错误 0，缺失引用 0 |
| `check-staged-tests.ps1 -ListOnly` | 返回 0。评测与路径修订批次命中 G2、G5、G6、E6 |
| `run-gates.ps1` | 返回 1。C-1/C-4 通过，182 项、402 条边。SLNX 通过。C-5/C-6/C-7 分别返回 1、1、2，与 fb6ab89 同现，见卡 `13e6d67c`。自检 5/5 |
| `test-pudding-suite-gates.ps1` | 8/8 必测套件通过，0 豁免，含 G1 至 G6、E7、AdminJest 2,780 条。自检 11/11。附加算子架构检查返回 1，总脚本返回 1 |
| 专项复核 | 浏览器清单 G1、G4 分别通过 427、1,299 项，算子 API 通过 95 项，SSH 通过 301 项。未运行变异写入和真实远端探针 |

隔离构建使用 `dotnet build PuddingAgentNetwork.slnx -t:Rebuild --artifacts-path temp/build/final-verify -p:RuntimeIdentifiers=win-x64 -p:NuGetAudit=false -m:1`。去掉重编目标后普通构建成功。C-5 记录 7 个要求 PowerShell 7 的脚本，C-6 记录 6 处不支持的参数，C-7 记录 10 条缺失路径及一个无法解析的脚本。未调整这几项门禁的豁免。

单独导出 `fb6ab89` 的 `test-operators-architecture-gates.ps1` 和两个 Operators 目录复跑，同样命中 [ConfiguredExecutionModelBinder.cs](../../../../Source/PuddingRuntime/Operators/PublicApi/ConfiguredExecutionModelBinder.cs) 第 31、72、73 行的厂商隔离规则。当前与基线的脚本及这两个目录无差异。保留该阻断结果。

早期运行中 SSH 清理时限和前端项目基路径表单各有一次失败，复跑均通过，未添加豁免。工作树本地证据保存在 `.work/consolidation/p4/` 的 `final/*.trx`、`rebuild-final.log`、`build-paths.log`、`gates-terminal.log`、`suite-final.log` 和 `operators-base.log`。
