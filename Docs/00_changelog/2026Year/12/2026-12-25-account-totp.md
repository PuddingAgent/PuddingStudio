---
title: 2026-12-25 Google 身份验证器与两阶段登录
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "账号可自助绑定动态码、保存一次性恢复码和关闭两步验证。"
categories: [docs, changelog]
tags: [auth, totp]
related_docs: []
related_files: [Source/PuddingAuthentication/UserMfaStore.cs, Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.Mfa.cs, Source/PuddingPlatform.Api/Services/AccountSecurityServices.cs, Source/PuddingPlatform.Persistence/Services/UserTeamRepositories.cs]
slug: changelog-2026-12-25-account-totp
draft: false
---

# 2026-12-25 Google 身份验证器与两阶段登录

账号可自助绑定动态码、保存一次性恢复码和关闭两步验证。 关联任务 `#96c3de37`。

## 改动

- `Source/PuddingAuthentication/UserMfaStore.cs` 按账号原子写入加密种子与恢复码哈希，记录最后接受的时间步。
- `Source/PuddingPlatform/Controllers/Api/AuthApiController.Mfa.cs` 校验短期挑战、客户端地址、账号状态和密码版本，完成验证后才签发令牌。
- `Source/PuddingPlatform/Services/AccountSecurityServices.cs` 注册独立认证组件。反代部署只有显式配置 Auth:TrustedProxy 后才读取代理覆盖的转发地址。
- `Source/PuddingPlatform/Services/UserTeamRepositories.cs` 修复自助改密未持久化密码哈希的问题。

## 验证

组件测试 9 项、平台定向测试 6 项通过，包含 RFC 6238、重放、并发消费、SQLite 改密和第 5 次失败限流。VSTest 在监听父进程时拒绝访问，改用 Microsoft Testing Platform 及隔离进程直接调用宿主组合测试（2 项通过）。

## 后续

通行密钥、前端与部署另行验证。备份 auth/mfa 时须同时保管原 JWT 密钥，换密钥前先解绑动态码或保留恢复码。
