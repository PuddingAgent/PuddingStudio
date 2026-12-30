---
title: 本机 MCP 与外部智能体绑定
author: hyfree
date: 2026-12-24
last_reviewed: 2026-12-30
status: active
description: "说明本机 MCP 监听配置、凭据管理、工作区权限和收件箱续等方式。"
categories: [docs, config]
tags: [studio, mcp, hub]
related_docs: [Docs/12_features/PuddingStudio-本机外部平台智能体MCP与Hub接入设计方案-2026-12-19.md]
related_files: [Source/PuddingHost/Hosting/LocalMcpService.cs, Source/PuddingHost/Hosting/LocalMcpSettingsStore.cs, Source/PuddingPlatformAdmin/src/components/QuickSettings/McpSharePanel.tsx, Source/PuddingPlatform.Api/Controllers/Api/LocalMcpServerSettingsController.cs, Source/PuddingPlatform.Api/Controllers/Api/ExternalAgentBindingsController.cs, Source/PuddingMcpHub/ExternalHubTools.cs]
slug: config-studio-local-mcp-bindings
draft: false
---

# 本机 MCP 与外部智能体绑定

Core 通过独立的 IPv4 端口提供 MCP 和本机 JSON 工具，默认仅本机可访问。同一工作区的管理者可以为自己创建外部智能体，接入者使用独立的 Bearer 凭据。详见[方案](../12_features/PuddingStudio-本机外部平台智能体MCP与Hub接入设计方案-2026-12-19.md)。

## 监听配置

在 `<DataRoot>/config/system.json` 的 `Pudding.LocalMcp` 对象中配置下列字段。Core 启动时读取配置。

| 字段 | 默认值 | 用途 |
|---|---|---|
| Enabled | true | 是否启动独立监听器。关闭后无法通过修改端口启动服务 |
| BindAddress | `127.0.0.1` | 仅允许 `127.0.0.1`（本机）与 `0.0.0.0`（所有 IPv4 网卡）。启动时遇到无效配置会限制为仅本机并记录警告 |
| Port | 10596 | 固定监听端口，重启后保持同一 URL。设 0 退回系统自动分配；被占用时启动会回落自动分配并在日志警告 |
| HeartbeatSeconds | 5 | 传入进度标识时的通知间隔，0 关闭 |

### 允许其他设备连接

在运行 Pudding 的电脑上，以系统管理员身份打开「MCP 共享」。将「监听 IP」从「127.0.0.1 · 仅本机」切换为「0.0.0.0 · 所有网卡」，核对端口后点击「保存并开放所有网卡」。设置对所有工作区生效。切回「仅本机」并保存即可关闭网络访问。

- `0.0.0.0` 表示监听范围。其他设备要用接收连接的实际 IPv4 地址。例如这台电脑的局域网 IP 为 `192.168.1.20`，则客户端使用 `http://192.168.1.20:10596/mcp`。本机复制的配置仍使用 `127.0.0.1`，跨设备时替换其中的 MCP 地址。
- 所有可达网卡都会开放 MCP，包括公网网卡。只在可信网络使用，通过防火墙限制来源。HTTP 不加密，切勿跨不可信网络传输密钥。程序不会修改系统防火墙或反向代理。
- 每个客户端仍需独立的 Bearer 凭据。直连时 Host 必须与接收网卡的 IP 一致。带 Origin 的请求仍只允许本机来源。JSON 工具仅接受回环连接。开启全网卡不会为 Web 域名增加 `/mcp` 路由，也不会开放远程管理。

### 管理接口和故障恢复

工作区管理者在本机通过 `GET /api/workspaces/{workspaceId}/mcp-server-settings` 查看启用状态、配置值（`bindAddress`、`port`）和实际监听值（`activeBindAddress`、`activePort`）。只有系统管理员能向同一路径发送 `PUT`，例如 `{"bindAddress":"0.0.0.0","port":10596}`。省略 IP 时沿用现有范围，无效 IP 返回 400。

- 服务已禁用或已停止时，修改返回 409，监听状态和配置文件保持不变。
- 只有实际 IP 与端口均一致才会保留原连接。更改其中任意一项都会结束原会话，成功后一起写回 `system.json`，客户端需重新连接。
- 启动时固定端口被占用，服务会在原 IP 上临时改用系统分配的端口。原端口空闲后，保留输入框中的固定端口并点击「保存监听设置」即可切回。
- 目标端口被占用时返回 409。重绑失败或取消时先恢复原监听 IP 和实际端口，若该端口也被占用则在原 IP 上尝试系统分配的端口。设置页会重读实际状态并保留填写的内容供重试。
- 保存时可读取含注释和尾随逗号的配置，保存会重新排版 JSON，注释不保留。配置语法错误返回 422，无法替换文件返回 409。两者都会触发监听回滚，原配置保持不变。

[宿主装配](../../Source/PuddingHost/Hosting/LocalMcpService.cs)将管理接口与 MCP 监听端口分开。管理接口沿用 Studio 登录认证和 Core 端口，要求本机请求、有效管理权限以及当前账号拥有绑定。工作区冻结或账号失去管理权限时拒绝调用。

## 绑定管理

[管理接口](../../Source/PuddingPlatform.Api/Controllers/Api/ExternalAgentBindingsController.cs)的基础路径为 `/api/workspaces/{workspaceId}/mcp-bindings`。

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

吊销、重置凭据、停用或删除绑定后，该绑定原有的 MCP 会话及 SSE 进度流关闭。`hub_wait_inbox` 和 `hub_send_and_wait` 的在途等待会中止，不返回回复正文。换发凭据或重新启用后须重新初始化会话。

创建和更新都支持 `displayName`、`enabled`、`allowedHubPermissions`、`budgetPolicy`。权限数组整体替换，必选项 `hub.identity` 自动补齐。默认另开 `hub.peer_messaging`、`hub.task.read`、`hub.task.comment`。任务管理与派发 `hub.task.manage`、智能体管理 `hub.agent.manage`、记忆检索 `hub.memory.search` 须分别显式开启。工具包预留为空。默认消息额度为每分钟 16 条，同伴间还受 Hub 共享限流。

「高级设置」中的「允许直接发信」默认开启。发信还需开启「同伴通信与委派」并有可用额度。`budgetPolicy.hopBudget` 为 0 时禁止发信，1 至 16 的效果相同（默认 2）。外部来信不能继续转发委派，调大这个值不会增加可转发次数。

仅在创建或重置的当次会话中，将 `connection.mcpServers.pudding.headers` 内的 `{tokenOnce}` 替换为返回的凭据。复制配置时用 `mcpServers` 包住该模板。关闭后清除明文，避免存入本地缓存、网页地址或日志。后续读取无法找回明文。

## 管理工作区智能体

在「设置 → MCP 共享」中选中可信客户端，勾选「智能体管理」。新旧绑定默认都没有这项权限。未授权时工具列表不显示下列工具，直接调用会收到 MCP 错误 `-32003` 或本机 JSON 的 HTTP 403。所有操作仅作用于绑定的工作区。

| 工具 | 参数与行为 |
|---|---|
| `hub_agent_list` | 传 `{}` 查看常驻智能体和任务队员。传完整 `taskId` 查看该卡负责人和队员，含已回收记录。返回状态、模型、职责和管理权限等公开字段 |
| `hub_agent_create` | 必填 `displayName`。省略 `taskId` 创建常驻智能体，传完整编号创建任务队员。可选 `templateId`、`description`、`modelId`。默认 `type=api`，可用 `providerId` 指定服务商。选 `type=cli` 时用 `providerId` 指定账号在该工作区已授权的工具，例如 `codex` |
| `hub_agent_update` | 用 `targetAgentId` 指定目标，按需填写 `displayName`、`description`、`providerId`、`modelId` 或 `allowManage`。不能改绑本机工具 |
| `hub_agent_set_state` | 填写 `targetAgentId`、`reason` 和 `state`。用 `pause` 暂停、`resume` 恢复、`freeze` 冻结、`unfreeze` 解冻。暂停与冻结独立控制后续执行准入 |
| `hub_agent_reclaim` | 填写任务队员的 `targetAgentId`，可附 `reason`。确认停止执行后释放工作树并保留历史，不能恢复或编辑已回收队员 |

只有系统管理员的绑定可以在创建或修改常驻智能体时开启管理权限。任务队员不能转授管理权。客户端始终把列表返回的 `agentId` 填入 `targetAgentId`，不能传入调用者身份、密钥或访问令牌。

除列表外，每次操作都必须填写新的 `operationId`。重试时沿用原编号和参数。四个写工具在同一绑定、工作区内共用操作号，按现有外部接口规则默认保留 7 天。重复请求返回原智能体的当前资料，不会重复执行。相同编号换参数返回 `OperationConflict`，操作仍在进行或尚未停稳返回 `TurnBusy`。审计记录只含操作标识、目标、执行结果和耗时等信息，不写入职责或原因原文。

## 调用与续等

- 向 `connection.url` 发 MCP 请求，或向 `connection.httpToolsUrl` 追加[工具名](../../Source/PuddingMcpHub/ExternalHubTools.cs)后 POST JSON 参数。认证使用 Authorization 请求头。先查询 `hub_whoami` 和 `hub_list_peers`。
- 两个入口都按凭据识别调用者。请求中不得携带 `agentId`、`workspaceId`、`senderId`、`sender_id` 等身份字段，嵌套对象和数组也会检查。仅 `hub_wait_inbox` 的顶层参数可用 `from` 筛选来信。违规返回 HTTP 400，错误标识为 `identity_field_rejected`，本机 JSON 在 `error.code` 返回，MCP 在 `error.data.code` 返回并保留 JSON-RPC 错误码 `-32600`。
- `hub_send_and_wait` 接受 `to`、`text`、`operationId` 和可选的 `timeoutSeconds`。默认等待 60 秒，最多 300 秒，0 立即检查。相同请求重试沿用原操作号。返回 pending 时，将 `correlationId` 传给 `hub_wait_inbox` 续等。
- `hub_read_inbox` 用末条消息的 `id` 作为 `sinceCursor`。处理后调用 `hub_ack`，传 `messageIds` 数组。所有消息均带 `contentOrigin=peer`。
- 任务优先级取 `p0` 到 `p3`。建卡的 `assigneeAgentId` 设置首选同伴。就绪卡可以用 `hub_task_assign` 指定同伴并派发，或用 `hub_task_launch` 按首选同伴启动。交接单通过 `hub_submit_handoff` 的 `taskId`、`handoff` 和可选的 `operationId` 提交，保存为任务交付留言。
