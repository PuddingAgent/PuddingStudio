---
title: 2026-12-26 PuddingMobile F6 国密 SM2 私钥安全存储与扫码登录 Web
author: hyfree
date: 2026-12-26
last_reviewed: 2026-12-26
status: archived
description: "将 Source/PuddingMobileApp 设备身份从 Ed25519 升级为国密 SM2（安全区存储 32 字节标量与 SM3 短指纹），打通全链路 SM2 验签与 App 扫码登录 Web（SM2 SSO），并合入 master。"
categories: [docs, changelog]
tags: [mobile, flutter, sm2, qr-login, security]
related_docs:
  - Docs/12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md
related_files:
  - Source/PuddingMobileApp/lib/core/auth/device.dart
  - Source/PuddingMobileApp/lib/core/auth/web_login.dart
  - Source/PuddingMobileApp/lib/core/network/api.dart
  - Source/PuddingMobileApp/lib/features/onboarding/connect.dart
  - Source/PuddingMobileApp/lib/features/inbox/approval.dart
  - Source/PuddingMobileApp/test/unit/security_test.dart
  - Source/PuddingMobileApp/test/contract/transport_test.dart
slug: changelog-2026-12-26-pudding-mobile-f6-sm2-sso
draft: false
---

# 2026-12-26 PuddingMobile F6 国密 SM2 私钥安全存储与扫码登录 Web

任务卡 `7f35dc17a6d7462e83116ae8eb2d2448`（父任务 `4d6adf7823d04555bbf13a8e7c89df70`），合入分支 `feat/pudding-mobile-sm2-sso`（提交 `3d79e0f`，合并提交 `7d20534`），遵循[SM2 契约设计](../../../12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md)第 1 节。

## 改动

- [设备身份](../../../../Source/PuddingMobileApp/lib/core/auth/device.dart)：切换至国密 SM2（`sm2p256v1`、GM/T 0003-2012 默认 ID `1234567812345678`、Raw 64 字节 `R||S` Base64），32 字节私钥标量由 `flutter_secure_storage` 加密存储（iOS/macOS 启用 `first_unlock_this_device` 且关闭同步），每次签名现读现校验不驻留内存；65 字节非压缩公钥 Base64 上报，指纹取 SM3 前 8 字节；升级自动清理旧版 Ed25519 键并要求重新配对。
- [网络与审批](../../../../Source/PuddingMobileApp/lib/core/network/api.dart)及[审批卡片](../../../../Source/PuddingMobileApp/lib/features/inbox/approval.dart)：扫码配对（`claim`）、令牌轮换（`refresh`）、常规 HTTP 与 WSS 请求头（`X-Device-Key-Algorithm: sm2` / `X-Device-Signature`）及高危审批二次确认（`deviceSignature`）全部切换为 SM2 规范原文签名。
- [扫码登录网页](../../../../Source/PuddingMobileApp/lib/core/auth/web_login.dart)与[扫码入口](../../../../Source/PuddingMobileApp/lib/features/onboarding/connect.dart)：接入 `kind="pudding_web_login"`，校验已绑定服务器与设备后查询 `GET /api/auth/qr-login/{loginId}/status` 展示服务端返回的 `clientIp` 与 `browserSummary`/`userAgent`，经生物识别确认后签名调用 `POST /api/auth/qr-login/{loginId}/confirm`，拒绝仅签名请求头调用 `POST /api/auth/qr-login/{loginId}/reject`；同步支持 Mock 演示与 Apple 平台权限配置。
- [单元测试](../../../../Source/PuddingMobileApp/test/unit/security_test.dart)、[契约测试](../../../../Source/PuddingMobileApp/test/contract/transport_test.dart)、[组件测试](../../../../Source/PuddingMobileApp/test/widget/app_test.dart)及 [App README](../../../../Source/PuddingMobileApp/README.md) / [代码地图](../../../../Source/PuddingMobileApp/code_map.md)同步更新。

## 验证状态

- 独立复验（`feat/pudding-mobile-sm2-sso` @ `3d79e0f`，Flutter 3.50.4 / Dart 3.14.4）：
  - `flutter analyze --fatal-infos`：0 问题。
  - `flutter test`：37/37 全部通过。
  - C# `PuddingCrypto.SmCryptoService.Sm2Verify` 与 `Sm3Hash` 交叉验签：导出的 9 份传输契约签名 9/9 通过、篡改原文 9/9 拒绝、SM3 短指纹 9/9 一致；Dart 侧对 C# 生成的固定公开向量验签通过。
  - Debug APK 产物存在且已通过签名校验（`app-debug.apk`，231,538,652 字节）。
- **未验证 / 验收边界**：真实手机相机、系统生物识别弹窗、Apple 平台构建及与 S3 后端联调线上 `https://pudding.morenote.top` 扫码登录尚未实测，待 S1/S2/S3 合入后执行端到端联调验收。
