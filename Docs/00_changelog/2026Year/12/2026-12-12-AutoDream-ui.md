---
title: 在聊天状态栏展示 AutoDream 进度与记忆审阅面板
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "在聊天状态栏展示 AutoDream 进度与记忆审阅面板"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingPlatformAdmin/package.json, Source/PuddingPlatformAdmin/src/pages/chat/components/IntentConsole.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/ChatMain.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.test.tsx]
slug: changelog-auto-dream-ui
draft: false
---

# 在聊天状态栏展示 AutoDream 进度与记忆审阅面板

- 前端版本升至 6.39.0。ChatMain 与 IntentConsole 将当前智能体、工作区和会话传给 AutoDreamStatus，在上下文用量旁显示整理状态和待确认提示。
- 管理员点击图标打开「记忆成长」。可查看整理来源、证据、前后差异、排队和历史，发起会话或深度整理，逐项应用、忽略、撤销及反馈准确度。
- 验证通过。AutoDreamStatus、ChatMain、InputArea 共 3 套 31 项测试（含普通用户不加载记录和并发冲突后刷新），pnpm run tsc 和 pnpm run build 均通过。
- 桌面部署与对照前端版本待验。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
