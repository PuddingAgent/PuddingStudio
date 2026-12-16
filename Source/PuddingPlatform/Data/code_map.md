# PuddingPlatform / Data 代码地图

> 上级索引：[PuddingPlatform](../code_map.md) · 定位：EF Core 数据上下文、SQLite 连接与语句诊断、实体及数据访问契约。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [PlatformDbContext.cs](PlatformDbContext.cs) | 平台主库（`pudding_platform.db`）EF Core DbContext | 与各 `*SchemaBootstrapper` 共用表名/索引常量 |
| [PlatformDbContextFactory.cs](PlatformDbContextFactory.cs) | 设计期与独立工具用的 DbContext 工厂 | — |
| [PlatformSqliteConnectionInterceptor.cs](PlatformSqliteConnectionInterceptor.cs) | SQLite 连接 PRAGMA 与生命周期拦截器 | — |
| [ConversationReadModelSchema.cs](ConversationReadModelSchema.cs) | 会话首屏读模型表名与索引名单一定义点 | `conversation_events` 查询索引仅在显式维护窗口创建 |
| [Entities/](Entities/) | 全量 EF Core 持久化实体（会话、消息、事件、Task、Goal、Review、Token、External Token 等） | 按需按实体名查找，不在此逐个罗列 |
| [Dtos/](Dtos/) | 数据层传输与投影 DTO | — |
| [Diagnostics/](Diagnostics/) | EF `DbCommandInterceptor` 归一化 SQL 语句级统计探针（[SqlStatementKey.cs](Diagnostics/SqlStatementKey.cs) · [SqlStatementMetricsInterceptor.cs](Diagnostics/SqlStatementMetricsInterceptor.cs)） | 默认关闭，`Diagnostics:SqlStatementMetrics:Enabled=true` 才启用；有界 512 形状 |
