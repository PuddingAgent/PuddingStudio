---
title: "PuddingMobile 服务端功能、管理/账号界面与国密 SM2 接口契约设计"
author: Antigravity
date: 2026-12-26
last_reviewed: 2026-12-30
status: active
description: "面向 PuddingStudio 服务端的完整工程设计规范：基于仓库既有 PuddingCrypto 国密 SM2 引擎构建手机 App 扫码绑定、设备令牌轮换与远程扫码登录（pudding.morenote.top），实现 ask_user_question 非阻塞工具与双通道唤醒、解决 ApprovalController 决策契约冲突并补齐临时租约与高频打扰规则晋升、实现统一待办/焦点心跳/WSS 推送与飞书兜底，并给出 Web 用户账号安全页、登录页、系统管理页与审批管理页的完整界面设计。"
categories: [docs, features]
tags: [mobile-backend, sm2, qr-login, ask-user-question, approval-lease, auto-approval, attention-ws, admin-ui]
related_docs:
  - Docs/12_features/2026-12-26-全渠道焦点感知-移动端Web与轻App扫码认证架构设计.md
  - Docs/12_features/2026-12-26-PuddingMobile-Flutter轻App设计与开发交付规范.md
related_files:
  - Source/PuddingCrypto/SmCryptoService.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ApprovalController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ToolApprovalAdminApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.cs
  - Source/PuddingPlatformAdmin/src/pages/account/security/index.tsx
  - Source/PuddingPlatformAdmin/src/pages/user/login/index.tsx
  - Source/PuddingMobileApp/lib/core/auth/device.dart
  - Source/PuddingMobileApp/lib/core/network/api.dart
slug: features-pudding-mobile-server-ui-and-sm2-contract-2026-12-26
draft: false
---

# PuddingMobile 服务端功能、管理/账号界面与国密 SM2 接口契约设计

> **前置状态**：Flutter 轻 App 客户端 `Source/PuddingMobileApp/` 已完成 F1–F5 并合入 `master`（`754c5e1`）。本文档作为服务端（`PuddingCore` / `PuddingPlatform` / `PuddingRuntime` / `PuddingHost` / `PuddingPlatformAdmin`）与 App 密码学升级（**SM2 国密体系**）的权威实施蓝图，可直接拆单给 `Codex 助手` / `Codex助手2` / 前端智能体并行施工。

---

## 一、核心升级决策：国密 SM2 设备身份与远程扫码登录

### 1.1 算法升级与零重复造轮子
- 服务端直接复用本仓库既有国密引擎 [SmCryptoService.cs](../../Source/PuddingCrypto/SmCryptoService.cs)（基于 `sm2p256v1`、GM/T 0003-2012 / GM/T 0009-2012，默认 `DefaultSm2UserId = "1234567812345678"`），支持 `Sm2Verify(..., format: null)` 自动识别 **Raw 64 字节（`R||S`）** 与 **ASN.1 DER** 两种签名编码。
- **主算法锁定 `sm2`**：
  - 所有新设备配对、请求头验签、令牌轮换、高危审批二次验签与 **远程扫码登录（`https://pudding.morenote.top`）** 均以 **`keyAlgorithm: "sm2"`** 作为一等标准；
  - 公钥传输格式：`devicePublicKeyBase64` 为 65 字节非压缩 SM2 公钥（`04 || X(32) || Y(32)`）的 Base64 编码（服务端解码后支持 65 字节非压缩与 33 字节压缩公钥，转十六进制后直接传入 `SmCryptoService.Sm2Verify`）；
  - 设备公钥短指纹：`SM3(uncompressedPublicKeyBytes)` 前 8 字节转大写冒号十六进制（如 `A1:B2:C3:D4:E5:F6:07:18`），App 与 Web 端展示完全一致，方便人工核对；
  - **App 端私钥安全存储约束**：App 生成 32 字节 SM2 私钥标量 `d` 后，立即加密写入系统安全区（Android Keystore + `EncryptedSharedPreferences` / iOS Keychain `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly` / macOS Keychain），严禁明文落盘、严禁打印日志、严禁云端同步导出；开启高危审批或扫码登录确认时需先经 `local_auth`（指纹/面容）解锁再调用本地 SM2 私钥签名。
  - **过渡期说明**：若收到尚未升级 SM2 的早期开发客户端显式声明 `keyAlgorithm: "ed25519"`，服务端可根据配置项 `mobile.auth.allowLegacyEd25519`（默认 `false`，仅联调窗口可临时开启）决定是否放行，并在设备列表标注「旧算法待升级」；生产默认仅信任 `sm2`。

### 1.2 统一 SM2 签名原文规范（两端严格逐字节对齐）

| 场景 | 签名算法 | 待签名原文（UTF-8 字节） | 传输位置 |
|---|---|---|---|
| **1. 扫码绑定声明（claim）** | SM2（SM3, 默认 ID `1234567812345678`） | `${enrollmentId}:${challenge}` | Body `signatureBase64` |
| **2. 令牌轮换（refresh）** | SM2 | `${deviceId}:${timestampUtc}` | Body `signatureBase64`（`timestampUtc` 允许 ±5 分钟漂移） |
| **3. 常规 API & WS 握手** | SM2 | `${deviceId}:${timestampUtc}:${HTTP_METHOD}:${uri.path}` | Header `X-Device-Id`, `X-Device-Timestamp`, `X-Device-Signature`（WS 为 `GET:/ws/mobile/attention`） |
| **4. 高危审批二次确认** | SM2 | `canonicalDecisionPayload`（移除 `deviceSignature` 后的请求 JSON 字符串） | Body `deviceSignature`（叠加请求头签名双校验） |
| **5. 远程扫码登录 Web（QR SSO）** | SM2 | `qr_login:${loginId}:${challenge}:${deviceId}:${timestampUtc}` | Body `signatureBase64` |

---

## 二、服务端缺失能力补齐清单与契约冲突修复

### 2.1 修复已确认的 `ApprovalController.cs` 契约冲突

现网 [ApprovalController.cs](../../Source/PuddingPlatform.Api/Controllers/Api/ApprovalController.cs) 仅接受 `allow_once`、`always_allow`、`deny`，与移动端规范冲突。改造要求：

1. **决策枚举全量兼容与标准化**：
   - 接受旧 Web 值：`allow_once`、`always_allow`、`deny`；
   - 新增接受规范值：`approve`（等价 `allow_once`）、`approve_lease`（本次放行并签发作用域临时租约）、`reject`（等价 `deny`）；
2. **扩展 `DecideApprovalRequest` 字段**（全部可选，不破坏既有调用方）：
   - `string? ApprovalId`、`string? Decision`、`string? Reason`（既有）；
   - `string? Comment`（与 `Reason` 合并取非空值，附言写入 `approval.resolved` 并注入回智能体上下文）；
   - `int? LeaseMinutes`（当 `decision == "approve_lease"` 且 `leaseScope == "agent_workspace_tool"` 时允许 `15 | 30 | 60`）；
   - `string? LeaseScope`（`"agent_workspace_tool"` 或 `"current_task"`）；
   - `bool SuggestAutoRule`（用户勾选「建议加入自动审批规则」，仅非拒绝时生效）；
   - `string? IdempotencyKey`（同键重复提交幂等返回 200）；
   - `string? DeviceSignature`（当待审项 `riskLevel == "high"` 且来源为移动设备时强制校验 SM2 签名）；
3. **冲突错误码标准化**：
   - 当审批已被其他端处理时，返回 **`409 Conflict`** 且响应体**同时包含** `{ code: "already_resolved", errorCode: "already_resolved", resolvedByClient, resolvedAtUtc, message }`（满足 App `obj(e.response?.data)['code'] == 'already_resolved'` 与既有 Web `errorCode` 双约定）；
4. **租约前置免打扰与热点沉淀**：
   - 工具审批拦截前先查询 `tool_approval_leases` 有效未过期租约，命中直接自动放行并记审计，不再向 Web/App 推送打扰；
   - `suggestAutoRule == true` 或近 24 小时同类 `(workspaceId, toolName, scope)` 人工批准 ≥ 3 次时，自动登记/更新 `tool_approval_hotspots` 并广播 `approval.hotspot_detected`。

### 2.2 SQLite 数据模型（幂等 Bootstrap，无需手写迁移脚本）

全部表在平台启动时通过幂等 `CREATE TABLE IF NOT EXISTS` 与 `EnsureColumnAsync` 创建：

| 表名 | 关键列 | 说明 |
|---|---|---|
| `mobile_device_enrollments` | `enrollment_id (PK)`, `user_id`, `workspace_id`, `challenge`, `status`, `verification_code`, `poll_token_hash`, `key_algorithm`, `device_name`, `platform`, `app_version`, `device_public_key_b64`, `key_fingerprint`, `issued_device_id`, `issued_payload_json`, `expires_at_utc`, `created_at_utc`, `updated_at_utc` | 扫码绑定 120s 短时效会话；`issued_payload_json` 在审批后仅允许通过 `pollToken` 读取一次即清除 |
| `mobile_devices` | `device_id (PK)`, `user_id`, `device_name`, `platform`, `app_version`, `key_algorithm`, `device_public_key_b64`, `key_fingerprint`, `status (active\|revoked)`, `last_seen_at_utc`, `last_ip`, `created_at_utc`, `revoked_at_utc`, `revoked_by` | 已绑定移动设备台账，支持用户自管与管理员全局治理 |
| `mobile_refresh_tokens` | `token_id (PK)`, `device_id`, `user_id`, `family_id`, `token_hash`, `used_at_utc`, `revoked_at_utc`, `expires_at_utc`, `created_at_utc` | 单次轮换 RefreshToken；检测到复用立即吊销整条 `family_id` |
| `mobile_qr_logins` | `login_id (PK)`, `challenge`, `status (pending\|confirmed\|rejected\|expired\|consumed)`, `client_ip`, `user_agent`, `confirmed_user_id`, `confirmed_device_id`, `expires_at_utc`, `created_at_utc` | 远程扫码登录 `https://pudding.morenote.top` 会话表（90s 过期） |
| `agent_user_questions` | `question_id (PK)`, `workspace_id`, `agent_id`, `agent_name`, `agent_source_kind (api\|cli)`, `session_id`, `task_id`, `title`, `description`, `images_json`, `questions_json`, `status (pending\|answered\|expired\|cancelled)`, `answer_json`, `idempotency_key`, `resolved_by_client`, `resolved_by_user_id`, `delivery_state`, `delivered_message_id`, `created_at_utc`, `answered_at_utc` | `ask_user_question` 持久化表 |
| `tool_approval_leases` | `lease_id (PK)`, `workspace_id`, `user_id`, `agent_id`, `task_id`, `tool_name`, `scope_pattern`, `lease_scope`, `expires_at_utc`, `revoked_at_utc`, `created_from_approval_id`, `created_at_utc` | 审批临时放行租约（支持 15/30/60m 或当前任务生命周期） |
| `tool_approval_hotspots` | `hotspot_id (PK)`, `workspace_id`, `user_id`, `tool_name`, `scope`, `manual_approve_count`, `status (active\|promoted\|dismissed)`, `promoted_rule_id`, `last_occurred_at_utc`, `created_at_utc` | 高频人工打扰热点与一键晋升记录 |
| `tool_approval_idempotency` | `idempotency_key (PK)`, `approval_id`, `session_id`, `decision`, `resolved_by_client`, `resolved_at_utc` | 审批提交幂等与跨端抢答状态记录 |
| `user_attention_preferences` | `user_id (PK)`, `preferences_json`, `updated_at_utc` | 4 档提醒级别（默认 `muted`）、升级延迟、免打扰时段、锁屏脱敏与渠道开关 |

### 2.3 完整服务端 HTTP & WebSocket API 契约

#### A. 移动设备配对、令牌轮换、设备管理与远程扫码登录（SM2）

| 方法与路径 | 鉴权 | 请求与响应契约 |
|---|---|---|
| `POST /api/mobile/enrollments` | Web 登录用户 | 无必填体（可选 `{ workspaceId }`）→ `{ v: 1, kind: "pudding_device_enroll", server, enrollmentId, challenge, keyAlgorithm: "sm2", expiresAtUtc }`（120s 有效） |
| `POST /api/mobile/enrollments/{id}/claim` | 公开（验签） | 请求 `{ platform, deviceName, appVersion, keyAlgorithm: "sm2", devicePublicKeyBase64, signatureBase64 }` → 验签通过返回 `{ verificationCode: "482910", pollToken, keyFingerprint, expiresAtUtc }` |
| `GET /api/mobile/enrollments/{id}/status?pollToken=...` | 公开（pollToken） | 轮询返回 `{ status: "pending"\|"claimed"\|"approved"\|"rejected"\|"expired" }`；当 `approved` 时一次性返回 `{ status: "approved", deviceId, keyAlgorithm: "sm2", accessToken, accessTokenExpiresAtUtc, refreshToken, user: { userId, name, displayName, role } }` |
| `GET /api/mobile/enrollments/{id}/web-status` | 发起 Web 登录用户 | 桌面配对弹窗轮询（或 SSE），实时展示扫码状态、设备名、平台、公钥指纹与 6 位 `verificationCode` |
| `POST /api/mobile/enrollments/{id}/approve`<br/>`POST /api/mobile/enrollments/{id}/reject` | 发起 Web 登录用户 | 桌面核对 6 位码后确认授权（生成 `deviceId` 与初始令牌对）或拒绝 |
| `POST /api/mobile/auth/refresh` | 公开（SM2 验签） | 请求 `{ deviceId, refreshToken, timestampUtc, signatureBase64 }` → 轮换返回 `{ deviceId, accessToken, accessTokenExpiresAtUtc, refreshToken, user }` |
| `GET /api/me/devices`<br/>`DELETE /api/me/devices/{deviceId}` | 登录 / 设备签名 | 列出当前用户设备（含 `online`, `lastSeenAtUtc`, `keyAlgorithm`, `keyFingerprint`, `platform`, `appVersion`）/ 立即吊销设备令牌并断开其 WS |
| `GET /api/admin/mobile-devices`<br/>`DELETE /api/admin/mobile-devices/{deviceId}`<br/>`GET / PUT /api/admin/mobile-policy` | 管理员（`admin`） | 全局已绑定设备治理、管理员强制吊销、以及全局移动端接入策略配置 |
| `POST /api/auth/qr-login`<br/>`GET /api/auth/qr-login/{loginId}/status`<br/>`POST /api/auth/qr-login/{loginId}/confirm`<br/>`POST /api/auth/qr-login/{loginId}/reject` | 前两者公开；确认/拒绝需已绑定设备 SM2 签名 | 远程扫码登录 `https://pudding.morenote.top`：登录页生成 90s 二维码 `{ v:1, kind:"pudding_web_login", server, loginId, challenge, expiresAtUtc }` → 已绑定 App 扫码展示浏览器/IP 摘要并经生物识别解锁 SM2 私钥签名确认 → 桌面登录页自动换取 Web 登录 Cookie/JWT 进入工作台 |

#### B. `ask_user_question` 核心非阻塞工具与回答唤醒 API

- **工具侧（API + CLI 双通道）**：
  - `PuddingRuntime` 内置工具 `ask_user_question`（默认对工作区 API 智能体开放）；
  - `Tools/StudioCliAgents/pudding-hub.mjs` MCP 同步暴露 `ask_user_question`（内部调服务端受控端点落库）；
  - 输入校验：`title`、`description`、`questions[]`（至少 1 题，`single_select` / `multi_select` 自动确保 `allowOther: true`，支持选项 `recommended: true`；支持 `free_text`）、可选 `images[]`（`{ url, caption }`）；
  - 非阻塞返回：`{ questionId, status: "pending", message: "Question dispatched to user; wait for user reply in next turn." }`。
- **用户侧 HTTP 端点**：
  - `GET /api/me/questions?workspaceId=...&status=pending` → 返回 `AgentQuestionDto[]`（支持数组或 `{ items }`）；
  - `GET /api/me/questions/{questionId}` → 返回单张 `AgentQuestionDto`；
  - `POST /api/me/questions/{questionId}/answer` → 请求 `{ idempotencyKey, answers: [{ questionId, selectedOptionIds?, otherText?, freeText? }], overrideFeedback? }` → 返回 `{ questionId, status: "answered", deliveryState: "woken"|"queued", targetSessionId, deliveredMessageId }`；已被他端作答返回 `409 { code: "already_resolved", resolvedByClient, resolvedAtUtc }`。
- **唤醒语义**：将回答格式化为清晰 Markdown 用户消息（含原问题标题、每题选择与自定义意见），通过平台消息路由投递至原 `(workspaceId, agentId, sessionId)`：空闲时发起新一轮 Turn 唤醒 API/CLI 智能体，忙碌时进入平台既有消息排队引擎，严禁叠单或丢单。

#### C. 审批扩展、临时租约、热点与统一待办/焦点/WS

| 方法与路径 | 说明 |
|---|---|
| `POST /api/sessions/{sessionId}/decide` | 兼容 `allow_once/always_allow/deny` + 新增 `approve/approve_lease/reject`、`leaseMinutes`、`leaseScope`、`comment`、`suggestAutoRule`、`idempotencyKey`、`deviceSignature`（高危 SM2 验签） |
| `GET /api/me/approval-hotspots`<br/>`POST /api/approval-rules/promote`<br/>`POST /api/me/approval-hotspots/{hotspotId}/dismiss` | 拉取 24h 高频人工审批热点；`{ hotspotId, scope }` 一键写入 `/api/tool-approval/allowlist` 规则并标记已晋升 |
| `GET /api/tool-approval/leases`<br/>`DELETE /api/tool-approval/leases/{leaseId}` | 查看当前生效临时放行租约并支持提前回收 |
| `GET /api/me/attention-inbox?workspaceId=...` | 聚合返回 `{ questions, approvals, taskConfirmations, blockedAlerts, approvalHotspots }` |
| `GET / PUT /api/me/attention-preferences` | 4 档提醒级别（默认 `muted`）、`desktopEscalationSeconds`、`quietHours`、`lockScreenRedact`、`channels` |
| `POST /api/me/presence/heartbeat` | 上报 `{ deviceId, clientKind, focusState, activeWorkspaceId, activeSessionId, activeTaskId }` |
| `WSS /ws/mobile/attention` | 设备 SM2 签名握手；推送 `{ eventId, eventType, workspaceId, occurredAtUtc, payload }`；支持全端 `attention.resolved` 撤回与 App 离线 > 30s 自动降级飞书通道兜底 |

---

## 三、服务端 Web 管理界面与用户账号界面设计方案

### 3.1 用户账号安全页改造（`/account/security`）

在现有 [AccountSecurity](../../Source/PuddingPlatformAdmin/src/pages/account/security/index.tsx) 中（紧邻「两步验证 TOTP」与「通行密钥 Passkey」卡片），新增 **「PuddingMobile 移动 App 与国密 SM2 设备」** 专属卡片：

```text
┌──────────────────────────────────────────────────────────────────────┐
│ 📱 PuddingMobile 移动 App（国密 SM2 设备密钥）      [+ 绑定新手机 App] │
├──────────────────────────────────────────────────────────────────────┤
│ 说明：手机本地安全区生成 SM2 私钥，不存密码；绑定后可接收推送审批、    │
│ 回答智能体提问，并扫码免密登录本平台。                                 │
│                                                                      │
│ 设备名称        平台      算法   公钥指纹            在线状态    操作  │
│ Pixel 9 Pro    Android   SM2   A1:B2:C3:D4:E5:F6  ● 在线(5s前) [吊销] │
│ iPhone 16      iOS       SM2   9C:10:4E:88:21:0A  ○ 离线(2h前) [吊销] │
└──────────────────────────────────────────────────────────────────────┘
```

- **「绑定新手机 App」三步弹窗**：
  1. **扫码阶段**：调用 `POST /api/mobile/enrollments` 渲染 `QRCode`（120 秒倒计时，过期支持一键刷新），下方折叠提供 **手动配对码（`enrollmentId:challenge` 一键复制）**；
  2. **核对阶段**：轮询 `/web-status` 检测到手机已扫码 `claim` 后，弹窗自动切为大号 **6 位视觉核对码（如 `482 910`）** + 手机名 + 平台 + SM2 公钥短指纹，用户核对手机屏幕一致后点击 **「确认授权」**（`/approve`）或 **「拒绝」**（`/reject`）；
  3. **完成阶段**：提示绑定成功并刷新设备列表。

### 3.2 登录页改造（`/user/login`）— 远程扫码登录（SM2 SSO）

在现有 [Login](../../Source/PuddingPlatformAdmin/src/pages/user/login/index.tsx) 账号密码与通行密钥登录区新增 **「App 扫码登录」** 切换入口：
- 点击后调用 `POST /api/auth/qr-login` 展示 90 秒有效二维码（`kind: "pudding_web_login"`）；
- 轮询 `/api/auth/qr-login/{loginId}/status`：已绑定手机 App 扫码并经指纹/面容调用 SM2 私钥签名确认后，登录页展示「已扫码确认，正在进入工作台…」并自动完成登录跳转；过期支持点击二维码刷新。

### 3.3 系统管理界面新增（`/system-config/mobile-devices` · 管理员专用）

在系统配置菜单下新增 **「移动端与设备治理」** 页面（仅 `admin` 可见），包含两个页签：
1. **全局已绑定设备台账**：跨用户查看全部已绑定手机（归属账号、设备名、平台、算法 `SM2 / 旧算法警告`、最后心跳与 IP、状态），支持按用户/状态搜索与管理员 **「强制吊销」**（应对手机丢失或员工离职）；
2. **移动端接入与升级策略**：配置是否开启移动 App 接入、是否允许扫码登录 Web、对外标准服务域名（默认 `https://pudding.morenote.top`）、AccessToken/RefreshToken 有效期、桌面超时升级默认秒数与 App 离线自动降级飞书兜底阈值（默认 `30s`）。

### 3.4 工具审批管理页升级（`/tool-approval/allowlist`）与 Chat/收件箱内联体验
- **`/tool-approval/allowlist` 顶部新增两张治理卡**：
  - **低打扰健康度卡**：7 天自动放行率、人工审批打扰次数、高频待优化建议（点击「一键收编白名单」调用 `POST /api/approval-rules/promote`）；
  - **生效中临时放行租约表**：展示智能体、工具名、作用域、剩余时长，支持管理员/用户随时「提前回收」；
- **Chat 顶栏 & 收件箱**：落地 4 档提醒开关（默认 `禁止提示音提醒`）、HTML5 焦点通知、以及与 App 状态双向同步的 Web 端 `AskUserQuestionCard` 与扩展版 `ApprovalCard`（允许 / 允许 XX 分钟 / 拒绝 + 附言 + 规则晋升开关）。

---

## 四、并行施工拆单与验收门禁

为最大化吞吐并避免文件冲突，按以下 4 路并行拆解：

| 任务 | 负责方 | 写范围与交付 |
|---|---|---|
| **S3（`b95093ca`）· 移动端认证（SM2）、审批租约热点、收件箱与 WS 推送后端** | **`Codex助手2`**（独立 worktree） | `PuddingCrypto` SM2 验签接入、`mobile_device_*` & `mobile_qr_logins` 表与 API、扩展 `ApprovalController` 解决 `approve/approve_lease/reject` 冲突、临时租约与热点晋升、`attention-inbox/preferences/presence`、`WSS /ws/mobile/attention` 与飞书兜底、完整单测与修改日志 |
| **S1（`b8d5ef01`）· `ask_user_question` 核心非阻塞工具（API+CLI）与唤醒闭环** | **`Codex 助手`**（独立 worktree） | `agent_user_questions` 表、`PuddingRuntime` 内置工具 + `pudding-hub.mjs` MCP 暴露、`/api/me/questions*` 与 409 幂等、回答组装用户消息唤醒原 API/CLI 智能体（忙时排队）、完整单测与修改日志 |
| **S2（`52b45cf7`）· 服务端 Web 账号/管理/审批界面、4 档提醒与移动端 Web 适配** | 前端智能体（独立 worktree） | `/account/security` SM2 设备绑定与吊销、`/user/login` 扫码登录、`/system-config/mobile-devices` 管理员治理、`/tool-approval/allowlist` 租约与热点看板、Chat 4 档提醒（默认静音）与 HTML5 焦点通知、Web 端 `AskUserQuestionCard` + 扩展审批卡、移动端 Web 竖屏适配 |
| **F6（新增子任务）· Flutter App 升级国密 SM2 私钥存储与扫码登录确认** | 外部 Windows Codex 客户端 | 将 `Source/PuddingMobileApp/lib/core/auth/device.dart` 从 Ed25519 升级为 SM2（安全区加密存储 32 字节 SM2 私钥 + SM3 指纹），并把「扫一扫」接入 `POST /api/auth/qr-login/{id}/confirm` 实现手机扫码登录 `https://pudding.morenote.top` |
