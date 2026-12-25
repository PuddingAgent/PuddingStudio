---
title: Nginx + CDN 安全反代与内外 API 隔离配置指南
author: antigravity
date: 2026-12-25
last_reviewed: 2026-12-25
status: active
description: "面向 CDN → 局域网 Nginx (HTTPS) → 本机 PuddingAgent Core (80/8080) 拓扑的 Nginx 安全反代模板，隔离内部运行时 API 与对外用户 Web API，并叠加登录限流与安全响应头。"
categories: [docs, runbooks]
tags: [nginx, cdn, security, api-isolation, reverse-proxy]
related_docs:
  - Docs/09_audit/2026-12-25-PuddingStudio-全栈安全与攻击面评估报告.md
related_files:
  - Source/PuddingPlatform/Services/ApiSurfacePolicy.cs
  - Source/PuddingHost/Extensions/PuddingWebApplicationExtensions.cs
  - Source/PuddingPlatform/Services/LoginBruteForceGuard.cs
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
| **Local Hub MCPServer** | `127.0.0.1:<mcpPort>`（`/mcp`、`/api/local-hub/v1/tools/*`） | **禁止**（独立回环端口） | 仅监听 `127.0.0.1` + `McpHostGuard` Host/Origin 校验 + Bearer 权限裁剪 |

---

## 二、推荐 Nginx 配置模板（以 `pudding.morenote.top` 为例）

```nginx
# 放在 http {} 块内：针对登录接口的边缘速率限制（与 Core 内置 LoginBruteForceGuard 构成双层防线）
limit_req_zone $binary_remote_addr zone=pudding_login:10m rate=5r/m;

server {
    listen 443 ssl http2;
    server_name pudding.morenote.top;

    # TLS 证书配置（按实际路径填写）
    # ssl_certificate     /etc/nginx/certs/pudding.morenote.top.pem;
    # ssl_certificate_key /etc/nginx/certs/pudding.morenote.top.key;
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
    location = /api/login/account {
        limit_req zone=pudding_login burst=3 nodelay;
        limit_req_status 429;
        proxy_pass http://192.168.x.x:80;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
    }

    # 3. SSE 流式会话与实时推送（禁用代理缓冲）
    location ~* ^/api/(sessions|v1/conversations)/.*/(stream|events) {
        proxy_pass http://192.168.x.x:80;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_buffering off;
        proxy_cache off;
        proxy_read_timeout 3600s;
    }

    # 4. WebSocket 代理
    location /ws/ {
        proxy_pass http://192.168.x.x:80;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_read_timeout 3600s;
    }

    # 5. 对外用户 Web SPA 与标准业务 API
    location / {
        proxy_pass http://192.168.x.x:80;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        client_max_body_size 32m;
    }
}
```

---

## 三、上线后自检清单

1. **内部路径阻断**：外网访问 `https://pudding.morenote.top/api/runtime/sessions`、`/__fake_llm/v1/chat/completions`、`/internal/desktop/shutdown` 均返回 `403`（即使误删 Nginx 拦截规则，Core `ApiSurfacePolicy` 仍会依据 `X-Forwarded-For` 返回 `403`）。
2. **本机回环不受影响**：本机 `127.0.0.1` 携带合法令牌访问 `/internal/desktop/*` 或带 `admin` JWT 访问 `/api/runtime/*` 保持正常。
3. **SSE 与 WebSocket 正常**：WebUI 聊天流式输出不卡顿、不整段缓冲。
4. **安全响应头生效**：响应头包含 `X-Content-Type-Options: nosniff`、`X-Frame-Options: SAMEORIGIN`、`Referrer-Policy`。
