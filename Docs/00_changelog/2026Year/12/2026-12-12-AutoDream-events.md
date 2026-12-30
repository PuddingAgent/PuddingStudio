---
title: 用已提交事件触发增量记忆整理并提供管理员审阅接口
author: hyfree
date: 2026-12-12
last_reviewed: 2026-12-12
status: archived
description: "用已提交事件触发增量记忆整理并提供管理员审阅接口"
categories: [docs, changelog]
tags: [memory, auto-dream]
related_docs: [Docs/15_tasks/PuddingStudio-Phase1-4-施工清单.md]
related_files: [Source/PuddingPlatform/Services/Eventing/DreamEventConsumer.cs, Source/PuddingPlatformTests/Services/DreamEventConsumerTests.cs, Source/PuddingHost/Services/DreamSubscriptionWorker.cs, Source/PuddingHost/Extensions/PuddingServiceCollectionExtensions.cs, Source/PuddingPlatform.Api/Controllers/Api/AutoDreamApiController.cs, Source/PuddingMemoryEngine/Data/DreamLedger.cs]
slug: changelog-auto-dream-events
draft: false
---

# 用已提交事件触发增量记忆整理并提供管理员审阅接口

- 平台层的 DreamEventConsumer 读取会话切换、上下文压缩和绑定会话的任务完成事件。按工作区、智能体、会话与用户消息范围去重，持久化进度，首次启用跳过旧事件。每批最多 12 条，队列中只保存范围。执行时检查归属、过滤过长消息与常见凭据。
- 宿主 DreamSubscriptionWorker 每 20 秒轮询，沿用潜意识开关、暂停、演练和已有作业队列。每新增 3 批会话整理记录且空闲至少 15 分钟时排队深度整理。
- AutoDreamApiController 新增管理员状态、分页历史、手动排队与逐项决策接口，按工作区和智能体定位，冲突返回可读提示。
- DreamLedger 将隐藏的请求键和校验值标为数据库必填，避免 JSON 序列化要求写入隐藏字段。已验证非空历史、隐藏字段和跨智能体隔离。
- 验证通过。平台 SQLite 事件与压缩回归测试 10/10，覆盖重放、重启及同一会话新增部分。宿主组合验证 2 项通过。
- 尚未在用户的真实会话上触发付费模型进行端到端验证。

关联 [Studio Phase 3](../../../15_tasks/PuddingStudio-Phase1-4-施工清单.md)。
