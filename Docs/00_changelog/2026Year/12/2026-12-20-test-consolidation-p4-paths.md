---
title: 测试工程合并 Phase 4 更新评测标注与命令示例
author: hyfree
date: 2026-12-20
last_reviewed: 2026-12-20
status: archived
description: "检索种子集跟随更名后的边界测试符号，刷新目标规划、性能门禁及测试夹具的路径。"
categories: [docs, changelog]
tags: [tests, consolidation]
related_docs: [Docs/00_changelog/2026Year/12/2026-12-20-test-consolidation-p3.md]
related_files: [Source/PuddingRetrievalEval/eval/sets/seed-v1.json, Tests/Pudding.Retrieval.Tests/PuddingRetrievalEval/EvalSetLoaderTests.cs]
slug: changelog-test-consolidation-p4-paths-2026-12-20
draft: false
---

# 测试工程合并 Phase 4 更新评测标注与命令示例

- `seed-v1` 的标注版本升至 2。80 个案例中只改一项，将已迁移的符号及期望文件更新为 [PuddingCodeIndexBoundaryTests](../../../../Tests/Pudding.Retrieval.Tests/PuddingCodeIndex/PuddingCodeIndexBoundaryTests.cs)。保留旧评测报告及其版本标识。
- 更新目标选项注释、浏览器夹具指引、审批测试资源示例及百万事件门禁命令。命令使用方法名子串匹配。未启用百万事件压测。
- 主解构建成功。复跑 G2 共 1,204 项，1,199 通过、5 跳过，未增减测试。G6 定向复测 10 通过、1 跳过。暂存选测预览命中 G2、G5、G6 和 E6。
