---
title: 2026-12-28 交付物独立组件
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "新增仅使用 .NET 基础类库的交付物组件。"
categories: [docs, changelog]
tags: [deliverables, workspace, preview]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md]
related_files: [Source/PuddingDeliverables/PuddingDeliverables.csproj, Tests/Pudding.Components.Tests/Pudding.Components.Tests.csproj, PuddingAgentNetwork.slnx]
slug: changelog-2026-12-28-deliverables-component
draft: false
---

# 2026-12-28 交付物独立组件

新增仅使用 .NET 基础类库的交付物组件。 对应 #468_01，参见[交付物管理与预览升级方案](../../../12_features/2026-12-28-交付物管理与预览升级方案.md)。

- 在 `Source/PuddingDeliverables/` 实现文件分类、MIME 与媒体头匹配、OOXML 有界提取、路径候选抽取和 UTF-8 ZIP 写入。在 `Tests/Pudding.Components.Tests/PuddingDeliverables/` 增加测试。同步项目引用、代码地图和 `PuddingAgentNetwork.slnx`。
- 接入前执行 `dotnet build Source/PuddingDeliverables`，0 警告、0 错误。执行 `dotnet test Tests/Pudding.Components.Tests`，筛选 `Component.PuddingDeliverables` 通过 12/12，离线整组通过 2668、跳过 9、失败 0。额外注入项目引用时编译期门禁按预期拒绝。执行 `pwsh -File TestScripts/check-slnx-coverage.ps1` 通过。
- 平台鉴权、路径与句柄检查由调用方负责。下载、预览接入和全解构建留到同卡平台阶段，未部署。
- 补充验证发现 .NET 10 的 ZIP 条目关闭时可能同步写入。用 512 KiB 有界缓冲承接压缩输出，每个 64 KiB 输入块、条目和中央目录完成后异步写入目标流。仅异步、不可定位的输出流实测两个同名中文文件各 999999 字节可解压，500 个最长中文名条目测试通过。最终组件 13/13，G1 离线整组 2669 通过、9 跳过、0 失败。
