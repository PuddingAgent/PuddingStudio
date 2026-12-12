---
title: 记忆整理提案、证据与按项撤销
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "记忆整理提案、证据与按项撤销"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingCore/Abstractions/IAutoDreamRunner.cs, Source/PuddingCore/Abstractions/ISubconsciousOrchestrator.cs, Source/PuddingCore/Platform/SubconsciousDtos.cs, Source/PuddingMemoryEngine/Data/DreamLedger.cs, Source/PuddingMemoryEngine/Data/MemoryLibraryDbContext.cs, Source/PuddingMemoryEngine/Data/MemoryLibraryDbInitializer.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Decisions.cs, Source/PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs, Source/PuddingMemoryEngine/code_map.md, Source/PuddingMemoryEngineTests/AutoDreamPreviewTests.cs, Source/PuddingRuntime/Services/Background/SubconsciousWorkerService.cs, Source/PuddingRuntime/Tools/BuiltIns/Management/SubconsciousTriggerTool.cs, Source/PuddingRuntime/DependencyInjection.cs, Source/PuddingRuntime/Services/SubconsciousRecallPipeline.cs, Source/PuddingRuntimeTests/Services/SubconsciousWorkerServiceTests.cs, Source/PuddingRuntimeTests/Services/Tools/SubconsciousTriggerToolTests.cs, Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs]
slug: changelog-auto-dream-ledger
draft: false
---

# 记忆整理提案、证据与按项撤销

将整理限制在可见章节，取消模型直接删书路径。分表保存计划、变更和追加式决定，独立校验来源、重复、权限、版本及保护规则。支持只读试运行、新增、补充、更正、强化、关联、合并、归档和技能候选，用户确认后才改变记忆。

引擎定向测试 11 项、Runtime 工具及调度 30 项通过。VSTest 访问父进程被拒，使用隔离目录直接执行两个宿主组合测试方法均通过。事件消费、人工管理入口及部署后验证另行交付。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
