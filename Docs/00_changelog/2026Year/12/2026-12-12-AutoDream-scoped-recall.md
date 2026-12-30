---
title: 主智能体隔离召回与图书馆星标统一
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "主智能体隔离召回与图书馆星标统一"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingCore/Abstractions/IChatHistoryService.cs, Source/PuddingCore/Abstractions/IImportantMemoryService.cs, Source/PuddingCore/Abstractions/IRawSessionLogService.cs, Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Platform.cs, Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Runtime.cs, Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngine/Data/MemoryLibraryConvenience.cs, Source/PuddingMemoryEngine/Services/LibraryImportantMemoryService.cs, Source/PuddingMemoryEngineTests/AutoDreamPreviewTests.cs, Source/PuddingPlatform.Persistence/Services/ChatHistoryService.cs, Source/PuddingPlatform/Services/ImportantMemoryService.cs, Source/PuddingPlatform.Maintenance/Services/RawSessionLogService.cs, Source/PuddingPlatformTests/Services/RawSessionLogServiceTests.cs, Source/PuddingRuntime/Services/ContextPipelineLayers.cs, Source/PuddingRuntime/Services/MemoryQualityFilter.cs, Source/PuddingRuntime/Services/SystemPromptBuilder.cs, Source/PuddingRuntime/Services/UserPreferenceService.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/AgentShelf.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/GrepMemoryTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/Handlers/BookHandler.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/Handlers/ChapterHandler.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/Handlers/DedupHandler.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/Handlers/GraphHandler.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/Handlers/ReferenceHandler.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/ManageMemoryTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/MemoryLibraryTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/MemoryToolArgs.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/SaveMemoryTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Memory/SavePreferenceTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Sessions/QuerySessionsTool.cs, Source/PuddingRuntime/Tools/BuiltIns/Sessions/QuerySessionLogsTool.cs, Source/PuddingRuntime/Tools/Platform/PuddingToolRegistry.cs, Source/PuddingRuntime/Tools/Legacy/SkillRuntime.cs, Source/PuddingRuntimeTests/Services/ContextPipelineSkillLayerTests.cs, Source/PuddingRuntimeTests/Services/ContextPipelineUserPreferencesLayerTests.cs, Source/PuddingRuntimeTests/Services/UserPreferenceServiceTests.cs, Source/PuddingRuntimeTests/Tools/MemoryToolsTests.cs, Source/PuddingRuntimeTests/Tools/QuerySessionLogsToolTests.cs, Source/PuddingRuntimeTests/Tools/SaveMemoryToolContractTests.cs]
slug: changelog-auto-dream-scoped-recall
draft: false
---

# 主智能体隔离召回与图书馆星标统一

- `Source/PuddingRuntime/Services/SystemPromptBuilder.cs` 与 `ContextPipelineLayers.cs` 共用召回指引，区分知识检索、原文核实、去重、更新和关联。去除仅按问题或工作区区分的记忆回退。
- `Source/PuddingMemoryEngine/Services/LibraryImportantMemoryService.cs` 和宿主注册统一到图书馆星标，摘要可独立编辑，不覆盖其他星标。运行时停用旧文件读写。
- `Source/PuddingRuntime/Tools/BuiltIns/Memory/AgentShelf.cs` 与图书馆、偏好、会话工具按运行身份限制检索和修改，拒绝跨智能体编号访问。搜索返回页面 ID，支持阅读正文和星标。显式共享内容保留共享语义。
- 隔离验证通过，记忆引擎 20 项、运行时与工具 245 项、平台及会话 61 项。包含同一工作区内两位智能体的同名书、同键偏好、私有内容、编辑、删除、星标与日志越权测试。未向外部模型发起付费对话，部署验收另记。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
