using System.Text.Json;
using LibGit2Sharp;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools
{
    [Tool(
        id: GitConstants.CommitId,
        name: "Git Commit",
        description: "使用给定消息创建提交（commit），可先暂存文件。何时用：把已完成并验证过的改动固化为历史节点；Files 缺省时只提交已暂存内容。怎么用/坑：Message 必填，建议写清变更内容；Files 可选，传入会先 stage 再提交；未配置 user.name/user.email 会失败；无任何暂存改动时默认报错，AllowEmpty 可提交空提交（慎用）。Create a commit with the given message, optionally staging files first; use to persist verified changes as a history node; Message is required, Files are staged first when provided, user.name/user.email must be configured, and AllowEmpty should be used sparingly",
        category: ToolCategory.FileSystem,
        permission: ToolPermissionLevel.Low,
        safety: ToolSafetyFlags.ConcurrencySafe,
        SortOrder = 67,
        CatalogPath = "Git/本地更改", ShortDescription = "提交改动")]
    // 2026-08-28 裁定（依据用户 2026-08-28 指示）：git_commit 仅追加提交历史（不删除/改写已有对象，误提交可 reset --soft 撤销），不构成数据损坏，Low+ConcurrencySafe 免审直通
    public sealed class GitCommitTool : PuddingToolBase<GitCommitArgs>
    {
        protected override Task<ToolExecutionResult> ExecuteCoreAsync(
            GitCommitArgs args, ToolExecutionContext context, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(args.Message))
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "Message is required."));
                }

                var repoPath = args.Path
                    ?? HostFileToolPaths.ResolveWorkspaceRoot(context.WorkingDirectory);

                using var repo = new Repository(repoPath);

                if (args.Files is { Length: > 0 })
                {
                    Commands.Stage(repo, args.Files);
                }

                var signature = repo.Config.BuildSignature(DateTimeOffset.Now);
                if (signature is null)
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "Unable to build a commit signature. Configure user.name and user.email in Git config."));
                }

                var options = new CommitOptions
                {
                    AllowEmptyCommit = args.AllowEmpty
                };

                var commit = repo.Commit(args.Message.Trim(), signature, signature, options);

                return Task.FromResult(ToolExecutionResult.Ok(JsonSerializer.Serialize(new
                {
                    path = repoPath,
                    sha = commit.Sha,
                    message = commit.MessageShort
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
