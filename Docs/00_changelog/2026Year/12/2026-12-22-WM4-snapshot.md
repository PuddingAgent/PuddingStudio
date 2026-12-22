---
title: WM-4 按同一版本核验签字与确认请求
author: hyfree
date: 2026-12-22
last_reviewed: 2026-12-22
status: archived
description: "按同一版本核验签字与确认请求"
categories: [docs, changelog]
tags: [tasks, wm4]
related_docs: [Docs/12_features/任务视图舰长驾驶台与施工队流水线演进规划-2026-12-21.md]
related_files: [Source/PuddingPlatform/Services/Tasks/TaskDeliveryReader.cs, Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineInbox.cs]
slug: changelog-2026-12-22-wm4-snapshot
draft: false
---

# WM-4 按同一版本核验签字与确认请求

任务 dbd589f88be54c138b838dd24d467861，涉及 Source/PuddingPlatform/Services/Tasks/TaskDeliveryReader.cs, Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineInbox.cs。

签字匹配冻结的代码和测试报告、本轮审阅任务及逐项引用，签字与签收分开。个人确认在写事务中复查请求归属、任务版本、轮次与问题时间。`dotnet test Tests/Pudding.RuntimePlatform.Tests --filter "FullyQualifiedName~Inbox_Confirmation|FullyQualifiedName~SameAuthorConcurrentCards"` 通过 5/5，覆盖旧版、错人、重放和权限分层。首次构建缺少子模块，按固定版本初始化后通过。界面接入另交付，未部署。
