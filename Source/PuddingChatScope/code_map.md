# PuddingChatScope

`ScopedSessionKey.cs` 定义会话键、实例生命周期与授权规则。`Contracts.cs` 定义会话解析、任务权限和临时实例生命周期接口。该工程只依赖 BCL，`AllowedProjectReferences=__none__` 由 `PUDDING001` 执行。

## 会话与身份

- `ResidentMain` 禁止传 `taskId`，常驻实例可用。已有只读 `conversation-open` 继续支持 304 和 404。
- `TaskBound` 需要 `taskId`。常驻实例和本卡活动实例可用。回收后只读已有历史。
- `POST /api/workspaces/{workspaceId}/sessions/ensure-scoped` 接受 `scope`（`resident` 或 `task`，也接受对应枚举名）、`agentId`、`taskId`，可选 `sessionId`、`messageLimit`。返回 `sessionId`、`conversationId`、`scope`（枚举名）、`readOnly` 和 `snapshot`。传入 `sessionId` 时仅验证已有绑定。
- 任务范围只信认证主体的 `NameIdentifier` 或 `sub`。工作区、所有者、任务和实例四项共同定位持久化文件。会话标识仅用于查找，权限每次重新检查。`tchat-` 是保留前缀。历史、命令与 SSE 沿用既有路由，可用 `X-Task-Id` 和 `X-Workspace-Id` 额外约束目标。
- 默认名录和详情只展示常驻实例。`?lifecycle=task&taskId=...` 经授权后只返回本卡可用的临时实例。当前阶段未提供临时实例创建和回收入口。

## 验证

- 叶工程测试归入 `Component.PuddingChatScope`。
- 作用域、名录与首屏用例见 `ScopedChatSessionServiceTests`、`WorkspaceAgentRosterProviderTests`、`SessionBootstrapQueryServiceTests`。
- [ScopedChatHttpTests](../../Tests/Pudding.AgentWebApi.IntegrationTests/PuddingWebApi/ScopedChatHttpTests.cs) 使用隔离文件目录、SQLite 和 Kestrel 随机本机端口，覆盖独立仓库竞写、重启、双流回放、撤权及评论隔离。
- 在仓库根目录运行 `dotnet test Tests/Pudding.AgentWebApi.IntegrationTests/Pudding.AgentWebApi.IntegrationTests.csproj --filter "FullyQualifiedName~ScopedChatHttpTests"`。默认使用 .NET 客户端。设置环境变量 `PUDDING_CHAT_WEB_TEST=1` 后，十轮发送用例由 [React 双窗](../PuddingPlatformAdmin/src/pages/chat/components/ChatMain.loopback.tsx) 驱动，需已安装前端依赖。该进程与前端 Jest 共用生成目录，请串行运行。
