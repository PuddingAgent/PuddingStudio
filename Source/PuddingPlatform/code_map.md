# PuddingPlatform 代码地图

> 上级索引：[Source](../code_map.md) · 定位：平台业务层，承载会话、Web/External API、消息网关与 Task/Goal 调度。平台库持久化由 [Persistence](../PuddingPlatform.Persistence/code_map.md) 提供。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `Services/` | 会话状态、读模型投影、Message Fabric、Goal/Task/Review 调度、Agent/工作区管理与存储治理 | [Services/code_map.md](Services/code_map.md) |
| `Controllers/` | Web 管理端 API（`Api/`）与外部集成 API v1（`External/V1/`） | [Controllers/code_map.md](Controllers/code_map.md) |
| `Data/` | 应用 DTO、记忆库注册与平台库启动顺序 | [Data/code_map.md](Data/code_map.md) |

## 其他目录入口

| 路径 | 用途 |
|------|------|
| [Middleware/TraceableExceptionMiddleware.cs](Middleware/TraceableExceptionMiddleware.cs) | 统一异常处理与带 Error ID 的可追踪失败响应 |
| [Modules/](Modules/) | 工作区、任务与目标、存储、会话、消息和模型等域的服务装配。会话模块同时注册作用域访问过滤器 |
| [Middleware/MobileAuthRateLimitMiddleware.cs](Middleware/MobileAuthRateLimitMiddleware.cs) | 路由匹配后、认证和设备验签前，限制移动认证匿名请求，首次初始化只限直连回环并分开限制读写频次 |
| [Security/WorkspaceDownloadTickets.cs](Security/WorkspaceDownloadTickets.cs) | 仅文件下载路由接受短效票据。每次都检查账号版本和工作区权限，媒体后续 Range 还需浏览器凭据 |
| [Security/SkillHubApiKeyAuthenticationHandler.cs](Security/SkillHubApiKeyAuthenticationHandler.cs) | SkillHub API Key 认证处理（其余 External Token 安全服务见 `Services/Security/`） |
| [平台库](../PuddingPlatform.Persistence/code_map.md) | 上下文与 EF 迁移同程序集，启动时按域补齐存量库 |
| [Models/](Models/) · [Utils/](Utils/) | 平台内部辅助模型与工具 |

## 关键不变量

- **单写者与事务边界**：`ConversationProjector` 与读模型状态在同事务提交；`ConversationEventStore.GetBoundsAsync` 复用 `(conversation_id, sequence)` 索引两端点，不得改回 `MIN/MAX`。
- **存量库升级**：运行时依赖 `EnsureCreated` + 幂等 `*SchemaBootstrapper`（`PRAGMA table_info` 守卫 + `ALTER TABLE`），不为旧格式叠兼容层。
- **读路径有界**：统一打开与历史/过程分页（`ConversationOpenQueryService`）遵循只读、有界扫描与稳定游标合同，GET 绝不重放或补建状态。
