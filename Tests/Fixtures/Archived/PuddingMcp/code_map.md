# PuddingMcp

MCP 连接协调实现（PA-05C）：管生命周期、请求相关性与事件游标，宿主不感知传输细节。

[归档测试夹具](../code_map.md) · 仅供离线回归。

| 文件 / 目录 | 用途 | 关键符号 | 关联 | 约束 |
|---|---|---|---|---|
| `McpConnectionCoordinator.cs` | 协调 MCP 连接生命周期并推进事件游标 | `McpConnectionCoordinator`、`ConnectAsync`、`RequestAsync`、`AcceptEventsAsync`、`DrainAsync` | `Tests/Fixtures/Archived/PuddingMcp.Contracts/McpPorts.cs` | 启动失败绝不得报 Ready；请求需 Ready 且代际一致；drain 后拒绝新请求并释放传输 |
| `PuddingMcp.csproj` | 构建期锁死本工程只依赖端口工程 | — | `Tests/Fixtures/Archived/PuddingMcp.Contracts/PuddingMcp.Contracts.csproj` | `EnforceMcpBoundary` 目标会失败构建：引用非 Contracts 工程或任何 PackageReference 都报错 |
