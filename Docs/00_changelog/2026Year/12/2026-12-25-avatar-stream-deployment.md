---
title: 2026-12-25 线上图标与连接中断复核
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: archived
description: "使用相同前端 6.95.1 发布新的 Core，经 Guardian 完成健康观察。"
categories: [docs, changelog]
tags: [deployment, avatars, sse]
related_docs: []
related_files: [Source/PuddingPlatform/Services/UserAvatarStorageService.cs, Source/PuddingStudio.Api/Controllers/PresetAvatarController.cs, Source/PuddingPlatform.Api/Controllers/Api/SessionEventsController.cs]
slug: changelog-2026-12-25-avatar-stream-deployment
draft: false
---

# 2026-12-25 线上图标与连接中断复核

使用相同前端 6.95.1 发布新的 Core，经 Guardian 完成健康观察。 关联用户反馈的公网图标、头像和连接中断问题。

## 改动

- `Source/PuddingPlatform/Services/UserAvatarStorageService.cs` 将上传文件保存在数据根目录的 user-avatars 子目录，保留个人头像鉴权。
- `Source/PuddingHost/Controllers/PresetAvatarController.cs` 公网及 Core 图标均返回 200，文件内容与管理端发布图标一致。
- `Source/PuddingPlatform/Controllers/Api/SessionEventsController.cs` 通过匿名化的限时统计观察代理关闭请求时间。诊断结束后核对并恢复诊断前的完整反代配置，删除临时统计。

## 验证

发布前采集到 37 次会话或工作区通知在约 10 秒、无响应头且正文 0 字节时被下游关闭。隔离 Chromium 同时打开两种订阅，均约 4 毫秒收到首帧，随后在约 5、10、15 秒收到心跳。旧头像缺失回退、未登录拒绝、上传、重新读取及图片字节比对均通过。两次提交门禁分别执行 140 项和 82 项，无新增失败。Guardian 报告 healthy，公网旧版 10 秒断开现象在新订阅后的 60 秒观察期未再出现。反代检查和重载成功。

## 后续

观察到的线上订阅与原截图的会话不同。没有使用真实用户的动态验证码，未在原账号替换头像。没有找到旧头像的原件，需重新上传方可恢复个性化图片。真实外部额度服务耗时未单独测量。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
