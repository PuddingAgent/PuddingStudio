# PuddingMcpServer

MCP Streamable HTTP 服务端实现（协议与鉴权，独立组件，不接入 PuddingHost）：`/mcp` 端点、本地 JSON 兜底端点、Host/Origin 校验、Bearer Token 鉴权与权限裁剪。

| 文件 | 用途 | 关键符号 |
|---|---|---|
| `McpServerRuntime.cs` | 组合根：工具注册表、权限裁剪列表、鉴权委托、会话存储 | `McpServerRuntime`、`ListTools`、`TryGetHandler`、`AuthenticateAsync` |
| `McpServerMiddleware.cs` | Host/Origin、全网卡来源 CIDR 与失败限流、Bearer 鉴权、两端身份校验、JSON-RPC 分发与 SSE | `InvokeAsync`、`HandleToolsCallAsync`、`HandleMcpGetAsync`、`HandleLocalToolAsync` |
| `McpHostGuard.cs` | 本机 Host 限 `127.0.0.1`/`localhost`，跨设备 Host 须匹配网卡 IP，Origin 仅限本机 | `McpHostGuard.IsAllowedHost`、`IsAllowedOrigin` |
| `McpJsonRpcProtocol.cs` | JSON-RPC 2.0 解析、错误码、身份字段拒绝检查、Schema 克隆 | `McpJsonRpcProtocol`、`McpJsonRpcErrors` |
| `McpSessionStore.cs` | 会话按主体及凭据有效期隔离，凭据失效或停机时关闭 SSE | `McpSessionStore`、`McpSession` |
| `ProgressReporters.cs` | 进度上报实现：向会话 SSE 订阅者广播 `notifications/progress` | `SessionProgressReporter`、`NullProgressReporter` |
| `McpServerApplicationExtensions.cs` | 宿主装配入口（S2 使用）：`app.UseMcpServer(runtime)` | `UseMcpServer` |
| `McpServerHost.cs` | 独立 HTTP 宿主，默认 127.0.0.1，可显式选择 0.0.0.0 并提示明文传输风险。监听地址和本机连接地址分开 | `McpServerHost.StartAsync` |
| `PuddingMcpServer.csproj` | 构建期锁死只依赖 Contracts + ASP.NET Core 共享框架（无 NuGet 包） | `EnforceMcpServerBoundary` |

协议要点：
- `initialize` 返回 `Mcp-Session-Id`；其余请求必须携带该头且会话归属与 Token 绑定的 AgentId+WorkspaceId 一致；`DELETE /mcp` 结束会话（204），之后同会话请求返回 404（-32004）。
- 全局最多 256 个会话，每个工作区内每个智能体最多 32 个会话，每会话最多 4 个进度流，超限返回 429。每个流仅保留最近 64 条待发送进度。
- JSON-RPC 缺少 id 表示通知，显式 null 返回 -32600。身份字段或会话校验失败时保留合法请求 id。
- `tools/list` 按主体 `AllowedPermissions` / `AllowedToolPacks` 动态裁剪；未授权工具调用返回 JSON-RPC error -32003；未知工具 -32602。
- 两端递归拒绝身份字段，命中返回 400。仅声明 `McpToolDescriptor.AllowsFromFilter` 的工具可在参数顶层使用 `from`。
- `GET /mcp` 为 SSE 流（`text/event-stream`），推送 `notifications/progress`；工具调用带 `_meta.progressToken` 时按 `ProgressHeartbeatInterval` 自动发送心跳。
- 本地兜底仅接受回环连接。`POST /api/local-hub/v1/tools/<toolName>` 与 MCP 共用鉴权与权限，响应 `{ ok, tool, isError, content }`；未授权 403、未知工具 404、参数错误 400。HTTP 200 的 `ok` 表示传输成功，工具是否报错看 `isError`。
- 鉴权与工具异常只记录阶段、异常类型、错误号和追踪 ID，避免在诊断中暴露令牌和参数。
