---
title: 测试工程合并 Phase 4 套件门禁切换
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "七个 .NET 套件与管理端均为必测，删除已失效的历史豁免。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [TestScripts/test-pudding-suite-gates.ps1]
slug: changelog-test-consolidation-p4-suites-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 套件门禁切换

TestScripts/test-pudding-suite-gates.ps1 默认覆盖 G1 至 G6、E7 与 AdminJest。G6 默认整组执行，显式 -Only Runtime 或 Platform 时按组件拆选。改用 pnpm 和独立报告目录，零执行及缺少报告都阻断。

2026-12-20 复核合并工程 TRX，Core 为 1300 通过、3 跳过，Web API 为 312 通过，移除旧 Core 失败预算和 Web API 锁豁免。pnpm exec jest 独立全量 307 套 2780 条通过，移除旧 3 条语音例外。原判据自检 11/11，ListOnly 列出 8 个必测套件和两个独立筛选入口。整套执行结果另记终验。
