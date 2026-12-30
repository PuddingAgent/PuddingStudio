---
title: 2026-12-28 交付物下载与预览接入
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "工作区下载与预览共用一个路径入口，复核文件句柄后再读取。"
categories: [docs, changelog]
tags: [deliverables, workspace, preview]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md]
related_files: [Source/PuddingPlatform/Services/DeliverablePathResolver.cs, Source/PuddingPlatform.Api/Controllers/Api/WorkspaceFileApiController.cs, Source/PuddingPlatform/Services/DeliverablePreview.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/WorkspaceProjectBasePathTests.Deliverables.cs]
slug: changelog-2026-12-28-deliverables-download
draft: false
---

# 2026-12-28 交付物下载与预览接入

工作区下载与预览共用一个路径入口，复核文件句柄后再读取。 对应 #468_01，参见[交付物管理与预览升级方案](../../../12_features/2026-12-28-交付物管理与预览升级方案.md)。

- `Source/PuddingPlatform/Services/DeliverablePathResolver.cs` 与 `DeliverablePreview.Worktrees.cs` 统一处理项目根、托管根、已登记工作树和打开后句柄复核。带 `rootId` 的请求固定使用文件树当前根，换绑返回 409。同步调整 `WorkspaceFileBrowserFactory.cs`、`DeliverablePreview.Search.cs` 和代码地图，Office 仅供预览，禁止作为文本行段读取。
- `Source/PuddingPlatform/Controllers/Api/WorkspaceFileApiController.cs` 新增 `GET /api/workspaces/{workspaceId}/files/download`。支持 `path`、可选 `rootId`、`disposition=attachment|inline` 和 Range。仅允许文件头匹配的 PDF、指定图片及音视频内联，其他原件以二进制附件返回。默认 200 MiB，配置键 `Deliverables:MaxDownloadMiB` 允许正整数，上限 1024。超限返回 413。
- `Source/PuddingPlatform/Services/DeliverablePreview.cs` 通过纯组件提取 Office 文本，支持 CSV、TSV 和 JSON。415 只为已验证文件提供下载元数据，缺失文件返回 404。扩展 `Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/WorkspaceProjectBasePathTests*.cs`，使用 SQLite 内存库和 MVC 文件结果执行器验证。
- `dotnet test Tests/Pudding.RuntimePlatform.Tests` 筛选 `WorkspaceProjectBasePathTests` 和 `WorkspaceFileSearchTests`，通过 37/37。宿主装配 `PuddingApplicationHostCompositionTests` 通过 5/5，授权集成 `WorkspaceAuthorizationTests` 通过 21/21。首次组件提交门禁附带执行的 3 项索引测试缺少 TypeScript，在隔离目录用 pnpm 安装 5.9.3 后复测 3/3。
- 全解还原后为 ExitObserver 与 Computer.Worker 单独还原 `win-x64`，用 `PuddingAdminDistPath` 指向主树已有前端产物，`dotnet build PuddingAgentNetwork.slnx --no-restore` 在隔离目录通过，1309 警告、0 错误。未修改前端、版本号和任务模块，未部署。Windows 上验证，Linux 的句柄检查未在本轮实机执行。
- ZIP 异步输出修正后再次跑全解构建，1971 警告、0 错误。工作区、宿主和授权测试再次通过 37/37、5/5、21/21。
- 补充回归。旧暂存版本触发运行时整组回退测试，TRX 记录 7150 通过、9 失败。将可用 Python 加入测试进程路径后，在接入前保留的程序集和新程序集上定向复测 11 项，结果逐项相同，均为 7 通过、4 失败。Python、WSL 和终端输出用例复测通过。4 项 MobileAuthLimitTests 的 SQLite 内存库缺少 AppUsers 表，属于本卡范围外的既有失败，未改测试基线。
