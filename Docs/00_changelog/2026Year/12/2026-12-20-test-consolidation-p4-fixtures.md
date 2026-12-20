---
title: 测试工程合并 Phase 4 离线测试输入修正
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "消除 G4 文档元数据与 G5 Windows 检出换行造成的已知失败。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [Tests/Pudding.Core.Tests/PuddingCore/Goals/GoalContractProposalTests.cs]
slug: changelog-test-consolidation-p4-fixtures-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 离线测试输入修正

- 全仓 Front Matter 检查定位到 5 份缺少元数据的文档，使用 Tools/Docs/front_matter.py 补齐，并核对正文未变。
- Tests/Pudding.Core.Tests 的 ExpectedText_Is_Optional 在替换前统一 JSON 样本换行，保证 CRLF 与 LF 检出都实际删除可选字段，保留原解析与断言。
- 提交钩子运行目标契约测试。后续全量 TRX 复核两组结果，未调整任何失败名单。
