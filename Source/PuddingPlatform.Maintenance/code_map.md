# PuddingPlatform.Maintenance 代码地图

[Source](../code_map.md) · [程序集和引用边界](PuddingPlatform.Maintenance.csproj) · [平台持久层](../PuddingPlatform.Persistence/code_map.md)

管理存储、索引与原始会话日志检索。L4 只依赖下层组件，宿主负责跨模块装配。

## 入口

- [存储装配](Modules/StorageModule.cs)负责平台库维护、[记忆库注册](Modules/MemoryDatabaseRegistration.cs)与会话配置。
- [在线维护协调器](Services/StorageManagement/StorageMaintenanceCoordinator.cs)串行执行预览后的人工清理与自动清理，空闲时[分批回收空闲页](Services/StorageManagement/PlatformStorageReclaimer.cs)。
- [库存采样](Services/StorageManagement/StorageInventorySampler.cs)只读，按[顶层目录](Services/StorageManagement/StorageFileInventory.cs)合计计算容量告警，运行时明细不重复计入。
- [定期保留](Services/RetentionPruningService.cs)按有效策略驱动[自动作业](Services/StorageManagement/StorageAutomaticCleanupLoop.cs)，删除证据流之前调用[归档写入器](Services/RetentionArchiveWriter.cs)。
- [索引装配](Modules/IndexingModule.cs)共享查询与维护实例。[索引状态](Services/Indexing/FullTextIndexStatusProbe.cs)不触发惰性构造。
- [日志注册](SessionLogModule.cs)与[原始日志](Services/RawSessionLogService.cs)使用既有的会话事件和全文检索。
