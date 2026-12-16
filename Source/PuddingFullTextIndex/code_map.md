# PuddingFullTextIndex 代码地图

> 上级索引：[Source](../code_map.md) · 定位：基于 Lucene.Net + jieba.NET 的通用全文索引引擎，涵盖搜索端口、局部增量维护与跨进程供给协调。

## 目录结构

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| [Contracts/](Contracts/) | 搜索/构建/新鲜度探针、统一变更集、局部维护与供给协调/租约契约 | [IFullTextSearchEngine.cs](Contracts/IFullTextSearchEngine.cs) · [IFullTextIndexMaintenanceEngine.cs](Contracts/IFullTextIndexMaintenanceEngine.cs) · [IFullTextIndexSupplyCoordinator.cs](Contracts/IFullTextIndexSupplyCoordinator.cs) · [FullTextChangeSet.cs](Contracts/FullTextChangeSet.cs) |
| [Infrastructure/](Infrastructure/) | Lucene 搜索引擎、路径/指纹解析、局部维护循环（`Maintenance/`）与供给协调实现 | [FullTextIndexPaths.cs](Infrastructure/FullTextIndexPaths.cs) · [FullTextPolicyFingerprint.cs](Infrastructure/FullTextPolicyFingerprint.cs) · [LuceneFullTextIndexMaintenance.cs](Infrastructure/Maintenance/LuceneFullTextIndexMaintenance.cs) · [LuceneFullTextIndexMaintenanceEngine.cs](Infrastructure/Maintenance/LuceneFullTextIndexMaintenanceEngine.cs) |

## 关键不变量

- **接口冻结**：`IFullTextSearchEngine` / `IFullTextIndexRootedEngine` 被 CLI 与多处替身实现，新能力一律走独立端口（如 `IFullTextIndexFreshnessProbe` / `IFullTextIndexMaintenanceEngine`）。
- **路径与指纹唯一真源**：语料根与索引路径只经 `FullTextIndexPaths` 解析；`.last_indexed` 指纹算法只由 `FullTextPolicyFingerprint` 定义，改动会导致全量重建。
- **水位推进边界**：仅在补偿扫描完整且无失败项时推进 checkpoint，watcher 批次永不推进水位线；写入配额越界整批不提交。
