# PuddingGit 代码地图

[上级地图](../code_map.md) · [独立工程](PuddingGit.csproj) · [组件测试](../../Tests/Pudding.Components.Tests/PuddingGit/)

- [GitRepository](GitRepository.cs) 验证给定项目和工作树的仓库归属，读取状态、工作树、分支、分页历史和统一差异。比较仅接受完整提交标识和字面相对路径。
- [GitProcess](GitProcess.cs) 和 [GitHubCommand](GitHubCommand.cs) 共用[受限进程执行器](RestrictedProcess.cs)，隔离配置、限制耗时和字节数，取消时回收进程树。
- [GitHubReader](GitHubReader.cs) 读取 Issue、PR、检查和工作流，命令固定到经校验的 GitHub 仓库。来源取自项目本地单一 origin。
- 工作树登记表含物理路径，仅供调用方与授权凭据求交集。响应投影、账号权限和交付快照由调用方处理。
