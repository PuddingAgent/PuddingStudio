---
title: Auto-Dream 工作区只读预览
author: hyfree
date: 2026-12-11
last_reviewed: 2026-12-11
status: archived
description: "Auto-Dream 提供按当前工作区预览候选操作的工具入口。"
categories: [docs, changelog]
tags: [memory, studio, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs, Source/PuddingRuntime/Tools/BuiltIns/Management/SubconsciousTriggerTool.cs]
slug: changelog-auto-dream-workspace-preview
draft: false
---

# Auto-Dream 工作区只读预览

[记忆引擎](../../../../Source/PuddingMemoryEngine/Services/SubconsciousOrchestrator.cs)在同一工作区快照上校验候选操作、合并来源、重复目标和删除条件。正式执行和预览复用这套校验。[工具入口](../../../../Source/PuddingRuntime/Tools/BuiltIns/Management/SubconsciousTriggerTool.cs)支持 `{"action":"auto_dream","dryRun":true}`，返回书名、现态、章节数、合并来源和零执行计数。显式指定其他工作区或其他管线会被拒绝。

独立引擎测试 1 项通过，使用只允许读取的记忆库。Runtime 工具及记忆策略测试 15 项通过。事件触发、界面展示、按项应用和撤销见[施工清单](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。

扩大到提交钩子选中的记忆测试后，97 项中 96 项通过。`ContextPipeline_ShouldTriggerGentleCompaction` 的失败与[已登记的历史基线](../../../../TestScripts/staged-test-baseline.json)相符。原生 VSTest 还在执行断言前因 Windows 拒绝访问父进程退出。按已批准的例外，以独立 Microsoft.Testing.Platform 的实际执行结果提交。
