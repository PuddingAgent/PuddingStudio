---
title: 统一管理后台与对话界面并增加 AutoDream 管理页
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "统一管理后台与对话界面并增加 AutoDream 管理页"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingPlatformAdmin/package.json, Source/PuddingPlatformAdmin/config/routes.ts, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/index.tsx, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/AdminFrame.tsx, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/StudioMark.tsx, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/menuIcons.ts, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/navigation.ts, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/navigation.test.ts, Source/PuddingPlatformAdmin/src/layouts/AdminLayout/studioAdmin.less, Source/PuddingPlatformAdmin/src/layouts/studioSurface.less, Source/PuddingPlatformAdmin/src/pages/home/styles.ts, Source/PuddingPlatformAdmin/src/pages/workspace/index.tsx, Source/PuddingPlatformAdmin/src/pages/workspace/styles.ts, Source/PuddingPlatformAdmin/src/pages/chat/studio/studio.less, Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.tsx, Source/PuddingPlatformAdmin/src/pages/chat/components/AutoDreamStatus.test.tsx, Source/PuddingPlatformAdmin/src/pages/memory-library/index.tsx, Source/PuddingPlatformAdmin/src/pages/memory-library/styles.less, Source/PuddingPlatformAdmin/src/pages/memory-library/components/MemoryPageEditor.tsx, Source/PuddingPlatformAdmin/src/utils/adminRoutes.test.ts, Source/PuddingPlatformAdmin/src/locales/bn-BD/menu.ts, Source/PuddingPlatformAdmin/src/locales/en-US/menu.ts, Source/PuddingPlatformAdmin/src/locales/fa-IR/menu.ts, Source/PuddingPlatformAdmin/src/locales/id-ID/menu.ts, Source/PuddingPlatformAdmin/src/locales/ja-JP/menu.ts, Source/PuddingPlatformAdmin/src/locales/pt-BR/menu.ts, Source/PuddingPlatformAdmin/src/locales/zh-TW/menu.ts, Source/PuddingPlatformAdmin/src/locales/zh-CN/menu.ts]
slug: changelog-auto-dream-admin
draft: false
---

# 统一管理后台与对话界面并增加 AutoDream 管理页

- 前端版本 6.41.0。AdminLayout 在管理路由共用可搜索的分组导航、侧栏收展、小屏抽屉及 Chat 主题切换、帮助、用户菜单。保留原有路由和页面上下文，独立工作区列表复用同一配色。
- 从 Chat 提取明暗主题和侧栏尺寸，管理页统一表格、卡片、表单、弹窗、抽屉和页面间距。调整首页和图书馆，补齐管理菜单图标和翻译，窄屏按可用宽度调整目录与阅读区。
- 后台新增 AutoDream 页面，Chat 可直达同一智能体，和图书馆互相切换保留工作区及智能体。两处共用审阅逻辑，切换范围时丢弃过期列表响应。
- 验证通过。导航覆盖、菜单路由、主题和记忆审阅 4 套 19 项，TypeScript 检查、前端生产构建和包体积门禁均通过。部署与页面实测另记。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
