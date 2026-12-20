---
title: G4 能力通道与无 UI 桌面测试双轨合并
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "能力通道、Browser.AgentTools 与无 UI 桌面组件共用一个跨平台 xUnit 套件。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [Tests/Pudding.CapabilityAndDesktopCore.Tests/Pudding.CapabilityAndDesktopCore.Tests.csproj, Docs/14_reports/2026-12-20-test-consolidation-baseline.json]
slug: changelog-test-consolidation-g4-2026-12-20
draft: false
---

# G4 能力通道与无 UI 桌面测试双轨合并

任务 `4bf011783ecb41529321d4cb6826bef7`。保留全部原工程和旧友元。按 [Phase 0 基线](../../../14_reports/2026-12-20-test-consolidation-baseline.json) 及旧 TRX 核对测试类、含参数的用例名、出现次数与结果，按源工程映射边界类改名。

保留 xUnit 2.9.3、原命名空间、Fact 和 Theory。合并后的 11 个组件筛选和三轮整组执行均与合前一致，1,928 条中 1,927 通过、0 跳过、1 失败。用 `dotnet test Tests/Pudding.CapabilityAndDesktopCore.Tests --logger trx` 复核。对两份 Browser.AgentTools 测试做方法名和 TRX 比对，未发现交集。两个入口共用同一组件标签，65 + 125 条全部保留。

共享仓库定位、时钟与异步等待。边界测试检查各自的生产依赖闭包，另查合并套件的宿主和 UI 依赖。5 个生产项目追加测试友元。

## 已知基线失败

`DesktopServiceTests.DocsMarkdownEncodingTests.DocsMarkdownHasNoBomAndStartsWithFrontMatter` 在原工程和合并工程均失败。下列 4 份历史文档缺少 Front Matter。保留原断言、原文档和原提交门禁基线，整组测试退出码为 1。

- `Docs/11_design/工具加载与调用机制-RSI任务书-2026-12-18.md`
- `Docs/19_references/CFCA-PKCS7-SM2验签口径-2026-12-18.md`
- `Docs/00_changelog/2026Year/12/2026-12-20-CSharp索引MSBuild注册回退修复.md`
- `Docs/00_changelog/2026Year/12/2026-12-20-资料卡职责描述行内编辑与list_agents描述字段.md`

| 原工程 | 旧通过 / 跳过 / 失败 | 新通过 / 跳过 / 失败 | 总数 |
|---|---:|---:|---:|
| Pudding.ContractsTests | 239 / 0 / 0 | 239 / 0 / 0 | 239 |
| Pudding.Rpc.ProtocolTests | 20 / 0 / 0 | 20 / 0 / 0 | 20 |
| Pudding.CapabilityBrokerTests | 114 / 0 / 0 | 114 / 0 / 0 | 114 |
| Pudding.CapabilityBroker.AspNetCoreTests | 48 / 0 / 0 | 48 / 0 / 0 | 48 |
| Pudding.DesktopConnectionTests | 114 / 0 / 0 | 114 / 0 / 0 | 114 |
| Pudding.DesktopServiceTests | 476 / 0 / 1 | 476 / 0 / 1 | 477 |
| Pudding.DesktopSurface.BrowserTests | 97 / 0 / 0 | 97 / 0 / 0 | 97 |
| PuddingBrowser.AgentToolsTests | 65 / 0 / 0 | 65 / 0 / 0 | 65 |
| PuddingBrowser.AgentTools.Tests | 125 / 0 / 0 | 125 / 0 / 0 | 125 |
| PuddingDesktop.FoundationTests | 556 / 0 / 0 | 556 / 0 / 0 | 556 |
| PuddingDesktop.GuardianTests | 62 / 0 / 0 | 62 / 0 / 0 | 62 |
| PuddingDesktop.Diagnostics.Tests | 11 / 0 / 0 | 11 / 0 / 0 | 11 |
