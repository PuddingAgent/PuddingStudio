---
title: 测试工程合并 Phase 4 显式调用组件验证脚本
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "让各专项通过脚本路径传递构建缓存，避免依赖点导入的函数解析。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [TestScripts/Invoke-ComponentSuite.ps1]
slug: changelog-test-consolidation-p4-runner-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 显式调用组件验证脚本

TestScripts/Invoke-ComponentSuite.ps1 改为独立入口，由 7 个专项脚本显式传递构建缓存。C-6 静态分析无法解析通过表达式点导入的函数，初版多出 27 处未找到命令。改为直接执行脚本后 CMD_MISSING 回到 0，仍有与旧基线相同的 6 处 NoProxy 参数不兼容。未改 C-6 判据。独立运行算子组件 9 条通过。
