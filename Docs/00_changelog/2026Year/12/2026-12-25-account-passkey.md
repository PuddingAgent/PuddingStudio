---
title: 2026-12-25 通行密钥注册、免密登录与设备吊销
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "使用 Fido2 4.3.3 校验 WebAuthn，要求可发现凭据及用户验证。"
categories: [docs, changelog]
tags: [auth, passkey]
related_docs: []
related_files: [Source/PuddingAuthentication/PasskeyService.cs, Source/PuddingAuthentication/UserMfaStore.Passkeys.cs, Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.Passkeys.cs]
slug: changelog-2026-12-25-account-passkey
draft: false
---

# 2026-12-25 通行密钥注册、免密登录与设备吊销

使用 Fido2 4.3.3 校验 WebAuthn，要求可发现凭据及用户验证。 关联任务 `#96c3de37`。

## 改动

- `Source/PuddingAuthentication/PasskeyService.cs` 绑定访问来源、挑战、用户句柄和凭据，校验设备签名。
- `Source/PuddingAuthentication/UserMfaStore.Passkeys.cs` 记录设备和计数器，比较写入防止吊销或并发后复用旧状态。
- `Source/PuddingPlatform/Controllers/Api/AuthApiController.Passkeys.cs` 注册和吊销要求登录及当前密码，登录按数据库最新状态签发令牌。

## 验证

组件定向测试 11 项通过，含真实 ES256 签名、错误来源、错误用户、缺少用户验证、计数回退与吊销。平台与限流 6 项通过。隔离进程直接调用 2 项宿主组合测试通过。

## 后续

浏览器集成和部署随前端记录。远程访问在 config/security.json 配置 Auth:WebAuthn:RpId（域名）和 Auth:WebAuthn:AllowedOrigins（完整 HTTPS 来源数组，不带末尾斜线）。默认仅接受同源 localhost。

补充验证（2026-12-25）使用 dotnet 加载同版本 testhost.dll 后，`Tests/PuddingHost.Tests/Hosting/PuddingApplicationHostCompositionTests.cs` 的 3 项测试全部通过，含跨请求挑战消费和数据目录装配。另一次宿主全量运行 558 项有 2 项失败，分别是已登记的 JWT 配置基线用例和 Windows 锁屏下的桌面输入用例，未修改基线。
