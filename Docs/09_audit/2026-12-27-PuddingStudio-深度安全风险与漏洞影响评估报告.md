---
title: PuddingStudio 深度安全风险与漏洞影响评估报告（增量审计）
author: default.global_general-assistant.24c43a7634b34f8795768aa3d06ce10d
date: 2026-12-27
last_reviewed: 2026-12-30
status: active
description: "基于 HEAD f53dd09 对 PuddingStudio 新合入功能（MCP 全网卡监听、浏览器扩展共享标签页、文件树/全局搜索、Peek/软插话）及既有未审计模块（流水线代码执行、SkillPackage 下载解压、Swarm 契约 DLL 加载、Desktop Shell、HomeAssistant/Webhook 出站）进行深度安全审计与影响评估。"
categories: [docs, audit]
tags: [security, audit, rce, ssrf, path-traversal, mcp, pipeline, supply-chain]
related_docs:
  - Docs/09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面复审报告.md
  - Docs/09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面评估报告.md
related_files:
  - Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs
  - Source/PuddingPlatform.Api/Controllers/Api/TaskPipelineApiController.cs
  - Source/PuddingRuntime/Tools/Legacy/SkillPackageDownloadService.cs
  - Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs
  - Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Streaming.cs
  - Source/PuddingCore/Swarm/ContractValidator.cs
  - Source/PuddingCore/Swarm/SwarmOrchestrator.cs
  - Source/PuddingMcpServer/McpServerHost.cs
  - Source/PuddingMcpServer/McpServerMiddleware.cs
  - Source/PuddingMcpServer/McpHostGuard.cs
  - Source/PuddingStudio.Api/Controllers/HomeAssistantAdminController.cs
  - Source/Pudding.Connectors/WebhookConnector.cs
  - Source/PuddingPlatform.Api/Controllers/Api/WorkspaceApiController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/MobileAuthController.cs
  - Source/PuddingPlatform.Api/Controllers/Api/AuthApiController.Mfa.cs
  - Source/PuddingPlatform.Api/Services/LoginBruteForceGuard.cs
  - Source/PuddingDesktop/MainWindow.xaml.cs
slug: audit-2026-12-27-puddingstudio-deep-security-impact-assessment
draft: false
---

# PuddingStudio 深度安全风险与漏洞影响评估报告（增量审计）

> 审计基准：HEAD `f53dd09`（2026-12-27，含 `068d50f` 已合入的 P0 安全修复及 `3325ebb` / `e51f09e` / `8a24fee` / `6c3be43` / `3e6c8fc` 新特性）。
> 前置报告：[2026-12-25 复审报告](2026-12-25-PuddingStudio-全栈安全与攻击面复审报告.md) · [2026-12-25 旧版基线报告](2026-12-25-PuddingStudio-全栈安全与攻击面评估报告.md)。
> 安全声明：本报告仅作防御性代码审计、漏洞机理与影响评估，不包含任何可利用脚本、攻击载荷、真实密钥、API Key 或 ControlToken。

---

## 一、执行摘要

本轮重点覆盖此前**尚未审计的深层执行面**（流水线代码执行、归档下载解压、动态 DLL 加载、Desktop Shell 调用、出站 SSRF）以及 **2026-12-26～27 新合入功能**（MCP 全 IPv4 网卡监听、Chrome 扩展共享标签页、文件树与行段引用、全局搜索、Peer Peek 与软插话），同时复核 `068d50f` 后既有 P1/P2 项的当前状态。

### 核心发现（新发现 Critical 2 项 · High 4 项 · Medium 5 项）
1. **最严重风险（Critical）**：**流水线「代码执行」节点可在无沙箱、无审批、继承全宿主环境变量的情况下，由任意具备工作区 `Write` 权限的普通用户直接驱动宿主机执行任意 Python / C#（`dotnet run`）代码**（等价于低权限账号直通宿主机 RCE，构成外部入口的两跳提权放大器）。
2. **供应链/宿主文件系统风险（Critical）**：**`SkillPackageDownloadService` 仍处于活跃调用链**（`AgentExecutionService.Buffered/Streaming`），对 `SkillPackageId` 无路径穿越校验，失败分支执行 `Directory.Delete(destDir, recursive: true)`，且下载无 SSRF/大小限制、解压无 Zip/Tar Bomb 与符号链接防护。
3. **外部零凭据攻击面（High / Medium，补审 `[AllowAnonymous]` 端点）**：`MobileAuthController` 全部 6 个匿名端点均无限流（`POST /api/auth/qr-login` 每次请求写入无截断 `User-Agent` 并执行 `DELETE` 清理，可打满 SQLite 单写锁或磁盘；SM2 验签端点可被放大为 CPU DoS）；`StartLogin` 直读 `RemoteIpAddress`，经反向代理后恒为 `127.0.0.1`，削弱扫码登录钓鱼告警；`Auth:TrustedProxy` 未配置/配置不当可导致全站登录/MFA/Passkey 10 分钟锁死、首 IP 伪造绕过限流或 LRU 淘汰活跃锁定桶。
4. **动态代码执行与新暴露面（High）**：`ContractValidator` 直接对工作树 DLL 调用 `Assembly.LoadFrom`；新合入的 MCP `0.0.0.0` 全网卡监听为明文 HTTP 且缺乏鉴权失败限流/IP 白名单；`HomeAssistantAdminController` 与 `WebhookConnector.SendAsync` 缺乏出站 SSRF 防护。
5. **既有 P1/P2 未闭环项复核**：`BootstrapApiController` 无 Loopback 限制、JWT 不吊销且无 `IsEnabled` 复查、`ApiSurfacePolicy` 仍仅覆盖 9 个前缀、`BuildIdentity` / `UserAvatar` GET / `SessionEvents` metrics / `FakeLlm` 仍匿名可达、缺少 CSP/HSTS/Permissions-Policy、`HttpLoggingFields.RequestQuery` 仍开启。

| 等级 | 本轮新增数量 | 核心条目 |
|---|---:|---|
| **Critical（严重）** | 2 | **N-C01** 流水线代码执行节点无沙箱 RCE 与环境凭据全泄露；**N-C02** `SkillPackageDownloadService` 活跃链路路径穿越/删目录/SSRF/解压膨胀 |
| **High（高危）** | 4 | **N-H01** `ContractValidator` 对工作树 DLL 直接 `Assembly.LoadFrom`；**N-H02** MCP `0.0.0.0` 明文 HTTP 暴露 Bearer 令牌与工具数据（无限流/白名单）；**N-H03** HomeAssistant / Webhook 出站 SSRF；**N-E01** `MobileAuthController` 匿名 QR 登录 SQLite 写锁/膨胀 DoS 与 SM2 端点无限流 CPU DoS |
| **Medium（中危）** | 5 | **N-M01** 工作区管理者可经 `member-candidates` 枚举全平台用户；**N-M02** Desktop `OpenWithShell` / `explorer.exe /select` 缺扩展名与引号校验；**N-M03** `ExecuteCodeComponentAsync` 超时未杀子进程树且 `ReadToEndAsync` 无字节上限；**N-E02** 扫码登录直读 `RemoteIpAddress`（反代后恒 `127.0.0.1` 弱化钓鱼识别）与 `PollHash` 非恒定时间比较；**N-E03** `Auth:TrustedProxy` / `LoginBruteForceGuard` 共享桶全站登录 DoS、首 IP 伪造与 LRU 淘汰锁定桶 |

---

## 二、新发现安全风险与影响评估

### 2.1 Critical（严重）

#### N-C01：流水线「代码执行」节点允许普通工作区 `Write` 成员无沙箱执行任意 Python / C# 代码（RCE）
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/TaskPipelineApiController.cs:17-19,69-82`（仅 `[Authorize]` + 工作区 `Write`，未限 `admin` 或特殊授权策略）
  - `Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs:3327-3415`（`ExecuteCodeComponentAsync`）
- **漏洞机理**：
  1. 任意拥有任一工作区 `Write` 权限的普通用户可创建或修改包含代码执行节点的流水线并触发运行。
  2. `ExecuteCodeComponentAsync` 将节点配置中的 `code` 直接落盘为 `Program.cs` 或 `script.py`，随后直接在 Core 宿主机进程下调用 `dotnet run --nologo` 或 `python -u`，**完全绕过 `ToolApproval` 工具审批与安全策略层**。
  3. **零环境隔离**：未清理 `ProcessStartInfo.Environment`，子进程完整继承 Core 宿主机全部环境变量；未限制文件系统访问范围、网络出站或资源配额（仅 5～300 秒超时）。
  4. **路径拼接缺校验**：`Path.Combine(lease.WorkingDirectoryPath, ".pudding-codeexec", $"{nodeSpec.NodeId}-{Guid.NewGuid():N}"[..24])` 未对 `nodeSpec.NodeId` 过滤路径分隔符或 `..`，可能逃逸出 `.pudding-codeexec` 目录。
- **影响评估**：
  - **机密性（严重）**：可直接读取 `D:\data` 下全部 SQLite 数据库、`config/security.json`、`config/llm.providers.json`、其他工作区文件、用户凭据及宿主环境变量。
  - **完整性（严重）**：可篡改 Core 可执行文件、配置、数据库或植入持久化脚本，完整接管整台主机与 PuddingStudio 平台。
  - **权限提升（严重）**：将「普通工作区写权限」直接放大为「宿主机 Core 服务账号权限」。
- **加固建议**：
  1. 立即增加独立高危权限门禁（至少限 `admin` 或显式配置 `Pipelines:AllowHostCodeExecution=true` 且默认关闭），并接入统一工具审批审计。
  2. 严格白名单校验 `nodeSpec.NodeId`（仅 `[A-Za-z0-9_-]+`）。
  3. 清空敏感环境变量，只保留最小运行变量；有条件时迁移至受限容器/低权限沙箱账户/Job Object 限制内存与子进程。
  4. 改用有界输出流读取（防 OOM），并在超时/取消时 `proc.Kill(entireProcessTree: true)`。

#### N-C02：`SkillPackageDownloadService` 仍处于活跃执行链（路径穿越、任意目录删除、SSRF 与解压膨胀）
- **证据位置**：
  - `Source/PuddingRuntime/Tools/Legacy/SkillPackageDownloadService.cs:17-101`
  - 活跃调用点：`Source/PuddingRuntime/Services/AgentExecution/AgentExecutionService.Buffered.cs:138`、`AgentExecutionService.Streaming.cs:105`
- **漏洞机理**：
  1. `pkg.SkillPackageId` 未做任何字符/路径校验，直接参与 `Path.Combine(SkillsRootDir, pkg.SkillPackageId)` 与 `Path.Combine(Path.GetTempPath(), $"skill_{pkg.SkillPackageId}_...")`；异常清理分支执行 `Directory.Delete(destDir, recursive: true)`。
  2. `http.GetAsync(pkg.DownloadUrl)` 未限制 URL scheme、私网/回环 IP 与云元数据地址（`169.254.169.254`），且无下载体积上限。
  3. `ZipFile.ExtractToDirectory` 与 `TarFile.ExtractToDirectoryAsync` 均使用 `overwriteFiles: true`，缺乏条目数上限、解压总字节上限（Zip/Tar Bomb）及归档内软/硬链接拦截。
- **影响评估**：
  - 若 `request.SkillPackages` 来源被篡改（如外部/API/模板配置注入或下游服务被劫持），可触发：**内网 SSRF 探测**、**磁盘空间耗尽 DoS**、**宿主路径穿越写入/覆盖**，甚至通过失败清理分支**误删宿主重要目录**。
  - 注：当前已通过 `068d50f` 将 `RuntimeExecuteController` 限为 `admin` 且 `SkillPackageApiController` 限为 `admin`，显著缩小了外部直接触发面，但内部调用链缺陷依然存在。
- **加固建议**：
  1. 对 `SkillPackageId` 与 `Version` 复用严格正则白名单（与 `SkillPackageApiController` 一致），并用 `Path.GetFullPath` + 根目录前缀校验双重兜底；删除前再次确认目标严格位于 `SkillsRootDir` 子目录。
  2. 对 `DownloadUrl` 实施 SSRF 校验（仅 `https` 或显式白名单源、解析 IP 后阻断私网/回环/link-local）与流式下载字节上限。
  3. 逐条目安全解压：限制最大条目数、单文件与总解压大小，拒绝 `..`、绝对路径、符号链接与硬链接。

---

### 2.2 High（高危）

#### N-H01：`ContractValidator` 直接 `Assembly.LoadFrom` 未受信任工作树 DLL
- **证据位置**：`Source/PuddingCore/Swarm/ContractValidator.cs:54-65`（由 `Source/PuddingCore/Swarm/SwarmOrchestrator.cs:174` 调用）
- **漏洞机理**：遍历 `worktreePath` 下所有 `*.dll`，匹配包含 `PuddingCode` 的首个 DLL 后直接调用 `Assembly.LoadFrom` 载入当前宿主进程。
- **影响评估**：在 .NET 中，`Assembly.LoadFrom` 可在类型解析/初始化时触发目标程序集中的 `[ModuleInitializer]` 或静态构造函数代码。若工作树来源于不可信分支、PR 或受污染构建产物，校验动作本身会演变为**宿主进程内任意代码执行**，且加载后无法安全卸载。
- **加固建议**：改为使用只读元数据检查 `System.Reflection.MetadataLoadContext`（不执行任何 IL），或隔离至独立无权限子进程执行检查。

#### N-H02：本机 MCP 监听切换至 `0.0.0.0`（全 IPv4 网卡）时的明文传输与爆破风险
- **证据位置**：
  - `Source/PuddingMcpServer/McpServerHost.cs:48-55`（提交 `3325ebb`）
  - `Source/PuddingMcpServer/McpServerMiddleware.cs:84-130`
  - `Source/PuddingPlatform/Controllers/Api/LocalMcpServerSettingsController.cs:29-70`
- **漏洞机理**：
  1. 虽管理员开关限本机直连 `admin` 且 `McpHostGuard` 已正确防御 DNS Rebinding 与跨站浏览器 `Origin`，但一旦开启 `0.0.0.0`，MCP HTTP 服务即以**明文 HTTP** 暴露在全部 IPv4 网卡上（无 TLS）。
  2. `McpServerMiddleware` 对 Bearer 令牌鉴权失败无速率限制、无锁定、无来源 IP 白名单。
- **影响评估**：
  - **局域网/中间人窃听**：Bearer 令牌、MCP 工具调用参数、返回值（含任务详情、代码片段、同伴私聊与工作区数据）均以明文传输，可被同网段嗅探或篡改。
  - **令牌窃取后持久滥用**：窃得令牌的攻击者可直接在绑定工作区权限范围内调用全部已授权 MCP 工具。
- **加固建议**：
  1. 开启非回环监听时强制要求前置 HTTPS 反向代理或内置 TLS 证书（或在 UI 显著警示“明文 HTTP 风险，仅限受信任隔离内网”）。
  2. 在 `McpServerMiddleware` 增加按源 IP 的鉴权失败限流/退避与可选 CIDR 白名单。

#### N-H03：`HomeAssistantAdminController` 与 `WebhookConnector.SendAsync` 出站 SSRF（与 `LlmProvider` 同类）
- **证据位置**：
  - `Source/PuddingStudio.Api/Controllers/HomeAssistantAdminController.cs:82-90,173-204`（限 `admin`，允许任意 `http/https` `BaseUrl` 并提供 `/test` 探活）
  - `Source/Pudding.Connectors/WebhookConnector.cs:66-101`（`SendAsync` 对 `message.Target` 无任何协议/IP/重定向校验）
- **影响评估**：若管理员账号被接管、配置被误填或下游事件构造出恶意 `Target` URL，可探测本机回环未对外服务（如 `127.0.0.1` 上内部控制端口）或云元数据接口（`169.254.169.254`），并可能外泄携带的请求头/令牌。
- **加固建议**：抽离公共 `OutboundUrlSafetyPolicy`（复用至 `LlmProviderFileService`、`HomeAssistantAdminController`、`WebhookConnector.SendAsync`、`SkillPackageDownloadService`）：按场景显式区分「允许受信任局域网私有地址（如 HA）」与「严禁云元数据 `169.254.169.254` 与宿主自身管理端口」，并在 DNS 解析后校验实际连接 IP 且禁用跨网段重定向。

---

### 2.3 外部零凭据攻击面补审（`[AllowAnonymous]`）与两跳攻击链

> 说明：`068d50f` 修复之后，当前主分支未发现**单个零凭据公网 HTTP 请求直接 RCE** 的漏洞；外部攻击者的现实路径主要为两类：**直接可用性/信息面攻击（N-E01～N-E03）**，以及**两跳提权链**（枚举 / 弱口令爆破 / QR 钓鱼 / XSS 窃取 `localStorage.pudding_token` → 获得普通工作区 `Write` 账号 → 经 **N-C01** 流水线代码执行拿到宿主机 RCE）。

#### N-E01（High）：`MobileAuthController` 匿名端点无限流（QR 登录 SQLite DoS + SM2 验签 CPU DoS）
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/MobileAuthController.cs:273-296`（`POST /api/auth/qr-login`）
  - `Source/PuddingPlatform/Controllers/Api/MobileAuthController.cs:69-89,129-147,167-194,304-333,335-368`（`enrollments/{id}/claim`、`enrollments/{id}/status`、`auth/refresh`、`qr-login/{loginId}/confirm|reject`、`qr-login/{loginId}/status`）
- **漏洞机理**：
  1. 全部 6 个 `[AllowAnonymous]` 端点均无应用层速率限制或待处理记录配额。
  2. `StartLogin` 每次请求都先执行 `DELETE FROM mobile_qr_logins WHERE expires_at_utc < ...` 再执行 `INSERT`，并将未经截断的 `Request.Headers.UserAgent.ToString()` 原样写入 SQLite。
  3. `ClaimDevice`、`Refresh`、`ConfirmLogin`/`RejectLogin` 接受匿名请求并执行 SM2 验签运算。
- **影响评估**：在开启移动端与 QR 登录时，公网零凭据攻击者并发发送超大 `User-Agent` 的 `POST /api/auth/qr-login` 即可造成 SQLite 单写锁争用、磁盘膨胀与全站 API 响应退化（可用性 High）；高频触发 SM2 验签可拉满宿主 CPU。
- **加固建议**：为上述全部匿名端点接入按客户端 IP（及 `loginId`/`deviceId`）的限流；限制 `User-Agent` 最大长度（如 512 字符）与待处理 QR 记录全局/单 IP 上限；将过期清理改为低频后台任务或限批清理。

#### N-E02（Medium）：扫码登录 `StartLogin` 直读 `RemoteIpAddress`（反代下钓鱼 IP 失真）与 `PollHash` 比较加固
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/MobileAuthController.cs:283-286`（直读 `HttpContext.Connection.RemoteIpAddress`）
  - `Source/PuddingPlatform/Controllers/Api/MobileAuthController.cs:135,355`（`row?.PollHash != Hash(pollToken)` 与 `Hash(secret) != row.PollHash`）
- **漏洞机理**：`StartLogin` 未复用 `AuthApiController.Mfa.cs` 的 `Auth:TrustedProxy` 解析逻辑。在 Nginx 等反向代理部署下，`clientIp` 恒为 `127.0.0.1`，手机端扫码确认页无法展示攻击者真实来源 IP，削弱用户对 QR 钓鱼请求的识别能力。此外，两处 `PollHash` 校验使用普通字符串 `!=`，建议改为恒定时间比较 `CryptographicOperations.FixedTimeEquals`。
- **加固建议**：复用统一的受信任代理客户端 IP 解析组件；将 `PollHash` 比较改为 `CryptographicOperations.FixedTimeEquals`。

#### N-E03（Medium）：`Auth:TrustedProxy` 与 `LoginBruteForceGuard` 引发的全站登录 DoS、首 IP 伪造与桶淘汰
- **证据位置**：
  - `Source/PuddingPlatform/Controllers/Api/AuthApiController.Mfa.cs:17-28`
  - `Source/PuddingPlatform/Services/LoginBruteForceGuard.cs:15,61-75,119-131`
- **漏洞机理**：
  1. **未配置 `Auth:TrustedProxy` 时的共享桶 DoS**：在反向代理后若未显式设置 `Auth:TrustedProxy`，所有公网访客均落入 `127.0.0.1` IP 桶；外部攻击者连续输入 20 次错误密码即可锁死全站所有用户的登录、MFA 与 Passkey（`LockoutDuration = 10 min`）。
  2. **代理追加头时的首 IP 伪造**：`ResolveClientIp` 取 `X-Forwarded-For` 的第一个值（`Split(',', 2)[0]`）；若前置代理采用 `proxy_add_x_forwarded_for` 追加而非覆盖，攻击者可伪造首 IP 绕过单 IP 限流。
  3. **LRU 淘汰活跃锁定桶**：`MaxTrackedKeys = 4096` 超限后按 `LastTouchedUtc` 淘汰最旧的 1/4 键，攻击者用随机用户名并发刷请求可将已被锁定的目标桶挤出。
- **加固建议**：部署基线强制配置 `Auth:TrustedProxy` 并要求 Nginx 覆写 `X-Real-IP` / 剥离外网传入的 `X-Forwarded-For` 同时启用 `limit_req`；`EvictIfOversized` 优先淘汰未锁定/已过期桶，避免挤掉活跃锁定状态；为 `ResolveClientIp` 增加可信代理链右向左解析选项。

---

### 2.4 Medium（中危）

| 编号 | 风险摘要 | 证据位置 | 影响评估与加固建议 |
|---|---|---|---|
| **N-M01** | 工作区管理者可经 `member-candidates` 枚举全平台用户 | `Source/PuddingPlatform/Controllers/Api/WorkspaceApiController.cs:229-243` | 仅需任一工作区 `Manage` 权限（非全局 `admin`）即可查询所有启用用户的 `UserId`/`Username`/`DisplayName`（最多 50 条/次，配合 `q` 可穷举）。建议默认要求输入至少 2 字符精确/前缀匹配，或仅返回同团队/已授权范围用户并加速率限制。 |
| **N-M02** | Desktop `OpenWithShell` / `explorer.exe /select` 缺扩展名与参数安全检查 | `Source/PuddingDesktop/MainWindow.xaml.cs:2181-2187,2501-2504` | `OpenWithShell` 对任意存在的文件执行 `UseShellExecute = true`（若为 `.exe`/`.bat`/`.ps1`/`.lnk` 将直接运行）；`Arguments = $"/select,\"{path}\""` 未拒绝对双引号/控制字符的拼接。建议禁止直接 shell 打开可执行扩展名，并校验规范化路径不含 `"`。 |
| **N-M03** | 流水线代码执行超时未杀子进程树且无输出上限 | `Source/PuddingPlatform/Services/Pipelines/SqliteTaskPipelineService.cs:3399-3415` | `ReadToEndAsync` 无字节上限可导致 Core OOM；`catch (Exception)` 未调用 `proc.Kill(entireProcessTree: true)`，超时后孤儿进程可继续驻留消耗资源。 |

---

## 三、既有 P1/P2 风险在 HEAD `f53dd09` 中的闭环复核

| 编号 | 复核结论 | 当前源码证据 |
|---|---|---|
| **C-01/C-02/C-03（旧 P0）** | **已合入闭环（`068d50f`）** | `KeyVaultController`、`AppRoleApiController`、`ChannelProviderApiController`、`SkillPackageApiController` 均已限 `admin`；`WebhookConnector` 已改用 `FixedTimeEquals` 与独立密钥；`WebSocketController` 已强制 JWT 与同源 Origin |
| **H-04 Bootstrap 无 Loopback 限制** | **仍未修复** | `BootstrapApiController.cs:22` 仍 `[AllowAnonymous]` 且未入 `ApiSurfacePolicy.InternalPrefixes` |
| **H-05 JWT 不可吊销 / `IsEnabled` 不复查** | **仍未修复** | `PuddingApplicationHost.cs` 无 `OnTokenValidated` 校验 `TokenVersion`/`IsEnabled`；前端 `localStorage` 仍存令牌 |
| **H-07 `ApiSurfacePolicy` 前缀覆盖不全** | **仍未修复** | `ApiSurfacePolicy.cs:24-31` 仍仅 9 个前缀（缺 `/api/bootstrap`、`/api/plugins`、`/api/tool-plugins`、`/api/llm/providers`、`/api/admin/*` 等） |
| **M-01 BuildIdentity 泄完整路径/主机名** | **仍未修复** | `BuildIdentityApiController.cs:23,74-76` 仍匿名返回 `baseDirectory`、`contentRoot`、`machineName` |
| **M-02/M-03/M-04 匿名暴露面** | **仍未修复** | `UserAvatarApiController.cs:53` GET、`SessionEventsController.cs:329` metrics、`FakeLlmController.cs:15` 仍带 `[AllowAnonymous]` |
| **M-05 安全响应头与 Query 日志** | **仍未修复** | `PuddingWebApplicationExtensions.cs:30` 缺 CSP/HSTS/Permissions-Policy；`PuddingApplicationHost.cs:110` 仍含 `RequestQuery` |
| **M-06 CORS `AllowCredentials`** | **仍未修复** | `PuddingApplicationHost.cs:139` 仍开启多本地端口 + `AllowCredentials()` |

---

## 四、正向安全验证（本轮排查通过，无漏洞）

- **Chrome 扩展共享标签页（`e51f09e`）**：`DesktopBrowserBridgeEndpointExtensions.cs:36-52` 严格校验非反代/非外部请求、`Host == "127.0.0.1"`、`Origin == ExtensionBridge.Origin`、禁 Query String，采用 ticket+proof 分离握手；`page.js` 不序列化 HTML、表单值或 URL 参数，写操作强制校验 `pageVersion` 且禁止自动重试。
- **工作区文件树与行段引用（`8a24fee`）**：`WorkspaceFileBrowser.cs` + `WorkspaceFileBrowserFactory.cs` 每次请求重算工作区权限、阻断 dotfile 与 `agents/`、阻断 symlink (`ReparsePoint`)、用 `SafeFileHandle` 复核防 TOCTOU、限制 2 MiB。
- **全局文件快速搜索（`6c3be43`）**：`DeliverablePreview.Search.cs` BFS 限制 25,000 节点/50 结果、禁 symlink/隐藏/系统目录、扩展名白名单排除 `.json`/`.env`/`.key`、无正则防 ReDoS。
- **Peer Peek 与软插话（`3e6c8fc`）**：`AgentPeekService.cs` SQLite `json_object` 白名单投影（避免大工具结果泄密）、`DiagnosticEvidenceRedactor` 脱敏、`StudioChatHubTurn.Peers.cs` 绑定运行身份与主会话校验。
- **内存 FTS 检索**：`MemoryEngine.cs:286` 使用 `SqliteParameter` 参数化查询，无 SQL 注入风险。
- **Desktop 外链打开与管道 L1 进程**：`MainWindow.xaml.cs:2931-2935` 严格限定 `http/https`；`SqliteTaskPipelineL1.cs:211-225` 使用 `ArgumentList` + `UseShellExecute = false` + 超时杀进程树。

---

## 五、优先整改建议（按风险与投入产出排序）

1. **立即止血（P0）**：
   - 加固 `MobileAuthController` 全部匿名端点限流、`User-Agent` 截断、待处理配额及受信任代理 IP 解析（**N-E01 / N-E02**），消除零凭据公网 SQLite/CPU DoS 与反代下 QR 钓鱼 IP 失真。
   - 收紧 `Auth:TrustedProxy` + `LoginBruteForceGuard` + Nginx 前置限流（**N-E03**），消除全站登录/MFA/Passkey 共享桶锁死与首 IP 伪造。
   - 关停或门控 `ExecuteCodeComponentAsync`（**N-C01**），补 `NodeId` 白名单、清空敏感环境变量、有界输出、超时杀进程树（**N-M03**）。
2. **短期加固（P1）**：
   - 加固 `SkillPackageDownloadService`（**N-C02**）：校验 `SkillPackageId`/`Version`、SSRF 拦截、下载体积上限、安全逐项解压（防 Zip/Tar Bomb 与链接逃逸）。
   - `ContractValidator` 改用 `MetadataLoadContext`（**N-H01**）。
   - 为 `McpServerHost` 非回环监听补 TLS/明文风险强提示、鉴权失败限流与 CIDR 白名单（**N-H02**）。
   - 抽象统一 `OutboundUrlSafetyPolicy` 覆盖 `LlmProvider`、`HomeAssistant`、`WebhookConnector.SendAsync`、`SkillPackageDownloadService`（**N-H03**）。
   - 清完既有 P1 积压项：`Bootstrap` 限 Loopback、JWT `TokenVersion` + `IsEnabled` 实时校验、补全 `ApiSurfacePolicy` 前缀。
3. **中期收敛（P2）**：
   - 收紧 `member-candidates` 枚举面（**N-M01**）、Desktop `OpenWithShell` 与 `explorer.exe` 参数校验（**N-M02**）；
   - 收紧 `BuildIdentity`、`UserAvatar` GET、`SessionEvents` metrics、`FakeLlm`，补齐 CSP/HSTS/Permissions-Policy 与移除 `RequestQuery` 日志。
