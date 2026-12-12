---
title: 自动执行记忆整理并持久化每次运行的轨迹
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "自动执行记忆整理并持久化每次运行的轨迹"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingMemoryEngine/Data/DreamLedger.cs, Source/PuddingMemoryEngine/Data/MemoryLibraryDbContext.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Execution.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Decisions.cs, Source/PuddingMemoryEngine/code_map.md, Source/PuddingMemoryEngineTests/AutoDreamPreviewTests.cs]
slug: changelog-auto-dream-automatic
draft: false
---

# 自动执行记忆整理并持久化每次运行的轨迹

- 正式运行会自动执行校验通过的变更，按请求键和操作幂等重放，无来源的归档不执行。保持试运行只读、保护内容与并发校验。运行和分步事件写入 DreamRuns 与 DreamSteps，日志只含编号、阶段、耗时和计数。
- 深度整理按 SQLite 行游标每批 256 条检查当前范围的全部有效章节，跳过向量和大段原文。每轮本地处理最多 32 条同书精确重复和 32 条同条消息来源关联，指纹缓存每 10 万个不同键清空。模型仍按最多 24 个章节轮换。模型不可用时支持纯本地模式。
- 独立引擎测试 15 项通过。使用 SQLite 在线备份的 1,142,824,960 字节记忆库运行真实扫描和写入，5 个归属共扫描 12,797 条有效记忆，发现 23 条正文重复，保护规则保留原文，自动创建 9 条同源关系。第二轮耗时 2,118 ms，进程峰值约 139 MiB。模型使用空响应替身，数据未外发。未测付费模型实际质量。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
