---
title: 2026-12-25 修复会话、工作区通知及额度查询经过代理时的连接中断
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "站点反代观测到空闲订阅连续在 10 秒左右未收到响应头和正文时被下游关闭。"
categories: [docs, changelog]
tags: [sse, workspace, quota]
related_docs: []
related_files: [Source/PuddingPlatform.Api/Controllers/Api/SessionEventsController.cs, Source/PuddingPlatform.Api/Controllers/Api/WorkspaceNotificationsController.cs, Source/PuddingPlatform/Services/SseResponseWriter.cs, Source/PuddingPlatform/Services/SessionEventStreamService.cs, Source/PuddingPlatform.Api/Controllers/Api/CliQuotaApiController.cs]
slug: changelog-2026-12-25-public-stream-heartbeats
draft: false
---

# 2026-12-25 修复会话、工作区通知及额度查询经过代理时的连接中断

站点反代观测到空闲订阅连续在 10 秒左右未收到响应头和正文时被下游关闭。 关联用户反馈的公网图标、头像和连接中断问题。

## 改动

- `Source/PuddingPlatform/Controllers/Api/SessionEventsController.cs` 对已授权且无需回放的连接立即发送注释。历史回放保留原帧顺序，初始日志头以后的消息标为实时。
- `Source/PuddingPlatform/Controllers/Api/WorkspaceNotificationsController.cs` 工作区通知按顺序输出心跳与业务帧，空闲时复用同一次等待读取。
- `Source/PuddingPlatform/Services/SseResponseWriter.cs` 关闭缓冲，不设置逐跳连接头。会话和工作区通知空闲心跳间隔调整为 5 秒。
- `Source/PuddingPlatform/Services/SessionEventStreamService.cs` 空唤醒不推迟心跳。
- `Source/PuddingPlatform/Controllers/Api/CliQuotaApiController.cs` 慢查询在等候命令完成时每 4 秒发送一个 JSON 前导空格，保留正常返回结构、缓存与命令执行时限。

## 验证

定向 Pudding.AgentWebApi.IntegrationTests 31 项、Pudding.RuntimePlatform.Tests 15 项通过。覆盖空闲首帧和后续心跳、回放与实时边界、工作区授权、任务会话与慢额度查询。

## 后续

只有会话和通知在排查期间采集到 10 秒断开记录。额度查询由用户截图和慢命令测试覆盖。上线复核另记。
