---
title: 2026-12-25 持久化用户头像并修复网站图标
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: archived
description: "将用户头像与可替换的 Core 程序目录分离，保留原头像 URL。"
categories: [docs, changelog]
tags: [avatars, deployment]
related_docs: []
related_files: [Source/PuddingPlatform/Services/UserAvatarStorageService.cs, Source/PuddingPlatform.Api/Controllers/Api/UserAvatarApiController.cs, Source/PuddingStudio.Api/Controllers/PresetAvatarController.cs, Tests/PuddingHost.Tests/Platform/UserAvatarApiControllerTests.cs]
slug: changelog-2026-12-25-persistent-avatar-favicon
draft: false
---

# 2026-12-25 持久化用户头像并修复网站图标

将用户头像与可替换的 Core 程序目录分离，保留原头像 URL。 关联用户反馈的公网图标、头像和连接中断问题。

## 改动

- `Source/PuddingPlatform/Services/UserAvatarStorageService.cs` 使用 DataRoot/user-avatars 保存文件，按上传产生的文件名与允许的图片类型校验读取和清理路径。
- `Source/PuddingPlatform/Controllers/Api/UserAvatarApiController.cs` 新增受登录保护的头像 GET 与 HEAD。已登记但文件丢失的头像回退到工作台默认图，未知文件仍返回 404。
- `Source/PuddingHost/Controllers/PresetAvatarController.cs` 只允许匿名读取固定网站图标，优先使用随工作台发布的图标。
- `Tests/PuddingHost.Tests/Platform/UserAvatarApiControllerTests.cs` 覆盖服务重建后读取、路径检查和清理。

## 验证

复现站点和本机 /favicon.ico 返回 401。PuddingHost.Tests 的用户头像、预置头像和网站图标共 11 项通过。

## 后续

运行包和可用快照均未找到用户反馈的旧头像原件。保留数据库引用，重新上传可恢复个性化头像。公网发布后复核另记。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
