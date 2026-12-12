---
title: 隔离工作区与智能体记忆并按章节融合检索
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "隔离工作区与智能体记忆并按章节融合检索"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingCore/Abstractions/IMemoryLibrary.cs, Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngine/Services/MemoryRecallService.cs, Source/PuddingMemoryEngineBenchmarks/MemoryRecallBenchmarks.cs, Source/PuddingMemoryEngineTests/DreamRecallTests.cs, Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs, Source/PuddingPlatform/Services/MemoryLibraryAdminService.cs]
slug: changelog-auto-dream-recall
draft: false
---

# 隔离工作区与智能体记忆并按章节融合检索

全文与向量检索在排序前筛掉归档书籍和不可见章节。修正事实、偏好和会话块的归属过滤，保留管理员指定的智能体范围，召回缓存按工作区隔离。

独立 MTP 运行记忆库、会话向量和新增隔离用例共 64 项，63 项通过。`ContextPipeline_ShouldTriggerGentleCompaction` 与既有门禁基线一致。未验证线上召回质量，整理提案另行交付。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
