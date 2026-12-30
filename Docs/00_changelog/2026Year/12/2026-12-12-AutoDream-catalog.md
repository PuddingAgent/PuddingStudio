---
title: AutoDream 自动编目和历史素材隔离
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "AutoDream 自动编目和历史素材隔离"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngine/Data/MemoryLibraryConvenience.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Decisions.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Execution.cs, Source/PuddingMemoryEngine/Services/CatalogEntry.cs, Source/PuddingMemoryEngine/Services/MemoryCatalog.cs, Source/PuddingMemoryEngineTests/AutoDreamPreviewTests.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/SaveMemoryTool.cs, Source/PuddingPlatform.Api/Controllers/Api/AutoDreamApiController.cs, Source/PuddingPlatform.Api/Controllers/Api/MemoryMaterialsController.cs, Source/PuddingPlatform/Services/Eventing/DreamEventConsumer.cs, Source/PuddingPlatformTests/Services/DreamEventConsumerTests.cs]
slug: changelog-auto-dream-catalog
draft: false
---

# AutoDream 自动编目和历史素材隔离

- `Source/PuddingMemoryEngine/Services/MemoryCatalog.cs` 和 `CatalogEntry.cs` 分批整理旧版匿名事实。只处理归属明确、无手动关联的旧记录，保留原文、来源和编号。目录按主题、类型、分卷和页号持久化，每卷最多 20 条自动笔记。
- `Source/PuddingPlatform/Services/Eventing/DreamEventConsumer.cs` 定期触发本地编目，深度整理复用相同规则。运行记录保留分批轨迹。新增管理端历史素材只读检索，限定工作区和智能体。
- `Source/PuddingRuntime/Tools/BuiltIns/Memory/SaveMemoryTool.cs` 阻止流水再次写入，匿名事实由图书馆命名归类，默认不标重要。会话提取也进入编号目录。
- 隔离验证通过，记忆引擎 19 项、运行时记忆工具 33 项、平台 27 项。1.14 GB 在线备份副本处理 1,088 条旧记录，提取 29 条结论，4 个主题，复跑无重复。未调用外部模型，运行环境验收另记。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
