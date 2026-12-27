---
title: Nginx + CDN 安全反代与内外 API 隔离配置指南
author: antigravity
date: 2026-12-25
last_reviewed: 2026-12-28
status: active
description: "面向 CDN → 局域网 Nginx (HTTPS) → 本机 PuddingAgent Core (80/8080) 拓扑的 Nginx 安全反代模板，隔离内部运行时 API 与对外用户 Web API，并叠加登录限流与安全响应头。"
categories: [docs, runbooks]
tags: [nginx, cdn, security, api-isolation, reverse-proxy]
related_docs:
  - Docs/13_runbooks/Account-Security.md
  - Docs/09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面评估报告.md
related_files:
  - Source/PuddingPlatform/Services/ApiSurfacePolicy.cs
  - Source/PuddingHost/Extensions/PuddingWebApplicationExtensions.cs
  - Source/PuddingPlatform/Services/LoginBruteForceGuard.cs
  - Source/PuddingPlatform/Controllers/Api/AuthApiController.Mfa.cs
slug: runbooks-nginx-cdn-api-isolation
draft: false
---

# Nginx + CDN 安全反代与内外 API 隔离配置指南

> 关联任务卡：`#0316cbbf`（`0316cbbfd0d445ff83be7eba55bd0915`）
> 适用拓扑：`Internet → CDN → 局域网 Nginx (HTTPS) → 本机 PuddingAgent Core (HTTP :80 / :8080)`

---

## 一、三类 API 边界划分

| 分层 | 典型路径 / 端口 | 是否经 Nginx 对外暴露 | Core 侧保护 |
|---|---|---|---|
| **对外用户面（Public / User API）** | `/admin/*`、`/api/login/*`、`/api/account/*`、`/api/currentUser`、`/api/v1/*`、`/api/workspaces/*`、`/api/tasks/*`、`/ws/*` | **允许** | 全局 `FallbackPolicy` + JWT/Role + 登录防爆破 |
| **内部运行与控制面（Internal API）** | `/internal/*`、`/api/runtime/*`、`/api/native-capability/*`、`/api/p2p/*`、`/admin/reload`、`/health/subconscious`、`/gateway/diagnostics/*`、`/__fake_llm/*` | **禁止** | `ApiSurfacePolicy` 拒绝任何带反代头或非回环请求（`403`）+ `[Authorize(Roles="admin")]` |
| **Local Hub MCPServer** | 独立端口的 `/mcp`、`/api/local-hub/v1/tools/*` | **禁止公网转发** | 默认回环。管理员可显式开放 IPv4 网卡供可信网络直连 MCP，仍校验 Host、Origin 和 Bearer。JSON 工具保持本机访问 |

---

## 二、反代上线前必须配置可信代理

**反代部署必须在 Core 的 `<DataRoot>/config/security.json` 配置 `Auth:TrustedProxy`**。把下例合并进现有 `Auth` 对象，保留 `jwt` 和 [通行密钥设置](Account-Security.md)。示例中 Nginx 通过 IPv4 回环访问同机 Core。异机部署填 Core 实际看到的 Nginx 出口 IP，并在防火墙上限制 Core 端口仅供代理与受信本机访问。

```json
{
  "Auth": {
    "TrustedProxy": "127.0.0.1"
  }
}
```

- 仅填受控代理的准确 IP。多级代理保留转发链时用逗号分隔，例如 `"127.0.0.1,10.0.0.8"`。不要填客户端地址、通配符或网段。下方模板已在 Nginx 还原客户端地址，Core 只需信任 Nginx。
- Core 从 TCP 对端开始，由右向左读取 `X-Forwarded-For`，遇到第一个未列为代理的 IP 即停止。仅当该头完全不存在且直连代理可信时才采用单值 `X-Real-IP`。无代理的直连部署无需配置，外部直连请求自带的转发头无效。
- 回环连接带上述地址头却未匹配可信代理，或可信链中待解析的地址为空、格式错误时，认证操作返回 `503`，不累计失败。检查代理出口、配置和覆写规则。异机代理未匹配时仍按其 TCP 地址计数，所有客户将共享限流，禁止带着这种配置上线。

## 三、推荐 Nginx 配置模板（以 `pudding.morenote.top` 为例）

CDN 必须清除外部自带的地址头，写入经确认的客户端地址。源站防火墙仅允许 CDN 回源。将 `192.0.2.10` 换成实际回源地址，逐条维护可信出口，并确认 Nginx 启用了 [realip 模块](https://nginx.org/en/docs/http/ngx_http_realip_module.html)。**无 CDN** 时删去下方标注的四行，按实际 TCP 对端限流。

每个代理位置均用还原后的 `$remote_addr` **覆写** `X-Real-IP` 和 `X-Forwarded-For`，剥离外部传入的链。不要用 [`$proxy_add_x_forwarded_for`](https://nginx.org/en/docs/http/ngx_http_proxy_module.html#var_proxy_add_x_forwarded_for) 追加外部输入。登录、MFA 和通行密钥共享同一客户端的 [边缘限流](https://nginx.org/en/docs/http/ngx_http_limit_req_module.html)。按实际环境调整证书、域名和 Core 端口。

```nginx
# 放在 http {} 块内：针对登录接口的边缘速率限制（与 Core 内置 LoginBruteForceGuard 构成双层防线）
limit_req_zone $binary_remote_addr zone=pudding_login:10m rate=5r/m;

server {
    listen 443 ssl;
    http2 on;
    server_name pudding.morenote.top;

    # 仅 CDN 回源时保留以下四行。未能还原地址时停止转发，避免把 CDN 出口当作客户。
    set_real_ip_from 192.0.2.10;
    real_ip_header X-Forwarded-For;
    real_ip_recursive on;
    if ($remote_addr = $realip_remote_addr) { return 503; }

    # TLS 证书配置（按实际路径填写）
    ssl_certificate     /etc/nginx/certs/pudding.morenote.top.pem;
    ssl_certificate_key /etc/nginx/certs/pudding.morenote.top.key;
    ssl_protocols TLSv1.2 TLSv1.3;
    ssl_prefer_server_ciphers on;

    # 边缘安全响应头
    add_header Strict-Transport-Security "max-age=31536000; includeSubDomains" always;
    add_header X-Content-Type-Options "nosniff" always;
    add_header X-Frame-Options "SAMEORIGIN" always;
    add_header Referrer-Policy "strict-origin-when-cross-origin" always;

    # 1. 显式拦截内部运行时、控制面与开发测试桩（与 Core ApiSurfacePolicy 双重拦截）
    location ~* ^/(internal|api/runtime|api/native-capability|api/p2p|__fake_llm|admin/reload|health/subconscious|gateway/diagnostics)(/|$) {
        return 403;
    }

    # 2. 登录接口边缘限流（burst=3 允许短暂突刺，超限直接返回 429）
    location ~* ^/api/login/(account|mfa/verify|passkey/(options|verify))/?$ {
        limit_req zone=pudding_login burst=3 nodelay;
        limit_req_status 429;
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
    }

    # 3. SSE 流式会话与实时推送（禁用代理缓冲）
    location ~* ^/api/(sessions|v1/conversations)/.*/(stream|events) {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_buffering off;
        proxy_cache off;
        proxy_read_timeout 3600s;
    }

    # 4. WebSocket 代理
    location /ws/ {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_read_timeout 3600s;
    }

    # 5. 对外用户 Web SPA 与标准业务 API
    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        client_max_body_size 32m;
    }
}
```

---

## 四、上线自检清单

先执行 `nginx -t`，通过后再重载。先在隔离环境用两个不同出口 IP 验证，避免触发生产锁定。

- 两个出口经同一代理发起登录，核对送到 Core 的两个地址头都只有对应客户的 IP。若均为回环、代理或 CDN 地址，暂停上线并复核两层信任配置。
- 同一出口连续请求密码、MFA 和通行密钥入口，超过突发额度时应收到 Nginx 的 `429`，另一出口仍可登录。Core 在 5 分钟内同一 IP 与账号失败 5 次或同一 IP 跨账号失败 20 次后锁定 10 分钟，响应带 `Retry-After`。边缘限流与 Core 失败计数独立。

1. **内部路径阻断**：外网访问 `https://pudding.morenote.top/api/runtime/sessions`、`/__fake_llm/v1/chat/completions`、`/internal/desktop/shutdown` 均返回 `403`（即使误删 Nginx 拦截规则，Core `ApiSurfacePolicy` 仍会依据 `X-Forwarded-For` 返回 `403`）。
2. **本机回环不受影响**：本机 `127.0.0.1` 携带合法令牌访问 `/internal/desktop/*` 或带 `admin` JWT 访问 `/api/runtime/*` 保持正常。
3. **SSE 与 WebSocket 正常**：WebUI 聊天流式输出不卡顿、不整段缓冲。
4. **安全响应头生效**：响应头包含 `X-Content-Type-Options: nosniff`、`X-Frame-Options: SAMEORIGIN`、`Referrer-Policy`。
