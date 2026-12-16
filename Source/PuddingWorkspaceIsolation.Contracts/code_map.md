# PuddingWorkspaceIsolation.Contracts 代码地图

> 上级索引：[Source](../code_map.md) · 定位：流水线工作区隔离契约（BCL-only），定义三种隔离模式（`IsolatePerNode` / `ShareSerialWorktree` / `DirectoryWeakIsolation`）、隔离租约与快照接口。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [WorkspaceIsolationContracts.cs](WorkspaceIsolationContracts.cs) | `IWorkspaceIsolationProvider`、`WorkspaceIsolationLease`、`WorkspaceIsolationRequest`、`WorkspaceIsolationSnapshot` | BCL-only；编译期禁止反向引用上层项目 |
