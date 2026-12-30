---
title: PuddingStudio 全栈网络攻击面与安全复审报告（基于最新代码）
author: default.global_general-assistant.24c43a7634b34f8795768aa3d06ce10d
date: 2026-12-25
last_reviewed: 2026-12-30
status: active
description: "基于最新源码与已暂存安全改动，重新全面审计 PuddingStudio 的网络边界、API、登录/MFA/Passkey/Bootstrap、WebView2 与前端高危界面，列出风险等级、攻击路径、与旧版评估报告的差异对比及 P0-P3 改造优先级。"
categories: [docs, audit]
tags: [security, audit, attack-surface, auth, api, websocket, webhook, keyvault, frontend]
related_docs:
  - Docs/09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面评估报告.md
  - Docs/13_runbooks/Nginx-CDN-安全反代与内外API隔离配置.md
related_files:
  - Source/PuddingHost/Hosting/PuddingApplicationHost.cs
  - Source/PuddingHost/Extensions/PuddingWebApplicationExtensions.cs
  - Source/PuddingStudio.Api/Controllers/WebhookController.cs
  - Source/Pudding.Connectors/WebhookConnector.cs
  - Source/PuddingStudio.Api/Controllers/WebSocketController.cs
  - Source/Pudding.Connectors/WebSocketConnector.cs
  - Source/PuddingStudio.Api/Controllers/FakeLlmController.cs
  - Source/PuddingPlatform/Services/ApiSurfacePolicy.cs
  - Source/PuddingPlatform.Api/Services/LoginBruteForceGuard.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.Mfa.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.Passkeys.cs
  - Source/PuddingPlatform.Api/Controllers/Api/BootstrapApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/KeyVaultController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AppRoleApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ChannelProviderApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/SkillPackageApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/SkillHubController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/ToolApprovalAdminApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/BuildIdentityApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/UserAvatarApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/SessionEventsController.cs
  - Source/PuddingDesktop.Guardian/GuardianHttpServer.cs
  - Source/PuddingMcpServer/McpServerMiddleware.cs
slug: audit-2026-12-25-puddingstudio-attack-surface-reassessment
draft: false
---

# PuddingStudio 全栈网络攻击面与安全复审报告（基于最新代码）

> 关联任务卡：`b42e0c7727104b0c839d72a8e6b843a6`（复审）· 基线评估卡：`35eb8c2da6f947e1934ae42660b70fd4`
> 复审基准：当前工作区 HEAD `2e458b0` 及暂存区全部安全改动（包含 MFA/Passkey、工作区归属隔离、`ApiSurfacePolicy`、全局 `FallbackPolicy` 与 `LoginBruteForceGuard`）。
> 对比基线：[旧版评估报告](2026-12-25-PuddingStudio-全栈安全与攻击面评估报告.md)（审计的是 P0 加固前旧代码）。
> 部署拓扑：`Internet → CDN → Nginx (HTTPS) → 本机 Core (HTTP 0.0.0.0)`；同时存在本机 `Guardian (127.0.0.1:8200)`、`Local Hub MCP (127.0.0.1:<port>)` 与 Desktop `WebView2` 宿主通道。
> 安全声明：本报告为防御性源码审计，不包含任何可利用脚本、攻击载荷、真实密钥、API Key 或 ControlToken。

---

## 一、执行摘要

本轮基于最新源码全量扫描了 `PuddingHost`、`PuddingPlatform`、`PuddingRuntime`、`PuddingController` 共 **145 个控制器**，并逐一复核了认证/MFA/Passkey、Bootstrap、WebSocket/Webhook 连接器、边缘反代隔离策略（`ApiSurfacePolicy`）、前端渲染/存储/WebView2 桥接、Guardian 与 Local Hub MCP。

### 核心结论
1. **旧版最严重的「全局无 `FallbackPolicy`」根因缺陷已修复**，13 个高危内部/配置控制器已补 `[Authorize(Roles = "admin")]`，MFA（TOTP）、WebAuthn Passkey 与工作区权限过滤（`WorkspaceRouteAuthorizationFilter`）质量显著提升。
2. **但当前最新代码仍存在 3 项 Critical（严重）与 8 项 High（高危）漏洞**，主要集中在 **匿名入站连接器鉴权绕过** 与 **已登录普通用户垂直/水平提权**：
   - **Critical**：`WebhookConnector` 省略签名头即完全跳过 HMAC 验签且失败日志泄露合法签名；`WebSocketController/Connector` 匿名直连并无条件信任客户端自报的 `{"type":"auth","user":"admin"}`；`KeyVaultController` 未限 `admin` 角色，任意普通登录用户均可读取/注入全平台明文密钥。
   - **High**：`AppRoleApiController`、`ChannelProviderApiController`、`SkillPackageApiController`、`SkillHubController` 缺失 `admin` 门槛；`ToolApprovalAdminApiController` 存在跨工作区 `ruleId` IDOR；`BootstrapApiController` 在外网拓扑下无 Loopback/隔离限制；JWT 全生命周期不可吊销且 `localStorage` 明文存储；`LoginBruteForceGuard` 存在 `X-Forwarded-For` 首跳与 LRU 驱逐绕过/共享桶 DoS；`ApiSurfacePolicy` 内部前缀覆盖不全且有 fail-open 分支；LLM Provider `BaseUrl` 无 SSRF 防护。

| 风险等级 | 数量 | 代表条目 |
|---|---:|---|
| **Critical（严重）** | 3 | Webhook 缺头绕过 HMAC 与日志泄密；WebSocket 伪造 `auth` 冒充任意用户；KeyVault 无 `admin` 角色导致任意用户窃取全平台明文密钥 |
| **High（高危）** | 8 | 角色/渠道/插件包/SkillHub 缺失 `admin`；工具审批白名单 IDOR；Bootstrap 抢注窗口；JWT 不吊销与 `localStorage` 存储；登录限流代理头/LRU/共享桶风险；`ApiSurfacePolicy` 漏前缀与 fail-open；LLM `BaseUrl` SSRF |
| **Medium（中危）** | 7 | BuildIdentity 匿名泄完整路径/主机名；用户头像枚举；流指标匿名暴露；FakeLLM 未限开发态；缺 CSP/HSTS/Query 日志敏化；CORS/WS Origin/Guardian Host 残余面；Webhook 无体大小限制及 `PuddingController` 旧引用 |
| **Low（低危）** | 5 | `/health` 信息披露（含哈希 bug）；MFA/Passkey 共享限流键误锁；前端 SVG 注释不一致与桥接约束；外部渠道提示词注入残余；默认文档口令卫生 |

---

## 二、与旧版报告的差异对比（已修复复核）

| 旧版报告条目 | 当前代码状态 | 复核证据与评价 |
|---|---|---|
| C-01 缺失全局 `FallbackPolicy` | **已修复** | `Source/PuddingHost/Hosting/PuddingApplicationHost.cs:206-208` 已设 `RequireAuthenticatedUser()` |
| C-02~C-05 未授权 Agent 执行/原生能力/插件上传/LLM 与语音配置篡改 | **已修复** | 13 个高危控制器已补 `[Authorize(Roles = "admin")]`（含 `RuntimeExecute`、`NativeCapability`、`PluginCatalog`、`RuntimeSession`、`P2p`、`HttpConnector`、`GatewayDiagnostics`、`LlmProvider`、`LlmModel`、`VoiceProviders`、`Capability`、`Global/WorkspaceAgentTemplate`） |
| H-02 登录无爆破限流 | **部分修复** | 已引入 `LoginBruteForceGuard` 与 `Auth:TrustedProxy` 校验，但仍存在代理头首跳/LRU 驱逐/未配代理共享桶 DoS（见 **H-06**） |
| H-03 HTTP Connector 无认证 / WS 无 Origin 校验 | **部分修复** | `HttpConnectorController` 已限 `admin`；**但 `WebSocketController`/`Connector` 仍为 Critical（见 C-02），`WebhookConnector` 另有新发现的 Critical（见 C-01）** |
| H-04 会话/目录匿名泄露 | **大部分修复** | `AgentChat`、`ToolCatalog`、`PanelCanvas`、`AgentTemplate`、`AgentAvatar` 已补 `[Authorize]`；`WorkspaceRouteAuthorizationFilter` 覆盖路由/查询/请求体归属 |
| H-05 Bootstrap 抢注 | **未修复** | 仍为 `[AllowAnonymous]`，无 Loopback 限制，也未纳入 `ApiSurfacePolicy`（见 **H-04**） |
| H-06 JWT 不吊销 + `localStorage` | **未修复** | 改密/退出/启停 MFA/禁用账号均不吊销已签发 JWT；`/api/currentUser` 未查 `IsEnabled`（见 **H-05**） |
| M-01 缺失安全响应头 | **部分修复** | 已加 `nosniff`、`X-Frame-Options: SAMEORIGIN`、`Referrer-Policy`；仍缺 `CSP`、`HSTS`、`Permissions-Policy`（见 **M-05**） |
| M-02 `VisionArtifact` / `SessionEvents` / `FakeLlm` 匿名 | **部分修复** | `VisionArtifactApiController` 已改为 `[Authorize]`；`SessionEvents` `/api/sessions/metrics` 与 `FakeLlmController` 仍 `[AllowAnonymous]`（见 **M-03/M-04**） |
| M-03 前端 `dangerouslySetInnerHTML` SVG 面 | **已收敛（复核通过）** | `DraftPanel.tsx:31-38` 与 `VariantsPanel.tsx:171` 均使用 `DOMPurify(USE_PROFILES: { svg: true, svgFilters: true })`；`SandboxedHtml.tsx:46-79` 使用 `sandbox=""` + 严格 CSP meta |

> **新增正向安全证据**：`AuthApiController.Mfa.cs` / `UserMfaStore.cs`（AES-GCM + HKDF 派生密钥 + 时间步防重放 + 8 组哈希恢复码）、`PasskeyService.cs`（WebAuthn RP ID/Origin/UV/UserHandle 恒定时间校验 + 签名计数器）、`RealtimeVoiceController` 与 `RealtimeDesktopSessionController`（一次性首帧 WS 票据 + 同源 Origin 校验）、`UserAvatarApiController`（图片路径需登录 + `nosniff`）、`PresetAvatarController`（仅白名单 PNG）、`External/V1/ExternalApiGateFilter.cs`（默认关闭返回 404，非回环强制 HTTPS）、`McpServerMiddleware.cs`（Host/Origin 校验、Bearer、身份字段拒绝、体大小上限）、`GuardianHttpServer.cs`（回环 + 拒绝 Origin + 恒定时间令牌比对 + 未认证状态脱敏）。

---

## 三、全栈攻击面总表

| 攻击面 / 界面 | 路由 / 监听 | 当前鉴权 | 关键风险编号 |
|---|---|---|---|
| **Core REST / Admin SPA** | `0.0.0.0:8080`（经 CDN/Nginx HTTPS 反代） | `FallbackPolicy` + JWT / External Token / SkillHub Key | H-05, H-07, M-05, M-06 |
| **Webhook 入站** | `POST /webhook/{channelId}` | `[AllowAnonymous]` + 可选 HMAC | **C-01**, M-07 |
| **Gateway WebSocket** | `GET /ws/connect` | `[AllowAnonymous]`，无 Origin/真校验 | **C-02** |
| **KeyVault 密钥管理** | `/api/keyvault/*` | 仅 `[Authorize]`（缺 `admin`） | **C-03** |
| **角色 / 渠道 / 插件包 / SkillHub** | `/api/roles`、`/api/channel-providers`、`/api/skill-packages`、`/api/skill-hub` | 仅 `[Authorize]` 或 `SkillHubClient` | H-01, H-02 |
| **工具审批管理界面与 API** | `/tool-approval/*`、`/api/tool-approval/*` | `[Authorize]`（单条缺归属） | H-03 |
| **初始化界面与 API** | `/bootstrap`、`/api/bootstrap/*` | `[AllowAnonymous]` | H-04 |
| **登录 / 安全设置界面** | `/user/login`、`/account/security` | 匿名 / `[Authorize]` + 限流 + MFA/Passkey | H-05, H-06, L-02, L-05 |
| **LLM / 语音 / 插件配置界面** | `/llm-resource-pool`、`/voice-models`、`/capability-management`、`/skill-management` | `admin` 角色 | H-08 |
| **聊天与预览界面** | `/chat`、`/workflows`、`/doc-preview`、`/deliverable-preview` | `[Authorize]` + 工作区只读校验 + DOMPurify/Sandbox | H-05, L-03, L-04 |
| **系统信息 / 诊断 / 测试桩** | `/api/system/build-identity`、`/api/sessions/metrics`、`/__fake_llm/*`、`/health` | `[AllowAnonymous]`（FakeLlm 靠 `ApiSurfacePolicy`） | M-01, M-03, M-04, L-01 |
| **本机控制面** | `/internal/desktop/*`、Browser Bridge WS、`Guardian:8200`、`MCP` | 回环 + 令牌 / Host & Origin 校验 | M-06 |

---

## 四、详细风险分级清单（基于最新源码实证）

### 4.1 Critical（严重）

#### C-01：`WebhookConnector` 缺签名头直接绕过 HMAC 验签、密钥复用 `Jwt:Key` 且日志泄密
- **证据位置**：
  - `Source/PuddingStudio.Api/Controllers/WebhookController.cs:12,24-54`（`[AllowAnonymous]`）
  - `Source/Pudding.Connectors/WebhookConnector.cs:45-47,153-156,170-175`
- **攻击路径**：
  1. 前置条件：攻击者可访问 `POST /webhook/{channelId}`（该路由未受 `FallbackPolicy` 与 `ApiSurfacePolicy` 阻断）。
  2. 利用步骤：`HandleIncomingAsync` 仅在 `!string.IsNullOrWhiteSpace(signatureHeader)` 时才调用 `VerifySignature`。攻击者只要**省略** `X-Webhook-Signature` 与 `X-Hub-Signature-256` 请求头，即可完全跳过验签并注入伪造 `webhook_event`（含任意 `X-Session-Id` 污染会话）。
  3. 放大风险：① `VerifySignature` 使用 `string.Equals` 而非常量时间比对；② 验签失败时 `LogWarning` **直接打印客户端传入的 `Expected` 与服务端算出的合法 `Computed` 签名**；③ 若未配置 `Webhook:SigningSecret`，代码自动回退复用 `Jwt:Key` 作为 HMAC 密钥，违反密钥隔离原则。
- **影响范围**：外部未授权消息注入、会话污染、潜在 HMAC 密钥/签名泄露与间接驱动 Agent 工作流。

#### C-02：`WebSocketController` + `WebSocketConnector` 匿名直连并无条件信任自报 `auth` 帧
- **证据位置**：
  - `Source/PuddingStudio.Api/Controllers/WebSocketController.cs:14-48`（`[AllowAnonymous]`）
  - `Source/Pudding.Connectors/WebSocketConnector.cs:77-81,132-164`
- **攻击路径**：
  1. 前置条件：攻击者可访问 `/ws/connect`（且无 `Origin` 头校验）。
  2. 利用步骤：控制器直接接受 WebSocket 连接并读取 `HttpContext.Items["AuthUser"]`（代码内未见任何前置中间件填充该键）；连接建立后，服务端对首帧不强制认证，直接允许以 `"anonymous"` 投递消息至 `_context.OnEventReceived`；若客户端发送 `{"type":"auth","user":"admin"}`，`WebSocketConnector` **不做任何签名校验**即无条件执行 `conn.AuthenticatedUser = user`。
- **影响范围**：未授权冒充任意用户（含 `admin`）向网关事件链路注入消息、跨站 WebSocket 劫持（CSWSH）及会话污染。

#### C-03：`KeyVaultController` 缺失 `Roles = "admin"`，任意普通登录用户可读取全平台明文密钥
- **证据位置**：`Source/PuddingPlatform/Controllers/Api/KeyVaultController.cs:14-149`
- **攻击路径**：
  1. 前置条件：攻击者拥有任意低权限普通 `user` 账号。
  2. 利用步骤：`KeyVaultController` 仅标注 `[Authorize]`，未限制 `admin` 角色且无工作区隔离。普通用户可调用：
     - `GET /api/keyvault/secrets` 与 `GET /api/keyvault/usage` 枚举全部密钥 ID、名称及引用位置；
     - `GET /api/keyvault/secrets/{id}?confirm=true` 直接获取任意密钥明文（LLM API Key、渠道密钥等）；
     - `POST /api/keyvault/inject` 传入含 `{{vault:<name>}}` 的文本直接还原任意密钥明文；
     - `POST / PUT / DELETE /api/keyvault/secrets` 创建、覆盖或删除全平台密钥。
- **影响范围**：全平台凭据失窃、LLM/渠道账单盗用、供应链与配置劫持（等价于垂直提权至系统级）。

---

### 4.2 High（高危）

#### H-01：`AppRoleApiController` 与 `ChannelProviderApiController` 缺失 `admin` 角色
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/AppRoleApiController.cs:12-89`（仅 `[Authorize]`）
  - `Source/PuddingPlatform/Controllers/Api/ChannelProviderApiController.cs:9-39`（仅 `[Authorize]`）
- **攻击路径**：任意普通用户可直接 `POST/PUT/DELETE /api/roles` 篡改自定义角色与权限集合；也可 `GET/PUT /api/channel-providers/{providerId}` 读取并修改全局渠道服务商配置（飞书、Slack 等）。
- **影响范围**：全局 RBAC 数据污染、渠道连接器配置被篡改或 hijacking。

#### H-02：`SkillPackageApiController` 与 `SkillHubController` 权限过宽及对象键风险
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/SkillPackageApiController.cs:13-147`（仅 `[Authorize]`）
  - `Source/PuddingPlatform/Services/MinioStorageService.cs:90-91`
  - `Source/PuddingPlatform/Controllers/Api/SkillHubController.cs:15-156`（`SkillHubClient` 策略）
- **攻击路径**：
  1. 任意普通登录用户可上传/覆盖/删除最大 **200MB** 的 `.zip`/`.tar.gz` 技能包，造成存储耗尽或向全局技能包投毒。
  2. `UpdateFile`（`PUT /api/skill-packages/{skillPackageId}/file`）中的 `version` 参数未像 `skillPackageId` 那样做正则白名单校验，直接拼接进 `MinioStorageService.BuildObjectKey`（`skill-packages/{id}/{version}/{fileName}`），存在对象路径注入风险。
  3. `SkillHubController` 允许任何普通用户或仅持机器密钥的客户端执行全局发布、发版、改元数据及退役技能，缺乏管理员/作者归属检查。
- **影响范围**：全局技能供应链污染、对象存储路径污染与磁盘/流量 DoS。

#### H-03：`ToolApprovalAdminApiController` 跨工作区 IDOR 与审批白名单提权
- **证据位置**：`Source/PuddingPlatform/Controllers/Api/ToolApprovalAdminApiController.cs:81-150`
- **攻击路径**：`GET /api/tool-approval/allowlist/{ruleId}` 与 `DELETE /api/tool-approval/allowlist/{ruleId}` 未校验 `existing.WorkspaceId` 与当前用户权限（`DELETE` 无 `workspaceId` 参数，`WorkspaceRouteAuthorizationFilter` 无法拦截）；`PUT` 仅校验请求体传入的 `request.WorkspaceId`，未核对原记录 `existing.WorkspaceId`，可将其他工作区或全局规则覆盖。此外，具备工作区 `Write`（非 `Manage`）权限的成员即可新增允许自动放行的工具审批规则。
- **影响范围**：跨工作区查看/禁用/覆盖安全审批规则，绕过人工审批防线。

#### H-04：`BootstrapApiController` 在外网反代拓扑下无 Loopback 与隔离保护
- **证据位置**：`Source/PuddingPlatform/Controllers/Api/BootstrapApiController.cs:20-23,44-160`
- **攻击路径**：新部署或重置 `D:\data` 后（`Bootstrap:Initialized=false`），由于 `/api/bootstrap/*` 未列入 `ApiSurfacePolicy.InternalPrefixes`、无 `IPAddress.IsLoopback` 校验且无速率限制，公网访客可抢先调用 `POST /api/bootstrap/complete` 或 `POST /api/bootstrap/admin` 注册首位管理员，并可同时写入自定义 LLM `BaseUrl`。
- **影响范围**：系统初始化窗口期即完全丧失控制权。

#### H-05：JWT 全生命周期不可吊销、不校验 `IsEnabled`，且 `localStorage` 明文存储
- **证据位置**：
  - `Source/PuddingHost/Hosting/PuddingApplicationHost.cs:175-192`（无 `OnTokenValidated`）
  - `Source/PuddingPlatform/Controllers/Api/AuthApiController.cs:100-139,141-184`
  - `Source/PuddingPlatformAdmin/src/app.tsx:82`、`requestErrorConfig.ts:155`、`services/platform/api.ts`、`pipelineApi.ts:412`
- **攻击路径**：用户点击退出、修改密码、开启/关闭两步验证，或管理员禁用某账号后，此前签发的所有 JWT 在 `ExpiryHours` 过期前依然有效；`/api/currentUser` 也未拦截 `IsEnabled == false` 的用户。前端将 JWT 存于 `localStorage.pudding_token`，一旦发生任意 XSS 即可直接窃取长期凭证。
- **影响范围**：凭证泄露后无法即时止血，被禁用账号仍可继续操作。

#### H-06：`LoginBruteForceGuard` 代理头首跳信任、LRU 驱逐与未配代理共享桶 DoS
- **证据位置**：
  - `Source/PuddingPlatform/Services/LoginBruteForceGuard.cs:15,61-75,119-131`
  - `Source/PuddingPlatform/Controllers/Api/AuthApiController.Mfa.cs:18-28`
- **攻击路径**：
  1. `ResolveClientIp` 取 `X-Forwarded-For` **首跳**（`Split(',')[0]`）。若 `CDN → Nginx` 采用 `proxy_add_x_forwarded_for` 追加而非覆盖客户端自带头，攻击者可每请求伪造不同首跳 IP 绕过按 IP 限流。
  2. `MaxTrackedKeys = 4096` 超限时按最久未访问批量淘汰 1/4 桶，攻击者用大量随机用户名可挤掉目标桶。
  3. 若生产未显式配置 `Auth:TrustedProxy`（仓内配置模板未见默认值），所有经 Nginx 代理的用户共享 `127.0.0.1` 作为 `ClientIp`，攻击者只需失败 20 次即可将**全站登录与 Passkey 入口锁死 10 分钟**。
- **影响范围**：可导致限流绕过（撞库）或全站认证拒绝服务（DoS）。

#### H-07：`ApiSurfacePolicy` 内部前缀覆盖不全且存在 fail-open 分支
- **证据位置**：`Source/PuddingPlatform/Services/ApiSurfacePolicy.cs:22-32,61-77`
- **攻击路径**：
  1. 当前 `InternalPrefixes` 仅包含 8 个前缀，遗漏了 `/api/plugins`、`/api/tool-plugins`、`/api/llm/providers`、`/api/voice-providers`、`/api/capabilities`、`/connector/http`、`/api/diagnostics`、`/api/admin/*`（如 `storage`/`index`/`log-level`/`sub-agent-pool`/`access-tokens`/`agent-adapters`）、`/api/filesystem`、`/api/keyvault`、`/api/bootstrap`。
  2. `IsExternalOrProxiedRequest` 在 `RemoteIpAddress is null` 时返回 `false`（fail-open），且若 Nginx 某 `location` 漏传 4 个转发头，也会被误判为本机直连放行。
  3. 仅基于原始 `PathString` 前缀匹配，未显式归一多重斜杠或编码边界（建议同时收紧前置 Nginx 白名单）。
- **影响范围**：反代配置漂移时内部高危管理接口仍可能暴露于外网。

#### H-08：LLM Provider `BaseUrl` 缺乏 SSRF 出站校验
- **证据位置**：
  - `Source/PuddingPlatform/Services/LlmProviderFileService.cs:142,195,252,691-714`
  - `Source/PuddingPlatform/Controllers/Api/LlmProviderApiController.cs:88-110`
- **攻击路径**：`CreateProvider` / `UpdateProvider` / `BootstrapComplete` 接受任意 `BaseUrl`，`GetBalanceAsync` 与 LLM 网关直接向该地址发起出站 HTTP 请求（并携带 Bearer 凭据）。若管理员账号被接管或误配，可被用于探测内网端口、访问本机 `127.0.0.1` 未保护服务或云元数据地址（`169.254.169.254`）。
- **影响范围**：SSRF 内网探测与敏感凭据外泄。

---

### 4.3 Medium（中危）

| 编号 | 风险摘要 | 证据位置 | 说明 |
|---|---|---|---|
| **M-01** | BuildIdentity 匿名泄露完整目录路径与主机名 | `Source/PuddingPlatform/Controllers/Api/BuildIdentityApiController.cs:73-76` | 注释称不返回完整路径，但实际返回了 `baseDirectory`、`contentRoot`、`machineName`、`processId`、`runtimeVersion` 与核心 DLL SHA256/MVID |
| **M-02** | 用户头像接口匿名枚举用户 | `Source/PuddingPlatform/Controllers/Api/UserAvatarApiController.cs:53-70` | `GET /api/users/{userId}/avatar` 对存在/不存在返回 200/404，泄露账号存在性与 `updatedAt` |
| **M-03** | 流指标端点匿名暴露 | `Source/PuddingPlatform/Controllers/Api/SessionEventsController.cs:325-336` | `GET /api/sessions/metrics` 仍带 `[AllowAnonymous]` |
| **M-04** | `FakeLlmController` 未限定开发态注册 | `Source/PuddingStudio.Api/Controllers/FakeLlmController.cs:14-18` | 生产构建仍映射 `/__fake_llm/v1/chat/completions`，仅靠 `ApiSurfacePolicy` 阻断；若设 `AllowExternalInternalApi=true` 即暴露 |
| **M-05** | 缺少 `CSP`/`HSTS`/`Permissions-Policy`，HTTP 日志记录 `RequestQuery` | `PuddingWebApplicationExtensions.cs:25-33`、`PuddingApplicationHost.cs:106-114` | 需补 `Content-Security-Policy`（含 `frame-ancestors 'self'`）、HTTPS 下 `HSTS`；`HttpLoggingFields.RequestQuery` 易记录含敏感参数的查询串 |
| **M-06** | CORS 多本地端口 + `AllowCredentials()`；WS 缺全局 `AllowedOrigins`；Guardian 未校 `Host` | `PuddingApplicationHost.cs:130-141`、`PuddingWebApplicationExtensions.cs:75-78`、`GuardianHttpServer.cs:55-65` | 本机他服务占用 3000/8000 等端口可跨域携凭据；Guardian 建议参照 `McpHostGuard` 增加 `Host` 白名单消除 DNS Rebinding 残余 |
| **M-07** | Webhook 无体大小上限 & `PuddingHost.csproj` 仍引用旧 `PuddingController` | `WebhookController.cs:27`、`PuddingHost.csproj:53` | `ReadToEndAsync` 无 `[RequestSizeLimit]` 有 OOM/DoS 风险；`PuddingController` 含 13 个无 `[Authorize]` 控制器（当前未 `AddApplicationPart` 挂载，但建议移除多余引用避免误挂） |

---

### 4.4 Low（低危）

- **L-01 `/health` 匿名信息披露与哈希 Bug**：`PuddingWebApplicationExtensions.cs:181-217` 匿名返回 `version`、`imageHash`、`buildTime`（且循环内 `sha.ComputeHash` 每次重置，仅反映最后一个 DLL）。
- **L-02 MFA/Passkey 共享限流键误锁**：`AuthApiController.Mfa.cs:66` 使用全局 `"expired-mfa"`，`AuthApiController.Passkeys.cs:10` 使用 `"passkey-login"`；在未配 `TrustedProxy` 时易误锁他人。
- **L-03 前端 SVG 净化注释与 WebView2 桥接约束**：`MermaidBlock.tsx:155` 注释声称“唯一允许 `dangerouslySetInnerHTML`”，但 `DraftPanel.tsx:53` 与 `VariantsPanel.tsx:171` 亦在使用（均已过 `DOMPurify`，建议抽离统一 `sanitizeSvg()`）。`shellBridge.ts` 当前仅允许白名单消息且 fail-closed，未来新增协议须保持同等来源与字段校验。
- **L-04 外部渠道 Prompt Injection 残余面**：经显式开关与审批层控制，持续保持“外部内容视为数据、不得提升工具权限”。
- **L-05 默认开发口令卫生**：仓库开发文档记录了默认口令，生产环境初始化须强制自定义强口令且禁用默认口令登录。

---

## 五、改造优先级路线图（P0 ～ P3）

### P0 — 立即止血（1 天内，堵死全部 Critical 与核心提权）
| 编号 | 改造项 | 方案要点 | 验收判据 |
|---|---|---|---|
| **P0-1** | **修复 `WebhookConnector` 验签绕过与泄密** | `HandleIncomingAsync` 强制要求非空签名头（缺失直接拒绝）；改用 `CryptographicOperations.FixedTimeEquals`；删除日志中的 `Expected`/`Computed`；禁止回退复用 `Jwt:Key`；`WebhookController` 加 `[RequestSizeLimit]` | 无签名头请求返回 `401`；错误签名返回 `401` 且日志无合法签名 |
| **P0-2** | **加固 `WebSocketController` / `WebSocketConnector`** | 校验 `Origin`；未认证前禁止投递任何业务消息；删除盲信 `{"type":"auth","user":...}` 逻辑，改用与 `RealtimeVoiceController` 一致的一次性票据或真实签名验签（fail-closed） | 未认证/伪造 `auth` 帧发消息被拒绝且断开 |
| **P0-3** | **`KeyVaultController` 强制 `admin` 角色** | 类级改为 `[Authorize(Roles = "admin")]` 并纳入 `ApiSurfacePolicy.InternalPrefixes`（或仅限本机/内网管理面）；评估对 `/inject` 增加用途审计 | 普通 `user` JWT 请求全部 `/api/keyvault/*` 均返回 `403` |
| **P0-4** | **补齐角色/渠道/插件包/SkillHub 管理员边界** | `AppRoleApiController`、`ChannelProviderApiController`、`SkillPackageApiController` 加 `[Authorize(Roles = "admin")]`（或细粒度读写分离）；`SkillPackageApiController.UpdateFile` 对 `version` 做正则校验；`SkillHubController` 写操作限管理员或归属作者 | 普通用户写操作全部返回 `403`；含 `..` / `/` 的 `version` 返回 `400` |

### P1 — 短期加固（2～5 天，闭环越权、初始化、会话与限流）
| 编号 | 改造项 | 方案要点 | 验收判据 |
|---|---|---|---|
| **P1-1** | **修复 `ToolApprovalAdminApiController` IDOR** | `GET/PUT/DELETE allowlist/{ruleId}` 先读 `existing`，校验当前用户对其 `WorkspaceId` 具备 `Manage` 权限（`null` 全局规则限 `admin`）；新建/修改同样要求 `Manage` 或 `admin` | 跨工作区或普通 `Write` 成员操作他人/全局规则返回 `403` |
| **P1-2** | **`BootstrapApiController` 限 Loopback + 隔离** | 增加回环地址校验（或显式一次性初始化令牌）并加入 `ApiSurfacePolicy.InternalPrefixes`；补登录同级速率限制 | 带反代头或非回环请求访问 `/api/bootstrap/admin|complete` 返回 `403` |
| **P1-3** | **JWT 可吊销与 `IsEnabled` 实时校验** | 在 `AppUserEntity` 增 `TokenVersion`（或 `SecurityStamp`）并写入 Claim；`OnTokenValidated` 核对 `TokenVersion` 与 `IsEnabled`；退出/改密/启停 MFA/禁用账号时递增 | 退出/改密/禁用后旧 JWT 访问受保护 API 返回 `401` |
| **P1-4** | **收敛 `LoginBruteForceGuard` 与代理信任** | 显式配置并文档化 `Auth:TrustedProxy`（对齐 [Nginx 反代 runbook](../13_runbooks/Nginx-CDN-安全反代与内外API隔离配置.md)），Nginx 侧覆盖/规范 `X-Real-IP` 并配合 `limit_req`；锁定桶按优先级/过期时间而非无差别驱逐 | 伪造 `X-Forwarded-For` 首跳无法绕过限流；单用户失败不锁死全站 |
| **P1-5** | **补全 `ApiSurfacePolicy` 并改 fail-closed** | 补全遗漏的内部管理前缀（与子卡 `#0316cbbf` 对齐）；`RemoteIpAddress is null` 时返回 `true`（默认视为外部拦截）；移除或门控 `FakeLlmController` | 反代请求访问内部/管理前缀返回 `403`，生产默认访问 `/__fake_llm/*` 返回 `404` |
| **P1-6** | **出站 SSRF 防护（LLM Provider `BaseUrl`）** | 仅允许 `http/https`；非显式开发开关时阻断 Loopback、私网网段与 `169.254.169.254`（含 DNS 解析后 IP 校验与禁重定向到内网） | 配置指向 `127.0.0.1` 或元数据 IP 的 `BaseUrl` 在保存与余额查询时被拒 |

### P2 — 中期防御深化（1～2 周）
- **P2-1**：收紧 `BuildIdentityApiController`（移除 `baseDirectory`/`contentRoot`/`machineName`，或改为仅回环/`admin`）、`UserAvatarApiController` `GET` 去匿名或统一响应、`SessionEventsController` `/api/sessions/metrics` 移除 `[AllowAnonymous]`。
- **P2-2**：补充全局 `Content-Security-Policy`（含 `frame-ancestors 'self'`）、HTTPS 下 `HSTS` 与 `Permissions-Policy`；`UseHttpLogging` 去掉 `RequestQuery` 或做敏感键脱敏。
- **P2-3**：评估将 `pudding_token` 从 `localStorage` 迁移至 `HttpOnly; SameSite=Strict; Secure` Cookie + Anti-CSRF Token；生产态收敛 CORS 允许列表。
- **P2-4**：`GuardianHttpServer` 补 `Host` 白名单校验；清理 `PuddingHost.csproj` 对 `PuddingController` 的冗余引用（或将其移入独立隔离/迁移清单）。

### P3 — 常态化安全门禁
- **P3-1**：扩展 `ControllerAuthorizationAndBruteForceTests`，增加反射扫描断言：**所有非白名单敏感控制器必须要求 `admin` 或显式工作区授权，且不存在未登记的 `[AllowAnonymous]`**。
- **P3-2**：统一前端 `sanitizeSvg()` 公共工具并补恶意 SVG 单测，更新 `MermaidBlock.tsx` 过期注释；对外交付前检查无默认口令文档残余。
- **P3-3**：与子卡 `#0316cbbf`（内外 API 分离与 Nginx 白名单模板）和 `#96c3de37`（MFA/Passkey 后续收口）协同验收。
