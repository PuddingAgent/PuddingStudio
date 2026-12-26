# PuddingMcpServer.Tests

独立测试套件（MSTest，`TestCategory=Component.PuddingMcpServer`）：启动 `McpServerHost` 默认监听 127.0.0.1 临时端口，另测 0.0.0.0 和实际网卡地址，用真实 HTTP 覆盖鉴权、Host/Origin 校验、权限裁剪、tools/call、SSE 进度与本地兜底端点。

| 文件 | 覆盖 |
|---|---|
| `TestSupport.cs` | 测试 Token/主体、测试工具、共享宿主（AssemblyInitialize）、HTTP 与 SSE 助手 |
| `McpServerAuthAndOriginTests.cs` | 401（无/非法 Token、禁用 Agent）、非法 Origin 403、非法 Host 403、本机来源放行 |
| `McpServerProtocolTests.cs` | initialize、权限裁剪 tools/list、tools/call 往返 / 未知工具 / 未授权 / 参数错误、身份字段拒绝、会话归属 |
| `McpServerProgressAndSessionTests.cs` | GET SSE 进度通知、自动心跳、DELETE 会话失效与 SSE 关闭 |
| `LocalHubEndpointTests.cs` | 本地 JSON 端点：成功、403、404、400、身份字段拒绝、405 |
| [McpHardeningTests](McpHardeningTests.cs) | 会话与慢订阅者上限、启动失败回收、请求 ID、错误日志脱敏和传输状态 |

运行：`dotnet test Tests/PuddingMcpServer.Tests/PuddingMcpServer.Tests.csproj`
