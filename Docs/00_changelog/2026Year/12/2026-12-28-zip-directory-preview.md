---
title: 2026-12-28 ZIP 目录预览组件
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "只读取 ZIP 中央目录，限制实际读取的元数据和展示条数。"
categories: [docs, changelog]
tags: [deliverables, zip, preview]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md]
related_files: [Source/PuddingDeliverables/DeliverableZipPreview.cs, Source/PuddingDeliverables/DeliverableLimits.cs, Tests/Pudding.Components.Tests/PuddingDeliverables/DeliverableZipPreviewTests.cs]
slug: changelog-2026-12-28-zip-directory-preview
draft: false
---

# 2026-12-28 ZIP 目录预览组件

只读取 ZIP 中央目录，限制实际读取的元数据和展示条数。对应 #468_06 和[交付物管理与预览升级方案](../../../12_features/2026-12-28-交付物管理与预览升级方案.md)。

- `Source/PuddingDeliverables/DeliverableZipPreview.cs` 通过 BCL 读取名称、原始大小与压缩大小，禁止打开条目。预算写入同目录 `DeliverableLimits.cs`，最多 5000 条，展示前 200 条，目录读取含尾记录搜索限 4 MiB。更新组件地图。
- `Tests/Pudding.Components.Tests/PuddingDeliverables/DeliverableZipPreviewTests.cs` 覆盖损坏本地头仍能列目录、数量和读取量限制、取消和损坏文件。运行 `dotnet test Tests/Pudding.Components.Tests --filter TestCategory=Component.PuddingDeliverables` 通过 16/16，含生产依赖闭包检查。组件无宿主引用。
- 此步未接入平台，后续由工作区文件 API 调用。未部署。
