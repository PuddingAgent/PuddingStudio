---
title: PuddingStudio 全栈网络攻击面与安全风险评估报告
author: antigravity
date: 2026-12-25
last_reviewed: 2027-01-01
status: active
description: "基于源码白盒审计 PuddingStudio 的外部网络攻击面、登录与鉴权漏洞、未授权 API、网络监听边界与前端风险，给出 Critical/High/Medium/Low 分级与 P0-P3 改造优先级。"
categories: [docs, audit]
tags: [security, audit, attack-surface, auth, api, network]
related_docs: []
related_files:
  - Source/PuddingHost/Hosting/PuddingApplicationHost.cs
  - Source/PuddingHost/Extensions/PuddingWebApplicationExtensions.cs
  - Source/PuddingHost/Hosting/StartupConfigurationAudit.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/BootstrapApiController.cs
  - Source/PuddingRuntime/Controllers/RuntimeExecuteController.cs
  - Source/PuddingRuntime/Controllers/NativeCapabilityController.cs
  - Source/PuddingRuntime/Controllers/PluginCatalogController.cs
  - Source/Pudding.Legacy.P2P/P2pController.cs
  - Source/PuddingStudio.Api/Controllers/HttpConnectorController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/LlmProviderApiController.cs
  - Source/PuddingDesktop.Guardian/GuardianHttpServer.cs
  - Source/PuddingMcpServer/McpServerMiddleware.cs
slug: audit-2026-12-25-puddingstudio-attack-surface-assessment
draft: false
---

# PuddingStudio 全栈网络攻击面与安全风险评估报告

> 关联任务卡：`#35eb8c2d`（`35eb8c2da6f947e1934ae42660b70fd4`）
> 评估日期：2026-12-25
> 威胁模型：**外部白盒网络攻击者**（攻击者可能已阅读本仓库源码，重点评估默认口令爆破、登录/鉴权绕过、未授权 API、越权访问、网络监听暴露、WebSocket/控制面与前端 XSS）。LLM 服务商视为可信；外部渠道提示词注入已由用户显式白名单收口，仅作低优先级复核项。
> 安全声明：本报告仅包含防御性源码审计结论与加固方案，不包含可利用载荷，未记录任何真实密钥、API Key 或 ControlToken。

---

## 一、执行摘要

本次审计共核查 `PuddingHost`、`PuddingPlatform`、`PuddingRuntime`、`PuddingController`、`PuddingDesktop.Guardian`、`PuddingMcpServer`/`PuddingMcpHub` 与 `PuddingPlatformAdmin` 的 **144 个控制器**及全部最小 API / WebSocket / HTTP 监听入口。

核心结论如下：

1. **最紧迫的根因缺陷（Critical）**：ASP.NET Core 授权管线**未配置全局 `FallbackPolicy`**（`RequireAuthenticatedUser`），且 Core 默认监听 `http://0.0.0.0:8080`（本机实测 `0.0.0.0:80`）。导致已挂载至宿主路由的 **30+ 个控制器完全匿名可达**——其中包含直接触发 Agent 执行、调用宿主原生能力、上传 64MB 插件包、篡改 LLM 服务商配置与读取聊天记录的高危接口。
2. **登录与会话防线薄弱（High）**：登录端点无速率限制/爆破锁定；开发文档中存在公开默认口令 `admin / Admin@123`；退出登录仅清 Session、**未吊销已签发 JWT**；前端将长期有效 JWT 存于 `localStorage`；首次启动 `Bootstrap` 若暴露在局域网存在抢注管理员窗口。
3. **传输与浏览器安全头缺失（High/Medium）**：全站默认明文 HTTP；除单处附件接口外无全局 `CSP`、`X-Frame-Options`、`X-Content-Type-Options`、`HSTS`。
4. **控制面防御相对成熟（正向证据）**：`GuardianHttpServer`（8200）与 `PuddingMcpServer`（Loopback MCP）已实现回环地址校验、防 DNS Rebinding（Host/Origin 校验）与恒定时间令牌比对，可作为 Core 内部接口收敛的参考标杆。

| 风险等级 | 数量 | 核心条目 |
|---|---:|---|
| **Critical（严重）** | 5 | 缺失全局 `FallbackPolicy`；未授权 Agent 执行（`RuntimeExecute`/`P2p`）；未授权原生能力调用；未授权插件上传；未授权 LLM/语音/模板配置篡改 |
| **High（高危）** | 6 | `0.0.0.0` 明文 HTTP 监听；登录无爆破限流与默认口令风险；未授权 HTTP 连接器/WS 入口；未授权会话/历史/目录泄露；Bootstrap 首次启动局域网抢注；退出不吊销 JWT + `localStorage` 存 Token |
| **Medium（中危）** | 5 | 全局 HTTP 安全响应头缺失；部分 `[AllowAnonymous]` 端点数据暴露面过大（工件/指标/FakeLLM）；前端 SVG/HTML 渲染面需持续收紧；Guardian 状态接口回环匿名可见；Legacy MVC 控制器与外部接口边界混杂 |
| **Low（低危）** | 2 | 非敏感信息探测（构建版本/健康检查）；外部渠道提示词注入残余面（已有显式开关缓解） |

---

## 二、全栈攻击面资产清单

| 入口 / 通道 | 监听范围 | 鉴权机制 | 源码位置 | 现状评估 |
|---|---|---|---|---|
| **Core REST / SPA** | 默认 `http://0.0.0.0:8080`（本机 `0.0.0.0:80`） | JWT Bearer + 局部 `[Authorize]`（**无 `FallbackPolicy`**） | `Source/PuddingHost/Hosting/PuddingApplicationHost.cs`、`StartupConfigurationAudit.cs` | **高危暴露** |
| **Core DesktopChild 控制面** | Core 同端口 `/internal/desktop/*` | `X-Pudding-Desktop-Token` 校验 | `Source/PuddingHost/Hosting/DesktopLifecycleEndpointExtensions.cs` | 有令牌保护，建议增加 Loopback 限制 |
| **Desktop Browser Bridge WS** | Core 同端口 WebSocket | `DesktopControlTokenValidator` | `Source/PuddingStudio.Api/BrowserBridge/DesktopBrowserBridgeEndpointExtensions.cs` | 有令牌校验 |
| **Gateway WebSocket** | `/ws/connect` | 控制器层无 `[Authorize]`，交由 `WebSocketConnector` / `GatewayAuthService` | `Source/PuddingStudio.Api/Controllers/WebSocketController.cs` | 需核验默认拒绝与 Origin 校验 |
| **Webhook / HTTP Connector** | `POST /webhook/{channelId}`、`POST /connector/http/{channelId}` | Webhook 校验 HMAC-SHA256；**HTTP Connector 无认证** | `Source/PuddingStudio.Api/Controllers/WebhookController.cs`、`HttpConnectorController.cs` | HTTP Connector 高危 |
| **Guardian 守护进程** | `http://127.0.0.1:8200` | 回环限制 + 拒绝 `Origin` + `X-Control-Token` 恒定时间比对 | `Source/PuddingDesktop.Guardian/GuardianHttpServer.cs` | 防御良好（`/guardian/status` 脱敏只读） |
| **Local Hub MCP Server** | `http://127.0.0.1:<port>/mcp` 与 `/api/local-hub/v1/tools/*` | 回环监听 + `McpHostGuard` Host/Origin 校验 + Bearer 权限裁剪 | `Source/PuddingMcpServer/McpServerHost.cs`、`McpServerMiddleware.cs` | 防御良好 |
| **Web 前端 SPA（含登录页）** | `/admin/*` 及静态 `wwwroot` | 前端读 `localStorage.pudding_token`；登录走 `POST /api/login/account` | `Source/PuddingPlatformAdmin/src/app.tsx`、`AuthApiController.cs` | 缺限流与 HttpOnly 保护 |

---

## 三、详细风险分级清单（已证实）

### 3.1 Critical（严重 — 可直接远程代码/指令执行或完全接管系统）

#### C-01：全局缺失 `Authorization.FallbackPolicy`，30+ 已挂载控制器匿名可达
- **证据位置**：`Source/PuddingHost/Hosting/PuddingApplicationHost.cs`（L175–L250，`AddAuthorization` 未设置 `FallbackPolicy`）；`Source/PuddingController/Controllers/ApprovalController.cs`（L13 注释亦已自承无 `FallbackPolicy`）。
- **攻击路径**：攻击者无需登录即可直接向 Core 监听端口发起任意未标注 `[Authorize]` 的控制器请求；由于 `AddControllersWithViews()` 显式挂载了 `PuddingHost`、`PuddingPlatform`、`PuddingRuntime` 三个程序集，以下 C-02～C-05 均由此单一架构缺陷直接放大。
- **影响**：完整绕过身份认证。

#### C-02：未授权触发 Agent 执行（可间接调用 `shell` / `terminal_start` / 文件读写）
- **证据位置**：
  - `Source/PuddingRuntime/Controllers/RuntimeExecuteController.cs`（`POST /api/runtime/execute`、`POST /api/runtime/execute/stream`、`POST /api/runtime/execute/wakeup`、`POST /api/runtime/sessions/{id}/cancel|freeze|resume`，无 `[Authorize]`）
  - `Source/Pudding.Legacy.P2P/P2pController.cs`（`POST /api/p2p/message`，无 `[Authorize]`，直接构造 `RuntimeDispatchRequest` 调 `AgentExecutionService.ExecuteAsync`）
- **攻击路径**：白盒攻击者直接构造 `RuntimeDispatchRequest`（可自定义 `WorkspaceId`、`AgentTemplateId`、`AgentInstanceId`、`UserId`、甚至覆盖 `LlmConfig` 与 `CapabilityPolicy`）或发送 P2P 消息，无需登录即可驱动 Agent 执行宿主命令与文件操作。
- **影响**：等价于未授权远程代码执行（RCE）与全机文件读写。

#### C-03：未授权调用宿主原生能力（Native Capability）
- **证据位置**：`Source/PuddingRuntime/Controllers/NativeCapabilityController.cs`（`POST /api/native-capability/invoke`、`GET /api/native-capability/list`，无 `[Authorize]`）。
- **攻击路径**：控制器注释假定“由上游 Controller 完成权限与审批校验后再转发”，但端点本身直接暴露在主 HTTP 宿主上且无鉴权，攻击者可直接绕过审批层调用已注册的宿主原生能力。
- **影响**：绕过审批策略执行高危本地能力。

#### C-04：未授权上传插件包（最大 64MB）与重载插件目录
- **证据位置**：`Source/PuddingRuntime/Controllers/PluginCatalogController.cs`（`POST /api/plugins/upload`、`POST /api/plugins/reload`、`POST /api/plugins/{pluginId}/reload`，无 `[Authorize]`；对比同目录下的 `ExecutablePluginsController.cs` 已加 `[Authorize(Roles = "admin")]`）。
- **攻击路径**：匿名攻击者可向服务器写入最大 64MB 的任意插件包并触发目录重载，造成磁盘耗尽或恶意插件落盘污染。
- **影响**：未授权文件写入、供应链投毒面与拒绝服务。

#### C-05：未授权读写/篡改 LLM 服务商、语音服务商与全局模板配置
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/LlmProviderApiController.cs`（`GET/POST/PUT/DELETE /api/llm/providers`）
  - `Source/PuddingPlatform/Controllers/Api/LlmModelApiController.cs`（`/api/llm/providers/{providerId}/models`）
  - `Source/PuddingPlatform/Controllers/Api/VoiceProvidersController.cs`（`/api/voice-providers`）
  - `Source/PuddingPlatform/Controllers/Api/CapabilityApiController.cs`（`/api/capabilities`）
  - `Source/PuddingPlatform/Controllers/Api/GlobalAgentTemplateApiController.cs`、`WorkspaceAgentTemplateApiController.cs`
- **攻击路径**：攻击者匿名修改某 LLM Provider 的 `BaseUrl` 指向攻击者服务器，随后系统所有正常对话与 Agent 请求都会把完整上下文与认证凭据发送到攻击者节点；或篡改全局 Agent 模板的系统提示词/工具权限。
- **影响**：凭据与业务数据劫持、全系统持久化投毒、服务破坏。

---

### 3.2 High（高危 — 凭据窃取、爆破接管或敏感数据泄露）

#### H-01：默认绑定 `0.0.0.0` 明文 HTTP，局域网可直连与嗅探
- **证据位置**：`Source/PuddingHost/Hosting/StartupConfigurationAudit.cs`（L25 `DefaultUrls = "http://0.0.0.0:8080"`）；`Source/PuddingAgent/Properties/launchSettings.json`（`http://0.0.0.0:5000`）；本机实测 `PuddingAgent` 监听 `0.0.0.0:80`。
- **攻击路径**：同局域网攻击者可直接访问全部 HTTP 接口，并可嗅探明文传输的登录口令、JWT `Authorization: Bearer` 令牌及对话内容。
- **影响**：极大扩大所有接口暴露半径，导致凭据明文泄露。

#### H-02：登录接口无爆破防护与公开默认口令风险
- **证据位置**：`Source/PuddingPlatform/Controllers/Api/AuthApiController.cs`（L22–L58 `POST /api/login/account`）；全仓未配置 `AddRateLimiter` / `UseRateLimiter`；`AGENTS.md` 公开记录开发口令 `admin / Admin@123`。
- **攻击路径**：攻击者针对 `POST /api/login/account` 进行高速字典/默认口令撞库，无 IP 限流、无账号失败锁定、无渐进退避延迟。
- **影响**：管理员账号被直接暴力接管。

#### H-03：未授权 HTTP 连接器入口与 WebSocket 鉴权边界
- **证据位置**：
  - `Source/PuddingStudio.Api/Controllers/HttpConnectorController.cs`（`POST /connector/http/{channelId}`，无 `[Authorize]`、无签名校验、允许伪造任意 `UserExternalId` / `SessionId` / `Metadata` 并投递到网关事件链路）
  - `Source/PuddingStudio.Api/Controllers/WebSocketController.cs`（`/ws/connect`，未校验 `Origin` 头，存在跨站 WebSocket 劫持风险，需确保内部鉴权严格 fail-closed）
- **攻击路径**：匿名攻击者直接向 `/connector/http/{channelId}` 注入伪造消息触发 Agent 工作流或污染指定 `SessionId`。
- **影响**：未授权消息注入与会话污染。

#### H-04：未授权读取会话记录、Agent 对话、工具目录与网关诊断
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/AgentChatApiController.cs`（`GET /api/workspaces/{workspaceId}/agents/{agentId}/conversation` 及 `process-items`）
  - `Source/PuddingRuntime/Controllers/RuntimeSessionController.cs`（`GET/DELETE /api/RuntimeSession/{sessionId}`）
  - `Source/PuddingPlatform/Controllers/Api/ToolCatalogApiController.cs`（`GET /api/tools`）、`PanelCanvasApiController.cs`（`GET /api/panels`）、`GatewayDiagnosticsController.cs`（`GET /gateway/diagnostics/connectors`）
  - Legacy MVC：`ChatController`、`SessionController`、`WorkspaceController`、`ObservabilityController`、`AgentTemplateController` 均无 `[Authorize]`。
- **攻击路径**：攻击者直接拉取对话内容、执行过程条目、删除运行会话或枚举系统拓扑与连接器状态。
- **影响**：敏感会话与业务数据泄露、会话破坏。

#### H-05：Bootstrap 初始化接口在 `0.0.0.0` 下的首次启动抢注窗口
- **证据位置**：`Source/PuddingPlatform/Controllers/Api/BootstrapApiController.cs`（类级 `[AllowAnonymous]`，仅检查 `Bootstrap:Initialized`）。
- **攻击路径**：全新部署或清理 `D:\data` 重置后，若 Core 监听 `0.0.0.0`，局域网攻击者可在管理员完成初始化前抢先调用 `POST /api/bootstrap/admin` 注册首位管理员。
- **影响**：初始化阶段即丧失系统控制权。

#### H-06：退出登录未吊销 JWT，且前端 `localStorage` 明文存 Token
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/AuthApiController.cs`（L105–L110 `Logout()` 仅调用 `HttpContext.Session.Clear()`，未维护 JWT 黑名单/TokenVersion）
  - `Source/PuddingPlatformAdmin/src/app.tsx`（L80）、`requestErrorConfig.ts`（L125）等多处读写 `localStorage.getItem('pudding_token')`
- **攻击路径**：用户点击退出后，此前截获的 JWT 在 `ExpiryHours` 过期前依然有效；若前端出现任何 XSS，脚本可直接读取 `localStorage.pudding_token` 窃取管理员凭证。
- **影响**：会话劫持窗口长、XSS 危害放大至完整管理员接管。

---

### 3.3 Medium（中危 — 纵深防御缺失与数据越界暴露）

#### M-01：缺失全局 HTTP 安全响应头
- **证据位置**：`Source/PuddingHost/Extensions/PuddingWebApplicationExtensions.cs` 未配置安全头中间件；全仓仅 `TaskController.Discussion.cs:190` 一处设置 `X-Content-Type-Options: nosniff`。
- **风险**：缺少 `Content-Security-Policy`、`X-Frame-Options: DENY`（防点击劫持）、`X-Content-Type-Options: nosniff`、`Referrer-Policy`（以及 HTTPS 场景下的 `HSTS`）。

#### M-02：`[AllowAnonymous]` 端点暴露面偏大
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/VisionArtifactApiController.cs`（L86 `GET .../{artifactId}` 标注 `[AllowAnonymous]`）：只要知道或枚举出 `workspaceId` + `artifactId`，匿名请求即可下载视觉工件图片（可能含桌面截屏或用户上传图片）。
  - `Source/PuddingPlatform/Controllers/Api/SessionEventsController.cs`（L323 `GET /api/sessions/metrics` 标注 `[AllowAnonymous]`）：暴露内部流指标。
  - `Source/PuddingStudio.Api/Controllers/FakeLlmController.cs`（`[AllowAnonymous]`，`/__fake_llm/v1/chat/completions`）：开发/测试桩在生产构建中仍默认注册路由。

#### M-03：前端 `dangerouslySetInnerHTML` SVG 渲染面需强约束
- **证据位置**：
  - [MermaidBlock.tsx](../../Source/PuddingPlatformAdmin/src/components/markdown/MermaidBlock.tsx)（原审计位置 L156，已移至共享组件）
  - `Source/PuddingPlatformAdmin/src/pages/chat/panel/DraftPanel.tsx`（L53）
  - `Source/PuddingPlatformAdmin/src/pages/chat/panel/VariantsPanel.tsx`（L171）
- **说明**：`markdownSanitizeSchema.ts` 已对 Markdown 管线做 `rehypeRaw → rehypeSanitize → rehypeKatex`，方向正确；但 `DraftPanel` 与 `VariantsPanel` 存在额外 `dangerouslySetInnerHTML` 注入点（与 `MermaidBlock` 注释声称“唯一允许位置”不符），需确保三处均经过同一套严格 DOMPurify/SVG 白名单净化（禁用 `<script>`、`foreignObject`、`on*` 事件属性与 `javascript:` URI）。

#### M-04：CORS 策略对本地多端口开启 `AllowCredentials()`
- **证据位置**：`Source/PuddingHost/Hosting/PuddingApplicationHost.cs`（L130–L141）：默认允许 `localhost:8000/8001/8004/3000/8080` 且开启 `AllowAnyHeader().AllowAnyMethod().AllowCredentials()`。
- **风险**：若本机同时运行其他不可信本地服务占用上述端口，可跨域携带 Cookie/Session 访问 Core；生产桌面态建议仅允许实际前端源或收敛为同源。

#### M-05：Guardian `/guardian/status` 匿名回环可见与 Host 头加固
- **证据位置**：`Source/PuddingDesktop.Guardian/GuardianHttpServer.cs`（L60–L79）。
- **说明**：Guardian 已做回环校验 + 拒绝带 `Origin` 头 + 恒定时间令牌比对，整体安全性较高；可补充 `Host` 白名单校验（类似 `McpHostGuard`）以进一步消除 DNS Rebinding 残余面。

---

### 3.4 Low（低危 — 信息披露与残余面）

- **L-01 匿名信息披露**：`/health/live`、`/health/ready`、`/health`、`/health/subconscious` 与 `GET /api/system/build-identity` 暴露版本、构建号与组件状态，建议对非 Loopback 请求裁剪内部细节。
- **L-02 外部渠道提示词注入残余面**：当前已通过用户显式开启/白名单控制外部渠道接入，风险可控；保持“外部消息视为数据、不提升权限”的既有护栏即可。

---

## 四、改造优先级路线图（P0 ～ P3）

### P0 — 立即止血（1～2 天，堵死所有未授权 RCE 与配置篡改）

| 编号 | 改造项 | 具体方案 | 验收方法 |
|---|---|---|---|
| **P0-1** | **启用全局 `FallbackPolicy`** | 在 `PuddingApplicationHost.cs` 的 `AddAuthorization` 中设置 `FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()`；仅对真正必须公开的极少数端点（`/api/login/account`、`/api/bootstrap/*`、`/health/live`、`/webhook/{channelId}`）显式保留 `[AllowAnonymous]` | 自动化集成测试：对全部非白名单 API 发起匿名请求，断言 **100% 返回 `401`** |
| **P0-2** | **高危控制器强制 `admin` 角色或内部隔离** | `RuntimeExecuteController`、`NativeCapabilityController`、`PluginCatalogController`、`P2pController`、`LlmProviderApiController`、`LlmModelApiController`、`VoiceProvidersController`、`CapabilityApiController`、`GlobalAgentTemplateApiController`、`WorkspaceAgentTemplateApiController`、`HttpConnectorController` 全部加上 `[Authorize(Roles = "admin")]`（其中仅供进程内/本机调用的 `RuntimeExecute`/`NativeCapability` 建议额外校验 Loopback 或内部控制令牌，甚至停止对外暴露） | 分别用匿名和普通 `user` JWT 请求上述端点，断言匿名 `401`、普通用户 `403` |
| **P0-3** | **默认监听收敛为 `127.0.0.1`** | 将 `StartupConfigurationAudit.DefaultUrls` 与桌面产品态默认监听改为 `http://127.0.0.1:<port>`；仅当用户在配置中显式开启“允许局域网访问”时才绑定 `0.0.0.0`，并在 UI 显示安全警示 | 启动 Core 后检查 `Get-NetTCPConnection`，确认默认仅监听 `127.0.0.1` |

### P1 — 短期加固（3～5 天，补齐登录、会话与初始化防线）

| 编号 | 改造项 | 具体方案 | 验收方法 |
|---|---|---|---|
| **P1-1** | **登录爆破限流与锁定** | 引入 ASP.NET Core `AddRateLimiter` 对 `POST /api/login/account` 按 IP + 用户名限流（如 5 次/分钟），连续失败 5 次触发账号短期锁定（5～15 分钟）并记审计日志；首次启动强制要求修改弱/默认口令 | 连续发送 6 次错误密码登录请求，断言返回 `429 Too Many Requests` 或锁定提示 |
| **P1-2** | **JWT 可吊销机制** | 在 `AppUserEntity` 增加 `TokenVersion`（或 `SecurityStamp`）并写入 JWT Claim；退出登录、改密、禁用账号时递增 `TokenVersion`，在 `OnTokenValidated` 校验匹配 | 登录后退出，使用旧 JWT 访问受保护接口，断言返回 `401` |
| **P1-3** | **Bootstrap 仅限 Loopback** | `BootstrapApiController` 增加回环地址校验（`IPAddress.IsLoopback`），防止局域网抢注首个管理员 | 非回环 IP 访问 `/api/bootstrap/admin` 返回 `403` |
| **P1-4** | **收紧 `[AllowAnonymous]` 端点** | `VisionArtifactApiController.GetArtifact` 改为短期签名 URL 或 Cookie 鉴权；`SessionEventsController.GetStreamMetrics` 移除 `[AllowAnonymous]`；`FakeLlmController` 仅在 `Development`/测试开关启用时注册 | 匿名访问工件 URL 与 `/api/sessions/metrics` 返回 `401`；生产模式下 `/__fake_llm/v1/chat/completions` 返回 `404` |

### P2 — 中期架构收敛（1～2 周，前端安全与传输纵深防御）

| 编号 | 改造项 | 具体方案 | 验收方法 |
|---|---|---|---|
| **P2-1** | **全局 HTTP 安全响应头** | 在 `PuddingWebApplicationExtensions.cs` 增加统一安全头中间件：`X-Content-Type-Options: nosniff`、`X-Frame-Options: DENY`、`Referrer-Policy: no-referrer`、合理的 `Content-Security-Policy` | 检查首页与 API 响应头均包含上述安全字段 |
| **P2-2** | **Token 存储向 `HttpOnly` Cookie 迁移** | 评估将 `pudding_token` 从 `localStorage` 迁移至 `HttpOnly; SameSite=Strict` Cookie（配合 Anti-CSRF Token），降低 XSS 窃取凭证风险 | 浏览器控制台 `localStorage` 不再含明文 JWT |
| **P2-3** | **统一前端 SVG 净化与 WebSocket 校验** | 抽离公共 `sanitizeSvg()` 供 `MermaidBlock`、`DraftPanel`、`VariantsPanel` 共用并补单测；`/ws/connect` 增加 `Origin` 校验；生产态收敛 CORS 允许列表 | 单元测试覆盖含 `<script>` / `onload` / `foreignObject` 的 SVG 净化剥离 |
| **P2-4** | **HTTP Connector 鉴权化** | 为 `/connector/http/{channelId}` 增加每渠道独立 Bearer / HMAC 校验，拒绝无凭据匿名投递 | 未带签名或密钥请求返回 `401` |

### P3 — 持续安全防线（常态化门禁）

| 编号 | 改造项 | 具体方案 | 验收方法 |
|---|---|---|---|
| **P3-1** | **控制器鉴权覆盖率自动化门禁测试** | 新增反射单元测试：扫描所有已注册 `ControllerBase` 与 Endpoint，任何未标注 `[Authorize]` 且未登记在显式公开白名单内的端点直接令测试失败 | CI / `dotnet test` 门禁每次提交自动拦截新增的未授权接口 |
| **P3-2** | **LAN/HTTPS 部署指引** | 若确需跨机局域网访问，要求前置 TLS 反向代理（HTTPS + HSTS），禁止明文 HTTP 暴露至不可信网络 | 运维文档与启动自检告警 |

---

## 五、总结与 P0 落地进展（2026-12-25 更新）

> **部署拓扑补充**：本机运行在局域网 NAT 之后，外部真实攻击路径为 `Internet → CDN → Nginx (HTTPS) → 本机 Core (0.0.0.0:8080)`。因此 `0.0.0.0` 监听与 Core 侧明文 HTTP 在当前架构下可接受（降为低优先级），加固重点聚焦在 **API 鉴权/角色拦截、防登录爆破、自助改密、两步验证与内外 API 分离**。

### 本轮已完成修复（已通过构建与单元测试）
1. **全局 `FallbackPolicy`**：`PuddingApplicationHost.cs` 已启用默认 `RequireAuthenticatedUser()`；`/health/live`、`/health/ready`、`/health`、SPA Fallback、`/internal/desktop/*`、Browser Bridge WS、`/webhook/*`、`/ws/connect` 及登录/退出已显式声明放行或保留独立令牌/签名校验；`/admin/reload` 与 `/health/subconscious` 已收紧为 `admin` 角色。
2. **13 个高危内部/配置控制器已加 `[Authorize(Roles = "admin")]`**：`RuntimeExecuteController`、`NativeCapabilityController`、`PluginCatalogController`、`RuntimeSessionController`、`P2pController`、`GatewayDiagnosticsController`、`HttpConnectorController`、`LlmProviderApiController`、`LlmModelApiController`、`VoiceProvidersController`、`CapabilityApiController`、`GlobalAgentTemplateApiController`、`WorkspaceAgentTemplateApiController`。
3. **5 个用户面控制器已补 `[Authorize]`**：`AgentChatApiController`、`AgentTemplateApiController`、`AgentAvatarApiController`、`ToolCatalogApiController`、`PanelCanvasApiController`。
4. **登录防爆破与自助改密**：新增 `LoginBruteForceGuard`（单账号+IP 5 次/5 分钟锁定 10 分钟，跨账号单 IP 20 次撞库锁定 10 分钟，解析 `X-Forwarded-For` 首跳，返回 `429` + `Retry-After`）；新增 `POST /api/account/change-password`（需登录、校验旧密码与新密码强度）。
5. **后续专项子卡已登记**：
   - `#96c3de37`：两步验证（Google Authenticator TOTP）与无密码登录（Windows Hello / WebAuthn Passkey）+ 前端自助改密页。
   - `#0316cbbf`：内部管理/运行时 API 与对外用户 API（Web / MCPServer）分离管理及 Nginx 隔离配置模板。

