---
title: WM-2 拆单按写入范围匹配模块
author: hyfree
date: 2026-12-22
last_reviewed: 2026-12-22
status: archived
description: "WM-2 拆单按写入范围匹配模块"
categories: [docs, changelog]
tags: [tasks, wm2]
related_docs: [Docs/12_features/任务视图舰长驾驶台与施工队流水线演进规划-2026-12-21.md]
related_files: [Source/PuddingPlatform/Services/Tasks/TaskModuleStore.cs, Source/PuddingRuntime/Services/TaskTools/ManageTasksTool.cs]
slug: changelog-2026-12-22-wm2-module-scopes
draft: false
---

# WM-2 拆单按写入范围匹配模块

关联看板卡 805357e0926c488692fa5aa3383e00f4，设计 §6.1、§8 WM-2。

- `Source/PuddingRuntime/Services/TaskTools/ManageTasksTool.cs` 与 `Source/PuddingPlatform/Controllers/External/V1/ExternalTaskController.cs` 在建单时接收写入路径，支持带父卡创建子任务。
- `Source/PuddingPlatform/Services/Tasks/SqliteWorkspaceTaskStore.cs` 建单时复用写入路径规范化。在同一工作区按目录边界匹配，优先显式模块，自动匹配要求覆盖全部路径，得分并列时留空。已有卡不自动改归属。
- RuntimePlatform 中模块树、管理工具字段、层级及写入计划筛选共 26 项通过。直启及结案回收另片交付。
