# PuddingMcpServer

MCP Streamable HTTP 服务端实现（协议与鉴权，独立组件，不接入 PuddingHost）：`/mcp` 端点、本地 JSON 兜底端点、Host/Origin 校验、Bearer Token 鉴权与权限裁剪。

| 文件 | 用途 | 关键符号 |
|---|---|---|
| `McpServerRuntime.cs` | 组合根：工具注册表、权限裁剪列表、鉴权委托、会话存储 | `McpServerRuntime`、`ListTools`、`TryGetHandler`、`AuthenticateAsync` |
| `McpServerMiddleware.cs` | HTTP 传输：Host/Origin 校验 → Bearer 鉴权 → JSON-RPC 分发（POST/GET/DELETE `/mcp`）与本地 JSON 工具端点 | `McpServerMiddleware`、`HandleMcpPostAsync`、`HandleToolsCallAsync`、`HandleMcpGetAsync`、`HandleMcpDeleteAsync`、`HandleLocalToolAsync` |
| `McpHostGuard.cs` | 防 DNS Rebinding：Host 仅 `127.0.0.1`/`localhost`（可带端口），Origin 仅本机来源 | `McpHostGuard.IsAllowedHost`、`IsAllowedOrigin` |
| `McpJsonRpcProtocol.cs` | JSON-RPC 2.0 解析、错误码、身份字段拒绝检查、Schema 克隆 | `McpJsonRpcProtocol`、`McpJsonRpcErrors` |
| `McpSessionStore.cs` | 会话（绑定 AgentId+WorkspaceId）、SSE 订阅通道、空闲过期 | `McpSessionStore`、`McpSession` |
| `ProgressReporters.cs` | 进度上报实现：向会话 SSE 订阅者广播 `notifications/progress` | `SessionProgressReporter`、`NullProgressReporter` |
| `McpServerApplicationExtensions.cs` | 宿主装配入口（S2 使用）：`app.UseMcpServer(runtime)` | `UseMcpServer` |
| `McpServerHost.cs` | 独立回环 HTTP 宿主（Kestrel 仅监听 127.0.0.1，端口 0 自动分配） | `McpServerHost.StartAsync` |
| `PuddingMcpServer.csproj` | 构建期锁死只依赖 Contracts + ASP.NET Core 共享框架（无 NuGet 包） | `EnforceMcpServerBoundary` |

协议要点：
- `initialize` 返回 `Mcp-Session-Id`；其余请求必须携带该头且会话归属与 Token 绑定的 AgentId+WorkspaceId 一致；`DELETE /mcp` 结束会话（204），之后同会话请求返回 404（-32004）。
- `tools/list` 按主体 `AllowedPermissions` / `AllowedToolPacks` 动态裁剪；未授权工具调用返回 JSON-RPC error -32003；未知工具 -32602。
- 请求体（信封 / params / arguments）不接受 `workspaceId`、`actorId`、`agentId` 等身份字段（信封层还拒绝 `from`；arguments 层允许 `from` 作为 `hub_wait_inbox` 过滤参数），命中返回 400。
- `GET /mcp` 为 SSE 流（`text/event-stream`），推送 `notifications/progress`；工具调用带 `_meta.progressToken` 时按 `ProgressHeartbeatInterval` 自动发送心跳。
- 本地兜底：`POST /api/local-hub/v1/tools/<toolName>` 与 MCP 共用鉴权与权限，响应 `{ ok, tool, isError, content }`；未授权 403、未知工具 404、参数错误 400。
- Token 明文不写入任何响应、日志或错误消息。
