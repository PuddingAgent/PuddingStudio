---
title: 账号安全、Google 身份验证器和通行密钥
author: hyfree
date: 2026-12-25
last_reviewed: 2026-12-30
status: active
description: "从账号安全页开启两步验证，注册 Windows Hello 或其他通行密钥，并配置本机和 HTTPS 来源。"
categories: [docs, runbooks]
tags: [auth, webauthn, totp]
related_docs: [Docs/13_runbooks/Desktop-Guardian.md, Docs/13_runbooks/Nginx-CDN-安全反代与内外API隔离配置.md]
related_files: [Source/PuddingPlatform.Api/Services/AccountSecurityServices.cs, Source/PuddingAuthentication/PasskeyService.cs, Source/PuddingPlatformAdmin/src/pages/account/security/index.tsx]
slug: runbooks-account-security
draft: false
---

# 账号安全、Google 身份验证器和通行密钥

登录 PuddingStudio 后，打开头像菜单中的「账号安全」。每个账号单独设置。已有的密码登录会一直保留，开启两步验证后才会要求在密码之外输入动态码。

## 开启两步验证

1. 点击「开启两步验证」，输入当前密码。用 Google 身份验证器扫描页面二维码，或者手动输入密钥。二维码和密钥等同于可持续生成验证码的凭据，请勿截图分享。
2. 在 10 分钟内输入验证器显示的 6 位数字。开启成功后，把页面显示的 8 个恢复码保存在安全位置。关闭窗口后无法再次查看明文。
3. 另开一个浏览器隐私窗口尝试登录。首次确认已消耗当前动态码，请等下一个验证码出现后再输入。密码验证通过后有 5 分钟完成第二步。
4. 无法使用手机时，选择「使用恢复码」，每个恢复码只能用一次。更换手机前先用当前密码和一个可用的动态码或恢复码关闭验证，再用新手机重新绑定。

## 使用 Windows Hello 或其他通行密钥

1. 在本机用新版浏览器打开 `http://localhost:<Core 端口>/admin/`，默认 HTTP 端口可以省略。远程访问使用管理员配置的 HTTPS 网址。不同主机的登录状态和通行密钥可能互不通用。
2. 点击「添加通行密钥」，确认设备名称，输入当前密码，按系统提示使用 PIN、面容或指纹验证。设备需支持可发现凭据和用户验证。
3. 再次打开登录页，选择「使用 Windows Hello / 通行密钥登录」。成功时无需再输入用户名、密码或动态码。生物特征及 PIN 由设备验证。
4. 不再使用某把密钥时，在账号安全页选择「移除」，输入当前密码。这会撤销服务器端的登录凭据。设备或密码管理器中的副本可在当地的管理界面另行删除。

## 远程部署

在 `<DataRoot>/config/security.json` 根对象中合并下面的示例配置，保留原有的 `jwt` 等配置段。将示例域名换成实际访问域名。来源列表写完整的协议、域名和非默认端口，不带路径或末尾斜杠。

```json
{
  "Auth": {
    "WebAuthn": {
      "RpId": "studio.example.org",
      "AllowedOrigins": ["https://studio.example.org"]
    }
  }
}
```

- 默认仅支持同源 localhost。远程配置生效后使用配置中的域名登录和绑定。不要随意变更 RpId，变更后需在新域名重新注册通行密钥。
- 反代部署必须在同一 `Auth` 对象中设置 `TrustedProxy`（配置键 `Auth:TrustedProxy`）。填直连 Core 的可信代理 IP，同机 IPv4 回环示例为 `"TrustedProxy": "127.0.0.1"`。按 [Nginx 反代手册](Nginx-CDN-安全反代与内外API隔离配置.md) 覆写两个地址头并启用登录限流。Core 从右向左检查可信链。若本机转发登录返回 503，请先核对该配置和转发头。
- 如果反向代理对 API 统一做登录检查，在已有密码登录入口外，仅给以下三个路径的 POST 增加登录前例外，并沿用登录限流。使用精确路径匹配，不要放行整个登录目录。账号安全、绑定、撤销、头像上传和个人头像读取均要求登录。
  - `/api/login/mfa/verify` 校验动态码或恢复码。
  - `/api/login/passkey/options` 获取登录挑战。检查响应中的 `publicKey.rpId` 与目标域名一致。
  - `/api/login/passkey/verify` 验证通行密钥。
- 使用 Nginx 的 `auth_request` 时，仅在内部鉴权子请求里关闭请求体并清空 `Content-Length`、`Content-Type` 和 `Transfer-Encoding`，保留认证头。否则无正文的鉴权请求可能被当作文件上传解析，返回 400 后让 Nginx 报 500。原始上传请求应正常转发正文和 multipart 头。将 `/user-avatars/` 经鉴权代理到 Core，预置头像由 Core 按目录清单校验。调整前备份并在重载前执行 `nginx -t`。
- 按 [Guardian 手册](Desktop-Guardian.md) 重启 Core 后，用指定 HTTPS 地址依次验证注册、免密登录和吊销。访问来源错误时保留密码登录。
- 一并备份账号数据库、`<DataRoot>/auth/mfa/` 和原 JWT 密钥及其凭据存储。动态码种子使用原密钥派生的密钥加密。轮换前先安排用户解绑及重新绑定，避免旧种子无法解密。请勿删除安全状态文件作为排障手段。
