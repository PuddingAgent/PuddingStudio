---
title: 长期记忆过滤终端流水并验证写入后召回
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "长期记忆过滤终端流水并验证写入后召回"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingMemoryEngine/Data/MemoryLibrary.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.cs, Source/PuddingMemoryEngine/Services/AutoDreamService.Execution.cs, Source/PuddingMemoryEngineTests/AutoDreamPreviewTests.cs, Source/PuddingRuntime/Services/Background/SubconsciousWorkerService.cs, Source/PuddingRuntime/Services/AgentExecutionService.cs, Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs]
slug: changelog-auto-dream-quality
draft: false
---

# 长期记忆过滤终端流水并验证写入后召回

停止每轮重复保存已结束的命令。按专用标题、内容前缀和重要性识别旧流水，默认检索、向量排名和整理前排除，原记录保留。收紧会话提取范围，模型配置不可用时仅处理明确的记忆要求或本地整理。

隔离构建与 17 项整理和检索测试通过。约 1.14 GB 记忆库在线备份内 5 个智能体原有 12,797 条，过滤 11,547 条旧终端记录后扫描 1,250 条，用时 817 ms，发现 20 个重复候选，本次无新增变更。模型为模拟响应，未运行线上模型全量整理。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
