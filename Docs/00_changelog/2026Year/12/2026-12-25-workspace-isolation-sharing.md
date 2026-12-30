---
title: 2026-12-25 隔离工作区成员访问并显式开启公司共享
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "接入并复核工作区权限和常驻主会话的修复，旧工作区只保存原共享级别，默认不向全公司开放。"
categories: [docs, changelog]
tags: [workspace, authorization, sharing]
related_docs: []
related_files: [Source/PuddingPlatform/Services/WorkspaceAccessQuery.cs, Source/PuddingPlatform/Services/WorkspaceSchemaBootstrapper.cs, Source/PuddingPlatform.Api/Controllers/Api/WorkspaceApiController.cs, Source/PuddingPlatform.Api/Controllers/Api/WorkspaceRouteAuthorizationFilter.cs, Source/PuddingPlatform/Services/AgentChat/AgentMainSessionResolver.cs, Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/WorkspaceMainSessionTests.cs]
slug: changelog-2026-12-25-workspace-isolation-sharing
draft: false
---

# 2026-12-25 隔离工作区成员访问并显式开启公司共享

接入并复核工作区权限和常驻主会话的修复，旧工作区只保存原共享级别，默认不向全公司开放。 关联用户反馈的预置头像加载与工作区访问问题。

## 改动

- `Source/PuddingPlatform/Services/WorkspaceAccessQuery.cs` 工作区列表、成员、智能体及资源归属使用相同授权规则，显式权限优先。
- `Source/PuddingPlatform/Services/WorkspaceSchemaBootstrapper.cs` 按既有 SQLite 启动流程补充共享开关，关闭时公司权限不参与计算。
- `Source/PuddingPlatform/Controllers/Api/WorkspaceApiController.cs` 允许工作区管理者维护成员，仅系统管理员可变更全公司共享。
- `Source/PuddingPlatform/Controllers/Api/WorkspaceRouteAuthorizationFilter.cs` 按请求和实际资源校验权限，防止跨工作区访问。
- `Source/PuddingPlatform/Services/AgentChat/AgentMainSessionResolver.cs` 授权成员可打开常驻智能体主线并读取历史，任务对话仍按独立权限检查。
- `Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/WorkspaceMainSessionTests.cs` 隔离数据还原同一团队下两个工作区、团队外账号单独授权及管理者创建的主线。

## 验证

按本地后端分支 bc413f3、a925d00 的范围集成，沿用当前宿主身份验证设置。工作区权限 16 项、会话与事件 76 项、运行时和数据访问 129 项、宿主装配与本机能力 15 项通过，共 236 项。补查目标步骤接口、隔离构建的 MCP 测试服务和工作流，分别重跑 6 项及 3 项通过。包括旧表升级、拒绝越权共享、显式启用、关闭后收回、只读与发送、跨区访问及任务会话隔离。

## 后续

未使用真实用户凭据，部署及浏览器验证另记。对应任务卡 d700bc4d 和本次用户对公司共享开关的补充要求。
