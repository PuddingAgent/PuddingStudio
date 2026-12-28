---
title: 2026-12-28 Studio 只读 Git 与交付审阅
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "从文件抽屉查看工作树，从任务卡进入锁定交付，按原始行号在任务讨论中保存批注。"
categories: [docs, changelog]
tags: [studio, git, monaco]
related_docs: [Docs/07_architecture/工作区Git只读接口.md]
related_files: [Source/PuddingPlatformAdmin/src/components/git/GitView.tsx, Source/PuddingPlatformAdmin/src/pages/chat/studio/FileDrawer.tsx, Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskCard.tsx]
slug: changelog-2026-12-28-studio-git-diff
draft: false
---

# 2026-12-28 Studio 只读 Git 与交付审阅

## 改动

#444_05 在分支 `feat/444-05-studio-git-diff` 上基于 `c72258b` 接入[工作区 Git 只读接口](../../../07_architecture/工作区Git只读接口.md)。以下路径相对 `Source/PuddingPlatformAdmin/`。

- `src/pages/chat/studio/FileDrawer.tsx` 和 `src/components/git/WorkingTree.tsx` 提供任务工作树、分支、执行者和占用状态，按文件查看已暂存、未暂存或未跟踪的改动。历史翻页固定起始提交，支持单次提交与本地分支对比。
- `src/pages/workspace-tasks/TaskCard.tsx`、`TaskDetailsDrawer.tsx` 和 `src/pages/chat/studio/TaskRoomHeader.tsx` 共用 `src/components/git/GitButton.tsx`。按点击时的交付编号或轮次定位，缺失时明确提示。跨轮比较只向冻结接口提交前次交付编号。
- `package.json`、`pnpm-lock.yaml` 与 `config/config.ts` 引入本地 Monaco、加载器与统一补丁解析库。`src/components/git/DiffView.tsx` 按文件和片段并排显示服务端提供的内容。`LineNotes.tsx` 在用户保存时，将交付编号、轮次、相对路径、比较侧与真实行段写入普通讨论，不附带代码、物理路径或提及。
- `src/components/git/GitRead.tsx` 只展示和复制响应中授权的路径。任务信息、执行历史、侧栏与冲突摘要只显示工作树名称。同步更新前端源码、Studio 和任务页地图。

## 验证

- `pnpm jest --maxWorkers=3` 374 个套件、3,474 项全部通过。Jest 提示退出延迟，最终退出码为 0。定向回归 5 个套件共 21 项通过，覆盖缺少工作区编号、冻结轮次选择、批注存取、权限、延迟响应、分支与分页。
- `pnpm run tsc`（含 `check-chat-boundaries.cjs`）、`pnpm exec biome lint --diagnostic-level=error`（23 个文件）、`pnpm exec biome check src/components/git --diagnostic-level=error` 均通过。
- `pnpm run build` 含 `check-chat-bundle-budget.cjs` 通过，Chat 入口 316,029 字节，限额 507,904 字节。Monaco 使用本机静态资源，按需加载。
- `pnpm run lint:ui-copy` 退出 1。将基线 `c72258b` 的扫描结果与本分支逐条对照，均为 47 条，差异 0 条。
- Chromium 隔离组件测试使用模拟接口与构建产物中的 Monaco，核对并排只读、行号、批注、跨轮比较、工作树定位、剪贴板和关闭后模型释放。第二组覆盖多片段、删除文件、二进制提示、隐藏未授权路径和 412 像素窄屏。
- 文档格式、站内链接及三份代码地图检查通过。代码地图有 13 项非阻断提醒。

## 未完成与影响

按卡面保留前端版本号，未修改后端，未部署。真实账号权限和产品内联调留给集成验收。批注沿用任务讨论的可见范围。
