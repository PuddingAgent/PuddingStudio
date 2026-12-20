---
title: E2 Pudding.Computer.Windows.Tests 测试合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "Windows、UI 自动化、Worker 和基准运行器共用 Windows WPF 测试工程。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.Computer.Windows.Tests/Pudding.Computer.Windows.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-e2-2026-12-20
draft: false
---

# E2 Pudding.Computer.Windows.Tests 测试合并

Phase 3 保留旧工程与旧友元，新增 `Tests/Pudding.Computer.Windows.Tests`。Windows、UI 自动化、Worker 和基准运行器共用 Windows WPF 测试工程。

以 `a57043f` 的原工程为合并前对照，另列 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)。离线范围 `TestCategory!=Live`。逐组件筛选与三轮整组 TRX 逐条核对测试类、含参数的用例名、次数及结果，边界测试按新旧类名映射。

| 原工程 | 冻结总数 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 实跑总数 |
|---|---:|---:|---:|---:|
| PuddingComputer.WindowsTests | 75 | 75 / 0 / 0 | 75 / 0 / 0 | 75 |
| PuddingComputer.UIAutomationTests | 57 | 57 / 0 / 0 | 57 / 0 / 0 | 57 |
| PuddingComputer.WorkerTests | 14 | 14 / 0 / 0 | 14 / 0 / 0 | 14 |
| PuddingComputer.BenchmarkRunnerTests | 13 | 13 / 0 / 0 | 13 / 0 / 0 | 13 |
| 合计 | 159 | 159 / 0 / 0 | 159 / 0 / 0 | 159 |

原 Worker 由 MTP 切到 VSTest，其余组件沿用 VSTest。Windows 专项工程与 E3、E4 分开串行构建，未出现 RG1000。

默认覆盖率插桩下，`QuantifyPerRequestWorker_Vs_PersistentReadOnlySampler_MonotonicClock` 首次提交选测的持续采样中位数为 52.871 毫秒，未达到开销降低 90% 的要求。同一用例单跑复现，取消插桩的对照为 3.625 毫秒。逐像素热循环中的计数影响了计时。

构建时记录 Worker 工程输出的相对路径。计时用例在独立加载上下文中使用该构建的 DLL 和可执行文件，普通功能测试继续使用测试目录内的覆盖率副本。保留原断言、采样次数和性能阈值。开启覆盖率连续三轮均为 159 条通过，开销降幅依次为 96.75%、96.62%、96.75%。Worker 组件筛选 14 条全通过。
