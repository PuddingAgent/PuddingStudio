---
title: 2026-12-24 WaveA 内置队员任务工具与工作树回收
author: hyfree
date: 2026-12-24
last_reviewed: 2026-12-30
status: archived
description: "为内置执行队员提供单卡工具，限制通用终端，按独立作用域释放工作树。"
categories: [docs, changelog]
tags: [studio, crew, tasks, worktree]
related_docs: [Docs/06_config/内置任务队员工具.md, Docs/00_changelog/2026Year/12/2026-12-24-EFF-5-交付预检编排.md]
related_files: [Source/PuddingPlatform/Services/Studio/BuiltInCrewTools.cs, Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs, Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs, Source/PuddingPlatform/Services/Tasks/TaskCommentTool.cs, Source/PuddingPlatform/Services/Tasks/TaskAgentCommandService.cs, Source/PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs, Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs, Source/PuddingRuntime/Services/TaskTools/TaskGetTool.cs, Source/PuddingRuntime/Services/TaskTools/TaskToolModels.cs, Tests/PuddingHost.Tests/CrewTaskToolTests.cs, Tests/PuddingHost.Tests/Hosting/PuddingApplicationHostCompositionTests.cs]
slug: changelog-2026-12-24-wavea-crew-task-tools
draft: false
---

# 2026-12-24 WaveA 内置队员任务工具与工作树回收

关联任务 `7c3829d465e748018b228c3289bb2387`、P3-5 和 [EFF-5 独立复审](2026-12-24-EFF-5-交付预检编排.md)。

## 改动

- [内置回合权限](../../../../Source/PuddingPlatform/Services/Studio/BuiltInCrewTools.cs)补齐查卡、认领、留言和更新工具，排除独立验收员。[CLI 创建回执](../../../../Source/PuddingPlatform/Services/Studio/StudioChatHubTurn.cs)和内置创建工具说明提示通用终端限制。见[队员使用说明](../../../06_config/内置任务队员工具.md)与[宿主服务地图](../../../../Source/PuddingHost/Services/code_map.md)。
- [任务模块注册](../../../../Source/PuddingPlatform/Services/Tasks/TaskGateWorker.cs)按上下文提供[留言工具](../../../../Source/PuddingPlatform/Services/Tasks/TaskCommentTool.cs)，复用[讨论事务](../../../../Source/PuddingPlatform.Persistence/Services/Tasks/TaskDiscussionService.cs)核对指派和重复调用。[命令服务](../../../../Source/PuddingPlatform/Services/Tasks/TaskAgentCommandService.cs)、[查卡](../../../../Source/PuddingRuntime/Services/TaskTools/TaskGetTool.cs)和[认领与更新校验](../../../../Source/PuddingRuntime/Services/TaskTools/TaskToolModels.cs)复核当前身份、任务和指派。
- [运行时桥](../../../../Source/PuddingPlatform/Services/Studio/StudioCliRuntime.cs)在普通 CLI 和派单两条回收路径中按需新建异步作用域，保留原工作树清理条件。

## 验证和限制

- `dotnet build Source/PuddingHost/PuddingHost.csproj` 0 错误。Host 定向 22/22，覆盖[队员行为](../../../../Tests/PuddingHost.Tests/CrewTaskToolTests.cs)、[实际注册表](../../../../Tests/PuddingHost.Tests/Hosting/PuddingApplicationHostCompositionTests.cs)和 CLI 审批。RuntimePlatform 定向 69/69，覆盖任务工具、队员指派及 EFF-5 预检。扩展回归 256/256，含任务分派、讨论、层级、工作树及交付检查等，与定向集有重叠。
- 全部 2630 份文档通过 Front Matter 和链接检查，服务地图检查无错误。
- 生产代码变异分别去除绑定检查、允许验收员、放开 Shell、遗漏释放作用域，对应 1、1、4、1 个失败。逐组复原后全部通过。
- 内置任意命令进程尚无逐路径写入隔离，采用任务书允许的关闭与提示方案。内置管理者在调用前看到说明，CLI 管理者在创建回执看到提示。未部署、未执行真实模型会话。未改模板、数据库结构和存量清单。回退本次代码并重新部署即可恢复原行为。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
