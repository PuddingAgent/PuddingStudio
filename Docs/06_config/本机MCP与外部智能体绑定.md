---
title: 本机 MCP 与外部智能体绑定
author: hyfree
date: 2026-12-24
last_reviewed: 2026-12-24
status: active
description: "说明本机 MCP 监听配置、凭据管理、工作区权限和收件箱续等方式。"
categories: [docs, config]
tags: [studio, mcp, hub]
related_docs: [Docs/12_features/PuddingStudio-本机外部平台智能体MCP与Hub接入设计方案-2026-12-19.md]
related_files: [Source/PuddingHost/Hosting/LocalMcpService.cs, Source/PuddingPlatform/Controllers/Api/ExternalAgentBindingsController.cs, Source/PuddingMcpHub/ExternalHubTools.cs]
slug: config-studio-local-mcp-bindings
draft: false
---

# 本机 MCP 与外部智能体绑定

Core 在独立的 IPv4 回环端口提供 MCP 和本机 JSON 工具。同一工作区的管理者可以为自己创建外部智能体，接入者使用独立的 Bearer 凭据。详见[方案](../12_features/PuddingStudio-本机外部平台智能体MCP与Hub接入设计方案-2026-12-19.md)。

## 监听配置

在 `<DataRoot>/config/system.json` 的 `Pudding.LocalMcp` 对象中配置下列字段。Core 启动时读取配置。

| 字段 | 默认值 | 用途 |
|---|---|---|
| Enabled | true | 是否启动独立监听器 |
| Port | 10596 | 固定回环端口，重启后保持同一 URL。设 0 退回系统自动分配；被占用时启动会回落自动分配并在日志警告 |
| HeartbeatSeconds | 5 | 传入进度标识时的通知间隔，0 关闭 |

端口可在界面「设置 → MCP 共享」顶部的「监听端口」输入框修改，也可调 `GET/PUT /api/workspaces/{workspaceId}/mcp-server-settings`（`PUT` 请求体 `{"port":10596}`）。修改会立即重新监听并写回 `system.json` 的 `Pudding.LocalMcp.Port`，无需重启 Core；端口被占用时返回 409 并恢复原端口。

[宿主装配](../../Source/PuddingHost/Hosting/LocalMcpService.cs)只将工具挂在 `127.0.0.1`。管理接口沿用 Studio 登录认证和 Core 端口，要求本机请求、有效管理权限以及当前账号拥有绑定。工作区冻结或账号失去管理权限时拒绝调用。

## 绑定管理

[管理接口](../../Source/PuddingPlatform/Controllers/Api/ExternalAgentBindingsController.cs)的基础路径为 `/api/workspaces/{workspaceId}/mcp-bindings`。

| 方法与相对路径 | 请求和返回 |
|---|---|
| GET 根路径 | 当前账号的绑定列表 |
| GET `/{agentId}` | 绑定详情，含启用状态、权限、凭据状态和消息额度 |
| POST 根路径 | 创建绑定。返回 `binding`、`tokenOnce`、`connection` |
| PATCH `/{agentId}` | 仅修改传入字段。停用传 `{"enabled":false}`，启用传 `{"enabled":true}` |
| POST `/{agentId}/reset` | 换发凭据。返回结构同创建，旧凭据立即失效 |
| POST `/{agentId}/revoke` | 吊销凭据。返回绑定详情，重新启用不会恢复已吊销的凭据 |
| DELETE `/{agentId}` | 永久删除绑定及其凭据记录，返回 204。删除不可恢复，外部智能体立即失去访问 |
| GET `/{agentId}/connection` | 监听状态、端点、授权、接入说明和 `mcpServers` 模板 |

创建和更新都支持 `displayName`、`enabled`、`allowedHubPermissions`、`budgetPolicy`。权限数组整体替换，必选项 `hub.identity` 自动补齐。默认另开 `hub.peer_messaging`、`hub.task.read`、`hub.task.comment`。管理与派发 `hub.task.manage`、记忆检索 `hub.memory.search` 须显式开启。工具包预留为空。默认消息额度为每分钟 16 条、跳数上限 2，同伴间还受 Hub 共享限流。外部委派通过终态回传，CLI 不继承转发权限。

仅在创建或重置的当次会话中，将 `connection.mcpServers.pudding.headers` 内的 `{tokenOnce}` 替换为返回的凭据。复制配置时用 `mcpServers` 包住该模板。关闭后清除明文，避免存入本地缓存、网页地址或日志。后续读取无法找回明文。

## 调用与续等

- 向 `connection.url` 发 MCP 请求，或向 `connection.httpToolsUrl` 追加[工具名](../../Source/PuddingMcpHub/ExternalHubTools.cs)后 POST JSON 参数。认证使用 Authorization 请求头。先查询 `hub_whoami` 和 `hub_list_peers`。
- `hub_send_and_wait` 接受 `to`、`text`、`operationId` 和可选的 `timeoutSeconds`。默认等待 60 秒，最多 300 秒，0 立即检查。相同请求重试沿用原操作号。返回 pending 时，将 `correlationId` 传给 `hub_wait_inbox` 续等。
- `hub_read_inbox` 用末条消息的 `id` 作为 `sinceCursor`。处理后调用 `hub_ack`，传 `messageIds` 数组。所有消息均带 `contentOrigin=peer`。
- 任务优先级取 `p0` 到 `p3`。建卡的 `assigneeAgentId` 设置首选同伴。就绪卡可以用 `hub_task_assign` 指定同伴并派发，或用 `hub_task_launch` 按首选同伴启动。交接单通过 `hub_submit_handoff` 的 `taskId`、`handoff` 和可选的 `operationId` 提交，保存为任务交付留言。
