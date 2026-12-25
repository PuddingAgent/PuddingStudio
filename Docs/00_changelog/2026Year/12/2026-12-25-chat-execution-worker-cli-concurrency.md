---
title: 修复 CLI 接入智能体因 ChatExecutionWorker 默认并发上限过低被饥饿阻塞
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: 将 ChatExecutionWorker 默认全局并发上限从 3 提升至 12（统一由 ChatExecutionOptions.DefaultMaxConcurrency 定义），并在轮询中先回收已完成任务再领租、补充并发饱和告警日志，解决多 CLI 智能体长回合占满全局槽位导致其他智能体消息长期停留在 pending（待认领）且不启动会话的问题。
categories: [docs, changelog]
tags: [cli, chat-execution-worker, concurrency, starvation, fix]
related_docs: []
related_files:
  - Source/PuddingPlatform/Services/AgentChat/ChatExecutionWorker.cs
  - Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Platform.cs
  - Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/ChatExecutionWorkerTests.cs
slug: changelog-2026-12-25-chat-execution-worker-cli-concurrency
draft: false
---

# 2026-12-25 修复 CLI 接入智能体因 ChatExecutionWorker 默认并发上限过低被饥饿阻塞

## 根因定位

- `ChatExecutionOptions.MaxConcurrency` 默认值为 `3`，且 `PuddingServiceCollectionExtensions.Platform.cs` 中 `Pudding:ChatExecutionMaxConcurrency` 缺省回退同样硬编码为 `3`。
- 该并发槽位由所有工作区、所有智能体（内置 API 与 `cli:codex` / `cli:antigravity` / `cli:claude` / `cli:dsh` 等 CLI 智能体）全局共享。
- 实机诊断（`D:\data\databases\pudding_platform.db` 与 `D:\data\logs\system\pudding-20261225_018.log`）确认：3 个活跃长回合（其中两个 `cli:codex` 分别已运行 50 分钟与 30 分钟，另加 1 个 25 分钟回合）占满全部 3 个槽位，导致 `Helium助手`（`cli:antigravity`，会话 `cf74c13d`）等新消息持续停留在 `chat_execution_commands.status = 'pending'`（UI 显示「待发消息 1 · 1待认领」），不创建 `ExecutionRun` 也不拉起 CLI 会话。

## 改动清单

- [ChatExecutionWorker.cs](../../../../Source/PuddingPlatform/Services/AgentChat/ChatExecutionWorker.cs)：
  - 引入 `ChatExecutionOptions.DefaultMaxConcurrency = 12` 作为默认并发上限，并在 `ChatExecutionWorker` 构造时用 `Math.Max(1, options.MaxConcurrency)` 兜底防止非正数配置死锁。
  - 轮询循环调整为先回收已完成任务再尝试领取新租约，减少槽位释放后的额外等待延迟。
  - 补充进入/退出并发饱和状态的日志告警（`[ChatWorker] Concurrency limit reached` / `Concurrency pressure cleared`），便于后续直接从系统日志观测槽位饱和。
- [PuddingServiceCollectionExtensions.Platform.cs](../../../../Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.Platform.cs)：
  - `Pudding:ChatExecutionMaxConcurrency` 缺省值改为引用 `ChatExecutionOptions.DefaultMaxConcurrency` 并做 `Math.Max(1, ...)` 保护，消除两处默认值漂移。
- [ChatExecutionWorkerTests.cs](../../../../Tests/Pudding.RuntimePlatform.Tests/PuddingPlatform/Services/ChatExecutionWorkerTests.cs)：
  - 新增单元测试覆盖默认并发值（≥12）、5 个独立会话同时并发执行不互相阻塞，以及 `MaxConcurrency <= 0` 时兜底为 1。

## 验证状态

- `dotnet test Tests\Pudding.RuntimePlatform.Tests\Pudding.RuntimePlatform.Tests.csproj --no-restore --nologo --filter "FullyQualifiedName~ChatExecutionWorkerTests|FullyQualifiedName~ExecutionLeaseStoreRecoveryTests"`：通过（29/29，失败 0，跳过 0）。
- `dotnet build Source\PuddingHost\PuddingHost.csproj --no-restore --nologo`：通过（0 错误）。
- 文档门禁：`front_matter.py --check` 与 `check_md_links.py` 均通过。

## 未完成部分

- 运行中的 Desktop/Core 实例尚未重启加载新构建（遵循两段式验收边界，需由外部构建/重启流程更新 Core 程序集后生效）。
