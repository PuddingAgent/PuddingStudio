---
title: 2026-12-25 修复预置智能体头像加载失败
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: archived
description: "预置头像文件齐全，但普通图片请求被默认认证策略拦截并返回 401。"
categories: [docs, changelog]
tags: [avatars, host]
related_docs: []
related_files: [Source/PuddingStudio.Api/Controllers/PresetAvatarController.cs, Tests/PuddingHost.Tests/Platform/PresetAvatarControllerTests.cs]
slug: changelog-2026-12-25-preset-avatar-images
draft: false
---

# 2026-12-25 修复预置智能体头像加载失败

预置头像文件齐全，但普通图片请求被默认认证策略拦截并返回 401。 关联用户反馈的预置头像加载与工作区访问问题。

## 改动

- `Source/PuddingHost/Controllers/PresetAvatarController.cs` 只允许读取已启用且在目录中登记的预置 PNG，保留头像列表和工作区接口的授权。
- `Tests/PuddingHost.Tests/Platform/PresetAvatarControllerTests.cs` 检查图片响应类型、匿名读取范围、禁用项、目录外文件和缺失文件。

## 验证

在本机复现预置图片请求返回 401。PuddingHost.Tests 定向头像测试 9 项全部通过。

## 后续

待后续工作区改动一起部署，复查浏览器实际加载情况。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
