---
title: G2 检索与索引测试双轨合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "索引、路径过滤、检索实现和评估共用一个跨平台 MSTest 套件。"
categories: [docs, changelog]
tags: [tests, consolidation, retrieval]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.Retrieval.Tests/Pudding.Retrieval.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g2-2026-12-20
draft: false
---

# G2 检索与索引测试双轨合并

任务 `4bf011783ecb41529321d4cb6826bef7`。旧工程和友元保留，新套件为 `Tests/Pudding.Retrieval.Tests`。对照 [Phase 0 TRX 基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json)，按类型、含参数的测试名、结果及出现次数核对。对边界类的改名按原工程映射。

- 13 个工程合并到 MSTest.Sdk 4.0.1 和 VSTest。两个原 NuGet 测试项目继续独立可用。5 个生产项目追加新测试友元，旧全文索引 A3 的冻结集合也只追加该友元。
- 12 个边界类按组件取生产闭包。独立构建目录注入 SDK 的 Microsoft.CodeAnalysis.dll 引用后，向量边界测试在初始化阶段按预期失败。常规构建不含该引用。
- 并发复跑发现进程分配量、线程总数会受到其他测试影响。将这些用例和修改环境变量的用例单独串行，保留原阈值。文件重命名场景使用独立监视目录，防止上一场景的迟到通知污染队列。CLI 的 5 个测试类各自串行。
- 宿主运行中先还原再构建。整组连续 3 轮和 13 个组件各自筛选的 TRX 均匹配，1,204 条中 1,199 通过、5 跳过、0 失败。例行复核用 `dotnet test Tests/Pudding.Retrieval.Tests --logger trx`，按组件附加 `--filter "TestCategory=Component.PuddingCodeIndex"`。

| 原工程 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 |
|---|---:|---:|
| PuddingCodeIndexTests | 375 / 0 / 0 | 375 / 0 / 0 |
| PuddingFullTextIndexTests | 327 / 4 / 0 | 327 / 4 / 0 |
| PuddingFullTextIndex.Cli.Tests | 45 / 0 / 0 | 45 / 0 / 0 |
| PuddingVectorIndexTests | 57 / 0 / 0 | 57 / 0 / 0 |
| PuddingIndexChunkingTests | 30 / 0 / 0 | 30 / 0 / 0 |
| PuddingPathFilteringTests | 87 / 0 / 0 | 87 / 0 / 0 |
| PuddingGrepTests | 46 / 0 / 0 | 46 / 0 / 0 |
| PuddingMemoryGraphTests | 34 / 1 / 0 | 34 / 1 / 0 |
| PuddingDomain.ContractsTests | 6 / 0 / 0 | 6 / 0 / 0 |
| PuddingRetrieval.ContractsTests | 51 / 0 / 0 | 51 / 0 / 0 |
| PuddingRetrievalTests | 55 / 0 / 0 | 55 / 0 / 0 |
| PuddingRetrieval.AdaptersTests | 8 / 0 / 0 | 8 / 0 / 0 |
| PuddingRetrievalEvalTests | 78 / 0 / 0 | 78 / 0 / 0 |
