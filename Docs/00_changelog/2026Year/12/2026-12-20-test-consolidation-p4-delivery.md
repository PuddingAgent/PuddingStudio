---
title: 测试工程合并 Phase 4 浏览器交付与全测编译
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "浏览器交付及重试使用相同组件筛选，批量编译只枚举 Tests。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [TestScripts/delivery-manifest.ps1, TestScripts/BrowserDeliveryReview/Review.targets, Tools/Dev/build-all-tests.cmd]
slug: changelog-test-consolidation-p4-delivery-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 浏览器交付与全测编译

- TestScripts/delivery-manifest.ps1 用 G1 浏览器自动化、G4 能力通道及现有 Desktop、Host 四个工程生成交付 TRX。首次与重试使用同一筛选，缺少 TRX 或零执行拒绝生成清单。BrowserDeliveryReview/Review.targets 与 README.md 将 Service、Connection 放在同一 G4 工程。
- 抽取脚本实际参数运行，G1 427/427、G4 1299/1299。附加审阅源码编译 0 错误，未发布 Desktop。Tools/Dev/build-all-tests.cmd 串行编译 13 个自动化工程均通过，失败时保留构建日志并返回非零。
