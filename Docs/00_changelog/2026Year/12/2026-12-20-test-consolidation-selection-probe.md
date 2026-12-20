---
title: 选测回归脚本直接调用解析出的函数体
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "避免选测回归脚本引入额外的 C-6 未解析命令。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-staged-selection.md]
related_files: [TestScripts/test-staged-selection.ps1, TestScripts/check-staged-tests.ps1]
slug: changelog-test-consolidation-selection-probe-2026-12-20
draft: false
---

# 选测回归脚本直接调用解析出的函数体

Phase 3 复核中，选测回归脚本动态注入的命令给 C-6 增加了 5 个未解析名称。改为从原门禁的 PowerShell 语法树直接取函数体运行，不再动态定义选测命令。选测与 TRX 解析回归均通过。

`run-gates.ps1` 检查 299 个工程，C-1/C-4 通过。另用 `git archive fb6ab89 TestScripts` 对照 C-5/C-6/C-7。新旧均有 7 个脚本要求更高的 PowerShell 版本、2 个未解析名称、6 个不支持的参数和 1 份无法解析的脚本。C-7 同报 11 个缺失路径。总退出码 1，未改动既有失败项。
