# PuddingMcpServer.Contracts

MCP Server 组件的纯契约层（BCL only）：工具描述符、调用上下文、鉴权接口、进度回调与服务器选项。

| 文件 | 用途 | 关键符号 |
|---|---|---|
| `McpPermissionGroups.cs` | Hub 权限组名称常量（身份/同伴通信/任务只读/评论交接/任务管理/记忆检索） | `McpPermissionGroups` |
| `McpAuthContracts.cs` | Token 反查后的绑定主体、鉴权结果与解析器接口 | `ExternalAgentPrincipal`、`McpAuthResult`、`IMcpTokenAuthenticator` |
| `McpToolContracts.cs` | 工具声明、处理器接口、结果与入参异常、权限判定 | `McpToolDescriptor`、`IMcpServerToolHandler`、`McpToolInvocationContext`、`McpToolResult`、`McpToolInputException`、`McpToolAuthorization` |
| `McpProgressContracts.cs` | 工具执行期进度上报接口（映射为 `notifications/progress`） | `IMcpProgressReporter` |
| `McpServerOptions.cs` | 监听地址（默认 IPv4 回环，可选所有 IPv4 网卡）、来源网段 AllowedCidrs、端口、路径、协议版本、会话与心跳参数 | `McpServerOptions`、`Validate` |
| `PuddingMcpServer.Contracts.csproj` | 构建期锁死 BCL-only（禁止 ProjectReference / PackageReference / 非基础框架引用） | — |

约束：
- 不得引用 ASP.NET Core、Host 或任何上层工程；边界由 `EnforceMcpServerContractsBoundary` 编译期强制。
- 身份字段（AgentId/WorkspaceId/权限）只由 Token 解析器产生，请求体不接受身份声明。
