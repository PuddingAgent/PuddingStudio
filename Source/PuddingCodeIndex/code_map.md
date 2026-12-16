# PuddingCodeIndex 代码地图

> 上级索引：[Source](../code_map.md) · 定位：代码索引基础设施组件（契约、SQLite 存储、文件变更捕获管线、维护调度与范围解析）。检索契约与编排已独立至 [`PuddingRetrieval.Contracts`](../PuddingRetrieval.Contracts/code_map.md) / [`PuddingRetrieval`](../PuddingRetrieval/code_map.md)，共享值类型已下沉至 [`PuddingDomain.Contracts`](../PuddingDomain.Contracts/code_map.md)。

## 目录结构

| 目录 | 职责 | 关键入口 |
|------|------|----------|
| [Contracts/](Contracts/) | 索引存储、全量/增量/批量索引器、调度、维护观测、范围与源扫描端口 | [ICodeIndexer.cs](Contracts/ICodeIndexer.cs) · [ICodeIndexStore.cs](Contracts/ICodeIndexStore.cs) · [ICodeIndexMaintenance.cs](Contracts/ICodeIndexMaintenance.cs) · [CodeSourceManifestContracts.cs](Contracts/CodeSourceManifestContracts.cs) |
| [Services/CodeIndex/](Services/CodeIndex/) | 变更捕获管线（监视器、有界队列、防抖折叠、维护循环、校准、源变更检测与更新编排） | [CodeIndexMaintenanceService.cs](Services/CodeIndex/CodeIndexMaintenanceService.cs) · [CodeSourceMaintenanceCoordinator.cs](Services/CodeIndex/CodeSourceMaintenanceCoordinator.cs) · [CodeIndexCalibrationService.cs](Services/CodeIndex/CodeIndexCalibrationService.cs) · [CodeSourceUpdatePlanner.cs](Services/CodeIndex/CodeSourceUpdatePlanner.cs) |
| [Services/](Services/) | 调度器、多语言组合索引器、语义差异、范围注册/解析与项目根探测 | [CodeIndexScheduler.cs](Services/CodeIndexScheduler.cs) · [CompositeCodeIndexer.cs](Services/CompositeCodeIndexer.cs) · [CodeIndexScopeResolver.cs](Services/CodeIndexScopeResolver.cs) |
| [Storage/](Storage/) | SQLite 索引库与源维护账本持久化实现 | 目录内 `SqliteCodeIndexStore*.cs` |

## 关键不变量

- **单向依赖（编译期强制）**：本组件**不得引用** `PuddingCodeIntelligence`（ADR-089）；`ICodeIndexer` 定义在此，Roslyn/TS 实现留在 `PuddingCodeIntelligence`。
- **增量安全**：变更队列满时不阻塞写入方；扫描 `Complete=false` 绝不触发删除或推进水位。
