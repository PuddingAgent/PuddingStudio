---
title: 修正图书馆全文搜索的相关性排序
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "修正图书馆全文搜索的相关性排序"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngineTests/DreamRecallTests.cs]
slug: changelog-auto-dream-bm25
draft: false
---

# 修正图书馆全文搜索的相关性排序

- `Source/PuddingMemoryEngine/Data/MemoryLibrary.cs` 将 SQLite FTS5 的负分按最佳命中归一化，保证按相关性降序取前五条时保留最匹配的页面。技术名称无结果时，用相同的工作区、智能体和状态过滤条件检索名称前缀。
- `Source/PuddingMemoryEngineTests/DreamRecallTests.cs` 增加 11 条竞争结果的排序回归。新增标识符、已命中不扩展及归属测试。记忆引擎定向测试 22 项通过，排序修正后运行时定向测试 245 项通过。
- 使用本机馆藏的只读备份实测。按原题查找时，29 页在 `search_memory` 前五条的命中数由 1 提高至 29。修正后主动检索和自动召回按标题均有 29 页排首位。对标题取前 10 个字符时，自动召回前五条从 27 页提高到 29 页，其中 28 页排首位。没有评估自然语言改写。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
