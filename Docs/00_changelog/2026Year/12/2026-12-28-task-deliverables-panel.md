---
title: 2026-12-28 任务交付物清单与批量下载
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "Studio 和看板共用交付物清单，支持切换交付范围、预览原件、浏览目录和下载 ZIP。"
categories: [docs, changelog]
tags: [tasks, deliverables, frontend]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md]
related_files: [Source/PuddingPlatformAdmin/src/components/tasks/taskDeliverablesApi.ts, Source/PuddingPlatformAdmin/src/components/tasks/TaskDeliverableManifestPanel.tsx, Source/PuddingPlatformAdmin/src/components/tasks/TaskDeliverableManifestPanel.test.tsx, Source/PuddingPlatformAdmin/src/pages/chat/studio/TaskDelivery.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskDetailsDrawer.tsx]
slug: changelog-2026-12-28-task-deliverables-panel
draft: false
---

# 2026-12-28 任务交付物清单与批量下载

Studio 和看板共用交付物清单，支持切换交付范围、预览原件、浏览目录和下载 ZIP。对应 #468_05（46fa9fe8e3c44af8bb87eaf9573738f8），基线 `f27afe9`，见[交付物管理与预览升级方案](../../../12_features/2026-12-28-交付物管理与预览升级方案.md)。

## 改动

以下路径相对 `Source/PuddingPlatformAdmin/src/`。

- `components/tasks/taskDeliverablesApi.ts` 核对清单所属任务、工作区和范围，用清单编号请求 ZIP，并保留中文文件名。
- `components/tasks/TaskDeliverableManifestPanel.tsx` 展示交付结论、文件、附件、目录和外链。未勾选时打包可用材料和结论，勾选时仅打包所选文件、附件和目录。缺失、不可访问的条目灰显，没有单文件下载目标的原件只能按编号打包。
- `pages/chat/studio/TaskDelivery.tsx` 和 `pages/workspace-tasks/TaskDetailsDrawer.tsx` 在验收单后挂载面板，复用预览抽屉。Studio 还可打开工作区文件抽屉。
- `components/tasks/TaskDeliverableManifestPanel.test.tsx` 覆盖渲染、操作、过期响应、空态和失败重试。

## 验证与遗留

- `pnpm exec jest --maxWorkers=2 src/components/tasks src/pages/chat/documents src/pages/chat/studio src/pages/workspace-tasks` 通过 44 个套件、516 个用例。末次定向复测 5 个套件、73 个用例通过，含面板 10 个用例。Jest 报退出延迟后正常结束。
- `pnpm run tsc` 和 `pnpm run build` 通过，Chat 路由 314606 字节，同步脚本 1431453 字节。新增 3 个文件通过 Biome 检查。
- 隔离 Chromium 以模拟接口检查 360 和 780 像素宽度，目录展开、抽屉预览、文件和 ZIP 中文下载名均通过。
- `pnpm run lint:ui-copy` 全局仍有 51 条既有问题，与基线逐项相同，本卡 0 条。按任务要求未修改后端或版本号，未部署，未验证产品环境的真实下载。
