---
title: 测试工程合并 Phase 4 退役后边界核对
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "按退役后的实际程序集收紧友元集合，修复浏览器交付证据路径。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [Tests/Pudding.Components.Tests/Pudding.Components.Tests.csproj, Tests/Pudding.Retrieval.Tests/Pudding.Retrieval.Tests.csproj]
slug: changelog-test-consolidation-p4-boundaries-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 退役后边界核对

首次离线复跑 G1、G2 命中 4 条仍要求旧友元的断言。Tests/Pudding.Components.Tests 中两个组件改为仅允许当前测试程序集，Tests/Pudding.Retrieval.Tests 中全文索引收回两个旧工程名，控制断言定位到新友元声明。保留越界检测。G4 的 B6 验证路径和历史日志链接改到迁移后的文件。新旧 TRX 数量一致。由提交钩子定向验证，三个整组结果留待终验。
