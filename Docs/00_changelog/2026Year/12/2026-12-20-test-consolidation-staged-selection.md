---
title: 大批量迁移的提交选测与命令行长度
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "缓存暂存类型引用，在 Windows 命令行无法容纳筛选条件时严格执行整工程。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p0.md]
related_files: [TestScripts/check-staged-tests.ps1, TestScripts/test-staged-selection.ps1, TestScripts/test-staged-trx.ps1]
slug: changelog-test-consolidation-staged-selection-2026-12-20
draft: false
---

# 大批量迁移的提交选测与命令行长度

Phase 3 在 `a57043f` 上对 G6 四份源码调用原声明提取器，拼出的筛选条件已达 44,095 字符，超过 Windows 进程命令行上限。超过 24,000 字符时直接执行整工程，仍逐条检查失败并阻断空跑和损坏的 TRX。失败基线未改。

每次选测只读取一遍测试源码，按本次声明名建立索引，保留原有的单词边界、区分大小写和逐文件上限。对 124 个工程抽取三组名称，与原函数比对 372 次，命中名和测试类一致。`test-staged-selection.ps1` 和 `test-staged-trx.ps1` 通过。整组提交实跑随各组记录。
