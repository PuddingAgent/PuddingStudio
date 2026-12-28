---
title: 2026-12-28 工作区音视频播放、ZIP 清单和目录打包下载
author: hyfree
date: 2026-12-28
last_reviewed: 2026-12-28
status: archived
description: "预览抽屉与工作台共用原生媒体播放和只读 ZIP 清单，文件树支持打包下载目录。"
categories: [docs, changelog]
tags: [workspace, deliverables, preview, download]
related_docs: [Docs/12_features/2026-12-28-交付物管理与预览升级方案.md, Docs/00_changelog/2026Year/12/2026-12-28-workspace-download-tickets.md]
related_files: [Source/PuddingPlatformAdmin/src/components/tasks/TaskDeliverableManifestPanel.tsx, Source/PuddingPlatformAdmin/src/components/tasks/TaskDeliverableManifestPanel.test.tsx, Source/PuddingPlatformAdmin/src/pages/chat/documents/DeliverableProvider.tsx, Source/PuddingPlatformAdmin/src/pages/chat/documents/DeliverableProvider.test.tsx, Source/PuddingPlatformAdmin/src/pages/chat/documents/MediaPlayer.tsx, Source/PuddingPlatformAdmin/src/pages/chat/documents/PreviewContent.tsx, Source/PuddingPlatformAdmin/src/pages/chat/documents/deliverableLinks.ts, Source/PuddingPlatformAdmin/src/pages/chat/documents/downloadFile.ts, Source/PuddingPlatformAdmin/src/pages/chat/documents/preview.styles.ts, Source/PuddingPlatformAdmin/src/pages/chat/documents/previewFile.ts, Source/PuddingPlatformAdmin/src/pages/chat/documents/previewFile.test.ts, Source/PuddingPlatformAdmin/src/pages/chat/studio/FileDrawer.tsx, Source/PuddingPlatformAdmin/src/pages/chat/studio/FileReferences.test.tsx]
slug: changelog-2026-12-28-workspace-media-zip-ui
draft: false
---

# 2026-12-28 工作区音视频播放、ZIP 清单和目录打包下载

预览抽屉与工作台共用原生媒体播放和只读 ZIP 清单，文件树支持打包下载目录。对应 #468_07，基于 `040e038`，参见[交付物升级方案](../../../12_features/2026-12-28-交付物管理与预览升级方案.md)及 [#468_06 接口说明](2026-12-28-workspace-download-tickets.md)。

## 改动

以下路径相对于 `Source/PuddingPlatformAdmin/src/`。

- `pages/chat/documents/previewFile.ts` 校验扩展预览数据。`MediaPlayer.tsx` 请求内联票据，播放地址仅带短效票据。取流失败且票据已过期时重新取票并恢复进度。取票失败、服务端仅允许附件或浏览器无法播放时，可重试或下载原件。
- 同目录 `PreviewContent.tsx`、`preview.styles.ts` 将 ZIP 条目名按纯文本展示，列出原大小、压缩后大小及截断提示。条目无链接，下载仅针对整个包。`deliverableLinks.ts` 补齐媒体路径后缀。
- `components/tasks/TaskDeliverableManifestPanel.tsx` 为有原件下载路径的可用工作区媒体和 ZIP 补充预览入口。`pages/chat/documents/DeliverableProvider.tsx` 传递目录根标识，预览、取票和下载复用同一根。
- `pages/chat/studio/FileDrawer.tsx` 和 `pages/chat/documents/downloadFile.ts` 在目录行按路径及根标识请求打包，沿用单文件的鉴权与中文文件名处理。并发繁忙时提示稍后重试。

## 验证与范围

- `pnpm jest --maxWorkers=3 --silent` 全量运行，附加本地用例进度记录脚本，373 套 3,484/3,484 通过。`pnpm jest --runInBand --silent --runTestsByPath` 覆盖 DeliverableProvider、previewFile、FileReferences、TaskDeliverableManifestPanel 和 SearchPanel，5 套 115/115 通过。Jest 提示退出延迟后正常退出。
- `pnpm run tsc`、`node scripts/check-chat-boundaries.cjs` 通过。`pnpm exec biome check` 检查 13 个前端文件，0 错误，既有非空断言 6 条警告、字符串拼接 2 条提示。`pnpm run lint:ui-copy` 全局退出 1，基线与本次相同的 47 条告警均在本卡文件之外。
- `pnpm run build` 含 `check-chat-bundle-budget.cjs` 通过，Chat 路由 315,842 字节，上限 507,904 字节。
- 隔离 Chromium 配合模拟接口验证构建后的独立预览页。WAV、WebM 均收到 HTTP 206 并定位至 75% 继续播放。模拟过期后 WAV 在第 57 秒续签，并分别保持暂停和播放。取票失败退回下载卡。1280 和 360 像素宽度下，ZIP 清单不溢出，独立挂载的 FileDrawer 在 429 后重试，下载中文文件名及字节均与样本一致。
- `py -X utf8 Tools/Docs/front_matter.py --check` 和 `py -X utf8 Tools/Docs/check_md_links.py` 检查 2,791 份文档。新工作树按锁定版本初始化本地参考子模块后，格式错误、失效目标和失效锚点均为 0。
- 按卡片范围未改后端、未升前端版本，未部署，未在运行中的产品上联调。
