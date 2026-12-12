---
title: 在记忆页回看 AutoDream 原文与编目轨迹
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "在记忆页回看 AutoDream 原文与编目轨迹"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingPlatformAdmin/package.json, Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.tsx, Source/PuddingPlatformAdmin/src/pages/memory-library/Notebook.test.tsx, Source/PuddingPlatformAdmin/src/pages/memory-library/components/MemoryMaterials.tsx, Source/PuddingPlatformAdmin/src/pages/memory-library/components/MemoryPageEditor.tsx, Source/PuddingPlatformAdmin/src/pages/memory-library/components/MemoryPageTree.tsx]
slug: changelog-auto-dream-materials
draft: false
---

# 在记忆页回看 AutoDream 原文与编目轨迹

- `Source/PuddingPlatformAdmin/src/pages/memory-library/components/MemoryMaterials.tsx` 在阅读状态提供当前页来源、全库原文搜索与分页浏览。编号目录简写页号，正文与悬停保留完整馆藏编号。
- `Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.tsx` 单独展示编目批次、归档原文数、提取结论数与轨迹。前端升至 6.45.0。
- 验证通过，pnpm run tsc 无错误，管理入口、记忆图书馆、AutoDream 等 5 组 Jest 共 21 项通过。部署及浏览器验收另记。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
