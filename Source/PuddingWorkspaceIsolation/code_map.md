# PuddingWorkspaceIsolation 代码地图

> 上级索引：[Source](../code_map.md) · 定位：流水线工作区隔离适配器实现（仅引用 `PuddingWorkspaceIsolation.Contracts`），支持 Git Worktree 链式分支隔离、串行共享与并行自动升格，以及目录弱隔离降级。 [PuddingHost](../PuddingHost/code_map.md) 注册实现，Platform 和 Runtime 只依赖[隔离契约](../PuddingWorkspaceIsolation.Contracts/code_map.md)。

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [WorkspaceIsolationManager.cs](WorkspaceIsolationManager.cs) | Git Worktree 创建/快照/回收集成 + 非 Git 显式降级目录弱隔离 + 路径穿越防护 | 施工队按 `RequireCleanWorktree` 安全移除干净工作树并保留分支。单元测试见 `Tests/Pudding.Components.Tests/PuddingWorkspaceIsolation/`（含真实临时 Git 仓库用例） |
| [WarmWorktreePool.cs](WarmWorktreePool.cs) | 按工作区与仓库限额租借，归还干净工作树，预演与修复超时初始化 | 生命周期文件锁与 worktree.py 互斥，过期租约不能归还新槽位 |
