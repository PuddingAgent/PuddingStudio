# PuddingPlatform 代码地图

> 上级索引：[Source](../code_map.md) · 定位：平台业务层，承载会话、消息网关与 Task/Goal 调度。HTTP 入口见 [Api](../PuddingPlatform.Api/code_map.md)。平台库持久化由 [Persistence](../PuddingPlatform.Persistence/code_map.md) 提供。

[多智能体编排](../PuddingPlatform.Orchestration/code_map.md)、[子代理](../PuddingPlatform.SubAgents/code_map.md)、[存储与索引](../PuddingPlatform.Maintenance/code_map.md)、[渠道工具](../PuddingPlatform.ChannelTools/code_map.md)分别由独立的应用程序集提供，组合根按原有顺序装配。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `Services/` | 会话状态、读模型投影、Message Fabric、Goal/Task/Review 调度、Agent/工作区管理与存储治理 | [Services/code_map.md](Services/code_map.md) |
| `Data/` | 应用 DTO、记忆库注册与平台库启动顺序 | [Data/code_map.md](Data/code_map.md) |

## 其他目录入口

| 路径 | 用途 |
|------|------|
| [Modules/](Modules/) | 工作区、任务与目标、存储、会话、消息和模型等域的服务装配 |
| [Views/](../PuddingPlatform.Api/Views/) · [wwwroot/](../PuddingPlatform.Api/wwwroot/) | 共享 Razor 布局、页面与静态资源，保留原资源地址 |
| [平台库](../PuddingPlatform.Persistence/code_map.md) | 上下文与 EF 迁移同程序集，启动时按域补齐存量库 |
| [Models/](Models/) · [Utils/](Utils/) | 平台内部辅助模型与工具 |

## 关键不变量

- **单写者与事务边界**：`ConversationProjector` 与读模型状态在同事务提交；`ConversationEventStore.GetBoundsAsync` 复用 `(conversation_id, sequence)` 索引两端点，不得改回 `MIN/MAX`。
- **存量库升级**：运行时依赖 `EnsureCreated` + 幂等 `*SchemaBootstrapper`（`PRAGMA table_info` 守卫 + `ALTER TABLE`），不为旧格式叠兼容层。
- **读路径有界**：统一打开与历史/过程分页（`ConversationOpenQueryService`）遵循只读、有界扫描与稳定游标合同，GET 绝不重放或补建状态。
