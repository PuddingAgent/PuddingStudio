using System.Text.Json;
using LibGit2Sharp;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools
{
    public sealed record GitBranchSwitchArgs
    {
        [ToolParam("Git repository path (defaults to current working directory)")]
        public string? Path { get; init; }

        [ToolParam("Name of the branch to switch to")]
        public required string BranchName { get; init; }
    }

    [Tool(
        id: GitConstants.BranchSwitchId,
        name: "Git Branch Switch",
        description: "检出并切换到已有分支（branch checkout/switch）。何时用：在已存在的分支之间切换工作上下文。怎么用/坑：BranchName 必填且分支必须已存在（不存在先用 git_branch_create 创建）；工作区有未提交改动且与目标分支冲突时切换会失败，先 commit 或 stash；切换会直接改变工作区文件内容。",
        category: ToolCategory.FileSystem,
        permission: ToolPermissionLevel.Low,
        safety: ToolSafetyFlags.ConcurrencySafe,
        SortOrder = 65,
        CatalogPath = "Git/分支与标签", ShortDescription = "切换分支")]
    // 2026-08-27 裁定（依据用户 2026-08-27 指示）：git_branch_switch 为无损写（可再 switch 回原分支；与未提交改动冲突时拒绝），由 Medium 降为 Low+ConcurrencySafe 免审直通
    public sealed class GitBranchSwitchTool : PuddingToolBase<GitBranchSwitchArgs>
    {
        protected override Task<ToolExecutionResult> ExecuteCoreAsync(
            GitBranchSwitchArgs args, ToolExecutionContext context, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(args.BranchName))
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "BranchName is required."));
                }

                var repoPath = args.Path
                    ?? HostFileToolPaths.ResolveWorkspaceRoot(context.WorkingDirectory);

                using var repo = new Repository(repoPath);

                var branch = repo.Branches[args.BranchName.Trim()];
                if (branch is null)
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        $"Branch '{args.BranchName}' was not found in this repository."));
                }

                Commands.Checkout(repo, branch);

                // Branches[...] 也会匹配远端跟踪分支（origin/x），而检出远端跟踪分支会分离 HEAD；
                // 旧实现此时把 Head.FriendlyName 的 "(no branch)" 当 name 回给调用方，
                // 与同一回执里的 switched=true 互相矛盾。改用 Describe 报实际形态。
                return Task.FromResult(ToolExecutionResult.Ok(JsonSerializer.Serialize(new
                {
                    path = repoPath,
                    name = GitHeadIdentity.Describe(repo),
                    switched = true
                })));
            }
            catch (LibGit2SharpException ex)
            {
                return Task.FromResult(ToolExecutionResult.Fail(ex.Message));
            }
            catch (ArgumentException ex)
            {
                return Task.FromResult(ToolExecutionResult.Fail(ex.Message));
            }
        }
    }
}
