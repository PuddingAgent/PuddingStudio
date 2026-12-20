---
title: G5 Pudding.Core.Tests 测试合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "Core 与上下文剪枝共用分词夹具，检查生产依赖和进程中的宿主隔离。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.Core.Tests/Pudding.Core.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g5-2026-12-20
draft: false
---

# G5 Pudding.Core.Tests 测试合并

Phase 3 保留旧工程与旧友元，新增 `Tests/Pudding.Core.Tests`。Core 与上下文剪枝共用分词夹具，检查生产依赖和进程中的宿主隔离。

以 `a57043f` 的原工程为合并前对照，另列 [fb6ab89 冻结基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)。离线范围 `TestCategory!=Live`。逐组件筛选与三轮整组 TRX 逐条核对测试类、含参数的用例名、次数及结果，边界测试按新旧类名映射。

| 原工程 | 冻结总数 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 实跑总数 |
|---|---:|---:|---:|---:|
| PuddingCoreTests | 1271 | 1267 / 3 / 1 | 1267 / 3 / 1 | 1271 |
| PuddingContextPruningTests | 32 | 32 / 0 / 0 | 32 / 0 / 0 | 32 |
| 合计 | 1303 | 1299 / 3 / 1 | 1299 / 3 / 1 | 1303 |

Windows CRLF 检出时，新旧均复现冻结记录中的同一条失败。三项分词门控跳过一致。提交验证采用 Git 对象中的 LF 源码，对两份 GoalContractProposalTests 只切换工作区换行，未改断言、失败清单和生产逻辑。新工程内重名的临时目录、时钟和请求处理器等私有桩按使用场景区分，避免在其他组件中误选同名类。

- `PuddingCoreTests.Goals.GoalContractProposalTests.ExpectedText_Is_Optional`
