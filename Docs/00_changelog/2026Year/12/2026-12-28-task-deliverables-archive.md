---
title: 2026-12-28 任务交付物清单与 ZIP 归档
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "按当前任务与读权限聚合交付物，按清单选项预检并流式导出 ZIP。"
categories: [docs, changelog]
tags: [tasks, deliverables, archive]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md]
related_files: [Source/PuddingPlatform/Services/Tasks/TaskDeliverableManifestService.cs, Source/PuddingPlatform/Services/Tasks/TaskDeliverableArchiveService.cs, Source/PuddingPlatform.Api/Controllers/Api/TaskController.Deliverables.cs, Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/TaskDeliverablesTests.cs]
slug: changelog-2026-12-28-task-deliverables-archive
draft: false
---

# 2026-12-28 任务交付物清单与 ZIP 归档

按当前任务与读权限聚合交付物，按清单选项预检并流式导出 ZIP。对应 [交付物管理与预览升级方案 §4、§5](../../../12_features/2026-12-28-交付物管理与预览升级方案.md) 和 #468_03（625cc85147774b6aa58b01c37c2ffef7），基线 `84542e1`。

## 改动

- `Source/PuddingPlatform/Controllers/Api/TaskController.Deliverables.cs` 在既有任务 URL 下新增 GET manifest 与 POST archive。MVC 会同时运行类级和方法级过滤器，故单设 TaskDeliverablesController，两层鉴权均声明只读，保留原任务命令的写权限要求。
- `Source/PuddingPlatform/Services/Tasks/TaskDeliverableManifestService.cs` 聚合最新或全部交付、讨论附件、路径、外链和有效验收证据。复用签名读取权限和路径校验，限制本地候选数为 100。非主根文件若无法通过相对路径指向原件，只允许按清单编号打包。
- `Source/PuddingPlatform/Services/Tasks/TaskDeliverableArchiveService.cs` 重新核对可见条目，限制目录、文件、字节及并发。按需重开文件句柄、只读 SQLite 附件流并分段生成可选摘要。ZIP 写入和最终条目名校验复用 DeliverableZipBuilder。
- `Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/Tasks/TaskDeliverablesTests.cs` 在隔离 SQLite、临时工作区和 Kestrel 上验证路由、权限、清单与归档。

## 验证与范围

- `dotnet test Tests/Pudding.RuntimePlatform.Tests/Pudding.RuntimePlatform.Tests.csproj --artifacts-path .work/468-03/84542e1/artifacts --no-restore -p:CollectCoverage=false -m:4 --nologo --filter 'FullyQualifiedName~TaskDeliverablesTests|FullyQualifiedName~WorkspaceProjectBasePathTests|FullyQualifiedName~TaskControllerTests|FullyQualifiedName~TaskGateWorkerTests.SameAuthorConcurrentCards'` 通过 155/155，含本卡新增 12 项。范围包括只读成员、工作区和任务隔离、签名证据、越界脱敏、目录联接、中文解压、超限与限流。
- 未修改前端、版本号、既有预览或验收读取器。未部署或执行产品内验收。本次无数据库结构或配置变更，回退时可撤销本次提交。
