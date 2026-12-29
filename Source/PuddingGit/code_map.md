# PuddingGit 代码地图

[上级地图](../code_map.md) · [独立工程](PuddingGit.csproj) · [组件测试](../../Tests/Pudding.Components.Tests/PuddingGit/)

- [GitRepository](GitRepository.cs) 验证给定项目和工作树的仓库归属，读取状态（含上游/领先落后/冲突/进行中操作）、分支、分页历史、提交搜索、分支解析与祖先判定。
- [GitDiffFiles](GitDiffFiles.cs) 提供变更文件清单摘要（`DiffFilesAsync`，`--raw --numstat -z`，含状态/增删行/二进制/超大标记/重命名旧路径/分页）与单文件/全量 `DiffAsync`。
- [GitRemotes](GitRemotes.cs) 读取本地 `.git/config` 全部 remotes 并对 URL 脱敏与识别 GitHub 仓库。
- [GitWorktrees](GitWorktrees.cs) 解析全量 worktree（含主树/锁定/分离 HEAD/prunable）、读写 `#449` `pudding-lifecycle.json` 并提供工作树安全巡检（脏树/忽略文件/隐藏索引/嵌套仓库/体积估算）。
- [GitWriteProcess](GitWriteProcess.cs) 与 [GitWriteWorktrees](GitWriteWorktrees.cs) 提供受控本地写原语（`stage`/`unstage`/`commit`/`branch`/`remote`/`worktree add&remove`/lifecycle 更新），由 [GitLifecycleLock](GitLifecycleLock.cs) 与 `Tools/Dev/worktree.py` 共用 `.git/pudding-lifecycle.lock` 串行互斥，参数由 [GitArguments](GitArguments.cs) 白名单校验。
- [GitProcess](GitProcess.cs) 和 [GitHubCommand](GitHubCommand.cs) 共用[受限进程执行器](RestrictedProcess.cs)，隔离配置、禁 hooks/ext-diff/textconv、限制耗时和字节数，取消或超时回收进程树。
- [GitHubReader](GitHubReader.cs) 读取 Issue、PR、检查和工作流，命令固定到经校验的 GitHub 仓库。
