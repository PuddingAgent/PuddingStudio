# PuddingPlatform / Data 代码地图

[上级索引](../code_map.md) · 应用层的数据装配与接口模型

| 路径 | 用途 |
|------|------|
| [PlatformSchemaInitializer.cs](PlatformSchemaInitializer.cs) | 编排平台表初始化、执行租约回收与业务恢复。只在独占启动时回收旧运行租约 |
| [MemoryDatabaseRegistration.cs](../../PuddingPlatform.Maintenance/Modules/MemoryDatabaseRegistration.cs) | 注册独立的记忆库上下文 |
| [Dtos/](Dtos/) | 应用接口传输与投影模型 |

EF 上下文、工厂、数据库注册和诊断见 [Persistence](../../PuddingPlatform.Persistence/code_map.md)。
