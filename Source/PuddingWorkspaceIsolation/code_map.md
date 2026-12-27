# PuddingWorkspaceIsolation 代码地图

> 上级索引：[Source](../code_map.md) · 定位：流水线工作区隔离适配器实现（仅引用 `PuddingWorkspaceIsolation.Contracts`），支持 Git Worktree 链式分支隔离、串行共享与并行自动升格，以及目录弱隔离降级。 [PuddingHost](../PuddingHost/code_map.md) 注册实现，Platform 和 Runtime 只依赖[隔离契约](../PuddingWorkspaceIsolation.Contracts/code_map.md)。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [WorkspaceIsolationManager.cs](WorkspaceIsolationManager.cs) | Git Worktree 创建/快照/回收集成 + 非 Git 显式降级目录弱隔离 + 路径穿越防护 | 施工队按 `RequireCleanWorktree` 安全移除干净工作树并保留分支。单元测试见 `Tests/Pudding.Components.Tests/PuddingWorkspaceIsolation/`（含真实临时 Git 仓库用例） |
