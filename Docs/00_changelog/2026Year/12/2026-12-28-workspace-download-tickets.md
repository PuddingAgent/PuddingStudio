---
title: 2026-12-28 工作区下载票据、媒体与目录打包
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "工作区文件支持短效下载、原生媒体取流、ZIP 目录预览和目录打包。"
categories: [docs, changelog]
tags: [deliverables, workspace, download, archive]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md, Docs/00_changelog/2026Year/12/2026-12-28-zip-directory-preview.md]
related_files: [Source/PuddingHost/Hosting/PuddingApplicationHost.cs, Source/PuddingPlatform.Api/Controllers/Api/WorkspaceFileApiController.cs, Source/PuddingPlatform.Api/Controllers/Api/WorkspaceFileApiController.Archive.cs, Source/PuddingPlatform.Api/Security/WorkspaceDownloadTickets.cs, Source/PuddingPlatform/Services/DeliverablePreview.cs, Source/PuddingPlatform/Services/Tasks/TaskDeliverableArchiveService.cs, Source/PuddingPlatform/Services/Tasks/TaskDeliverableManifestService.cs, Tests/Pudding.PluginsAndApi.IntegrationTests/WorkspaceAuthorizationTests.cs, Tests/Pudding.PluginsAndApi.IntegrationTests/WorkspaceAuthorizationTests.DownloadTickets.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/WorkspaceProjectBasePathTests.FileArchive.cs]
slug: changelog-2026-12-28-workspace-download-tickets
draft: false
---

# 2026-12-28 工作区下载票据、媒体与目录打包

工作区文件支持短效下载、原生媒体取流、ZIP 目录预览和目录打包。对应 #468_06，参见[升级方案](../../../12_features/2026-12-28-交付物管理与预览升级方案.md)与[独立组件验证](2026-12-28-zip-directory-preview.md)。

## 接口

- `Source/PuddingHost/Hosting/PuddingApplicationHost.cs` 注册 `Source/PuddingPlatform/Security/WorkspaceDownloadTickets.cs`。仅标记的 GET 下载路由按票据切换认证，保留控制器和工作区只读检查。签名使用进程内随机密钥与 HMAC-SHA256，绑定账号版本、工作区、路径摘要、根引用、文件大小、修改时间、下载方式和过期时间。缓存最多 4096 张，进程重启失效。HTTP 请求日志遇到票据时省略查询串。
- `Source/PuddingPlatform/Controllers/Api/WorkspaceFileApiController.cs` 在 `/api/workspaces/{workspaceId}/files` 下增加 `POST download-ticket`。用 Bearer 提交 `{path, rootId?, disposition?}`，获得 `{ticket, expiresIn: 60, disposition}`。直接使用同源 `GET download?ticket=…`，不可混传其他参数或认证头。单次兑换，只有已验证的内联媒体可凭首次响应设置的 HttpOnly、SameSite=Strict Cookie 在原期限内继续单段 Range 取流。过期后发起新请求需重新签发。原 Bearer 下载路径保持不变。
- `Source/PuddingPlatform/Services/DeliverablePreview.cs` 在 `GET preview?path=…&extended=true` 支持可选文件树 `rootId`，媒体返回 `kind=media` 和类型、MIME、大小，ZIP 返回 `kind=archive` 和条目数组 `content`、总数及截断标记。旧客户端仍得到 415 下载提示。
- `Source/PuddingPlatform/Controllers/Api/WorkspaceFileApiController.Archive.cs` 提供 `GET archive?path=…&rootId=…`。通过 `Source/PuddingPlatform/Services/Tasks/TaskDeliverableManifestService.cs` 的工作区上下文固定文件树根，`TaskDeliverableArchiveService.cs` 复用预检、并发配额与流式写出。文件树打包遇链接拒绝，任务清单保持原处理方式。更新平台、控制器、服务与宿主地图。

## 验证与范围

- 在干净的 `645ee02` 上复现授权测试要求所有路由返回 403，但合入的任务交付物控制器已隐藏资源存在性，返回 404。更新 `Tests/Pudding.PluginsAndApi.IntegrationTests/WorkspaceAuthorizationTests.cs`，只对此控制器断言 404 并检查响应脱敏。相邻 `WorkspaceAuthorizationTests.DownloadTickets.cs` 覆盖授权、票据、媒体和 ZIP 下载。运行 `dotnet test` 筛选 WorkspaceAuthorizationTests 通过 26/26。
- `Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/WorkspaceProjectBasePathTests.FileArchive.cs` 增加并发兑换、扩展预览、越界、链接和预算回归。运行 `dotnet test` 筛选 WorkspaceProjectBasePathTests、WorkspaceFileSearchTests、TaskDeliverablesTests 通过 52/52。PuddingApplicationHostCompositionTests 和 ApiBoundaryTests 通过 11/11。
- 隔离 Kestrel、SQLite 内存库和 Chromium 测试页实测 WAV 与 WebM 原生播放、拖动至 75%、HTTP 206 和 52 MiB 浏览器原生下载。仅签发携带登录身份，下载链接不含 JWT。
- `dotnet build PuddingAgentNetwork.slnx --no-restore` 隔离构建通过，最终增量 6 警告、0 错误。复用主树既有静态产物，`TestScripts/check-slnx-coverage.ps1` 通过。
- 按派单限制未改前端和版本号，未部署。产品界面的播放器、续签、ZIP 清单和目录按钮尚未接入，未执行产品内验收。
