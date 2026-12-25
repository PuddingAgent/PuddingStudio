---
title: 2026-12-25 账号安全设置与登录页
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-25
status: archived
description: "前端升级至 6.95.0，账号可选择动态码、恢复码和通行密钥。"
categories: [docs, changelog]
tags: [auth, frontend, passkey]
related_docs: [Docs/13_runbooks/Account-Security.md]
related_files: [Source/PuddingPlatformAdmin/src/pages/user/login/index.tsx, Source/PuddingPlatformAdmin/src/pages/account/security/index.tsx, Source/PuddingPlatformAdmin/src/services/accountSecurity.ts]
slug: changelog-2026-12-25-account-security-ui
draft: false
---

# 2026-12-25 账号安全设置与登录页

前端升级至 6.95.0，账号可选择动态码、恢复码和通行密钥。 关联任务 `#96c3de37`。

## 改动

- `Source/PuddingPlatformAdmin/src/pages/user/login/index.tsx` 在第二步验证通过后写入登录令牌，支持切换恢复码、返回登录和系统通行密钥验证。
- `Source/PuddingPlatformAdmin/src/pages/account/security/index.tsx` 从头像菜单进入，提供改密、二维码和手动密钥、一次性恢复码下载、设备添加及移除。
- `Source/PuddingPlatformAdmin/src/services/accountSecurity.ts` 使用浏览器 WebAuthn JSON 接口，按步骤提交注册及登录结果。

## 验证

前端 pnpm 构建和体积检查通过。Jest 定向复跑 3 个套件共 28 项通过，含登录、通行密钥和任务看板。使用隔离的 SQLite 和实际认证控制器，Chromium 虚拟 CTAP2 认证器实测注册、无账号免密登录、吊销；测试账号实测绑定、恢复码登录、移动视口动态码登录、解绑。

## 后续

虚拟认证器未覆盖实体设备生物识别。全量回归及部署结果单独记录。使用与配置参见[账号安全手册](../../../13_runbooks/Account-Security.md)。
