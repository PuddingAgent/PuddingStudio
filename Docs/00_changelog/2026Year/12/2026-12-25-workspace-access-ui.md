---
title: 2026-12-25 工作区权限展示、登录引导与头像回显
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "全公司开放由系统管理员在工作区设置中明确开启，管理列表与详情显示共享范围及当前权限。"
categories: [docs, changelog]
tags: [workspace, avatars, auth]
related_docs: []
related_files: [Source/PuddingPlatformAdmin/src/pages/workspace/WorkspacePermissions.tsx, Source/PuddingPlatformAdmin/src/components/WorkspaceAccessGuard/index.tsx, Source/PuddingPlatformAdmin/src/pages/chat/hooks/useWorkspaceAgentSelection.ts, Source/PuddingPlatformAdmin/src/components/AvatarImage.tsx, Source/PuddingPlatformAdmin/src/components/UserAvatarUpload.tsx, Docs/13_runbooks/Account-Security.md]
slug: changelog-2026-12-25-workspace-access-ui
draft: false
---

# 2026-12-25 工作区权限展示、登录引导与头像回显

全公司开放由系统管理员在工作区设置中明确开启，管理列表与详情显示共享范围及当前权限。 关联用户反馈的预置头像加载与工作区访问问题。

## 改动

- `Source/PuddingPlatformAdmin/src/pages/workspace/WorkspacePermissions.tsx` 在工作区创建和编辑表单中维护团队权限、公司共享与开放级别。团队页保留状态和跳转。
- `Source/PuddingPlatformAdmin/src/components/WorkspaceAccessGuard/index.tsx` 按可访问列表恢复工作区，阻止旧缓存带入无权限的工作区。提供切换、刷新和重新登录入口。
- `Source/PuddingPlatformAdmin/src/pages/chat/hooks/useWorkspaceAgentSelection.ts` 按当前工作区选择智能体，切换工作区时清理旧选择。普通用户不再请求管理员诊断项。
- `Source/PuddingPlatformAdmin/src/components/AvatarImage.tsx` 用户头像及自定义智能体头像仅对本站指定路径发送身份验证，按需复用并释放临时地址。
- `Source/PuddingPlatformAdmin/src/components/UserAvatarUpload.tsx` 保留失败时的裁剪结果，支持手动重试并避免展示代理的错误页。
- `Docs/13_runbooks/Account-Security.md` 补充公网登录、代理鉴权与头像请求的部署说明。

## 验证

前端 6.95.1 通过 TypeScript 检查。Jest 17 组 146 项通过，新增网关错误处理后重跑头像相关 2 组 10 项通过。隔离 SQLite 环境用 Chromium 验证账号登录、切换工作区、管理员共享开关与列表提示、用户头像裁剪上传和受保护的头像回显。

## 后续

任务 b5609646。公网构建部署及复核另记。没有修改真实用户的头像。
