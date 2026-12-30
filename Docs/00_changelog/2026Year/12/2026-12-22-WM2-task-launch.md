---
title: WM-2 建单直启专属负责人并在结案后回收
author: hyfree
date: 2026-12-22
last_reviewed: 2026-12-22
status: archived
description: "WM-2 建单直启专属负责人并在结案后回收"
categories: [docs, changelog]
tags: [tasks, wm2]
related_docs: [Docs/12_features/任务视图舰长驾驶台与施工队流水线演进规划-2026-12-21.md]
related_files: [Source/PuddingPlatform.Api/Controllers/Api/TaskController.Launch.cs, Source/PuddingPlatform/Services/Tasks/TaskLaunchService.cs, Source/PuddingPlatform/Services/Agents/TaskCrewReclaimer.cs]
slug: changelog-2026-12-22-wm2-task-launch
draft: false
---

# WM-2 建单直启专属负责人并在结案后回收

关联看板卡 805357e0926c488692fa5aa3383e00f4，设计 §6.1、§8 WM-2。

- `Source/PuddingPlatform/Controllers/Api/TaskController.Launch.cs` 提供 `POST /api/workspaces/{workspaceId}/tasks/launch`。传入 `title`、`workItemKind`、可选 `checklistItems`、`writeScopes` 等字段，返回 `task`、`agentId`、`sessionId`、`assignmentId` 和 `dispatchStatus`。201 表示消息系统已接收，202 表示指派已保存并等待调度，409 表示冲突或派发已无法继续。原建单接口仍创建待办。
- `Source/PuddingPlatform/Services/Tasks/TaskLaunchService.cs` 通过工作区写入身份建立验收清单、Ready 单据、任务型负责人和独立会话。复用通用助手模板，未导入时只读随包预设。派单事务提交前失败时按版本尝试取消和回收，提交后复用调度器准入、可靠投递和重试。子卡指派时首次继承队员目录也会匹配模块。
- `Source/PuddingPlatform/Services/AgentChat/ScopedChatGrants.cs` 使终态单据立即只读。`Source/PuddingPlatform/Services/Agents/TaskCrewReclaimer.cs` 每 5 秒对照已提交的招募、回收事件，停稳后冻结并保留历史。宿主在 `Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Platform.cs` 装配。
- 定向验证通过 RuntimePlatform 196 项、AgentWebApi 33 项、宿主组合 2 项。分别破坏负责人关联、写入冲突缓派、回收冻结、模块目录优先级后对应测试均失败，恢复后通过。
- 验证使用隔离测试宿主，覆盖 HTTP 到首轮执行命令。未调用真实大模型，未部署或重启。前端由并行任务负责。
