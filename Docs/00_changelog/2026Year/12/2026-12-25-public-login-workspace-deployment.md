---
title: 2026-12-25 公网登录、头像和工作区权限部署复核
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: archived
description: "备份并更新公网代理与通行密钥域名配置，通过 Guardian 发布 Core 和前端 6.95.1。"
categories: [docs, changelog]
tags: [deployment, workspace, auth, avatars]
related_docs: []
related_files: [Docs/13_runbooks/Account-Security.md, Source/PuddingPlatform.Api/Controllers/Api/UserAvatarApiController.cs, Source/PuddingStudio.Api/Controllers/PresetAvatarController.cs, Source/PuddingPlatform/Services/WorkspaceAccessQuery.cs]
slug: changelog-2026-12-25-public-login-workspace-deployment
draft: false
---

# 2026-12-25 公网登录、头像和工作区权限部署复核

备份并更新公网代理与通行密钥域名配置，通过 Guardian 发布 Core 和前端 6.95.1。 关联用户反馈的预置头像加载与工作区访问问题。

## 改动

- `Docs/13_runbooks/Account-Security.md` 保留原密码登录，新增动态码验证和通行密钥挑战、验证三个精确 POST 入口。限制请求方法、速率与大小，账号安全和个人头像继续鉴权。
- `Source/PuddingPlatform/Controllers/Api/UserAvatarApiController.cs` 排查上传报错，Nginx 的无正文鉴权请求携带了 multipart 请求头，鉴权返回 400 导致网关报 500。仅在该子请求清空正文相关头，保留上传正文与认证头。
- `Source/PuddingHost/Controllers/PresetAvatarController.cs` 复核浏览器直接取预置图片，清单外文件不作为匿名资源。
- `Source/PuddingPlatform/Services/WorkspaceAccessQuery.cs` 只读复核已有数据，两个工作区均未向全公司开放，团队外的指定账号对默认工作区无权访问，密评工作区保留管理权限。

## 验证

Nginx 语法检查、重载及运行配置与备份的差异复核通过。工作区后端提交检查覆盖 5 个测试项目，共 972 项，无新增失败。干净工作树构建前端通过，Guardian 进入 healthy。公网 Chromium 验证页角 6.95.1、2a29297，通行密钥挑战返回 200，域名与 HTTPS 站点一致并要求用户验证。三个新增入口的 GET 均返回 403，两个验证接口的空 POST 返回 400。匿名 multipart 上传及个人头像读取均返回 401。Core 启用的 133 张预置图全部返回 200 且内容与源文件一致，抽查公网 4 张均为 PNG，浏览器成功解码用户反馈的 256×256 头像。

## 后续

没有修改线上个人头像或绑定真实账号。登录后的上传和认证器操作在隔离的浏览器测试环境完成。此前全量 Jest 3065 项通过、14 项失败，后续账户、任务目录、首页等定向复测通过。任务表格的删除断言在原提交亦可复现，工作流长测试未全部复验。宿主全量 558 项中仍有 2 项失败，涉及 JWT 配置基线和桌面锁屏。

更正（2026-12-30）：按 #536_09 的程序集拆分更新源码链接，保留原记录和验证结论。
