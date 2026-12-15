using System.Text.Json;
using LibGit2Sharp;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools
{
    public sealed record GitStatusArgs
    {
        [ToolParam("Git repository path (defaults to current working directory)")]
        public string? Path { get; init; }

        [ToolParam("Include ignored files (build outputs, caches). Default: false; enable only when diagnosing ignore rules.")]
        public bool IncludeIgnored { get; init; }
    }

    [Tool(
        id: GitConstants.StatusId,
        name: "Git Status",
        description: "显示工作区状态（status）：已修改、已添加、已删除和未跟踪的文件。何时用：开始任何 Git 操作前先看状态，确认哪些文件有改动、当前分支名、工作区是否干净。怎么用/坑：只读操作、并发安全；返回 has_changes（工作区是否脏）与逐文件 state；state 为枚举字符串，可据此区分未跟踪/已暂存/已修改等状态。",
        category: ToolCategory.FileSystem,
        permission: ToolPermissionLevel.Low,
        safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
        SortOrder = 60,
        CatalogPath = "Git/状态与历史", ShortDescription = "查看仓库状态")]
    // 2026-08-28 裁定（依据用户 2026-08-28 指示）：git_status 纯本地只读查询（ReadOnly 标注），不写/删任何数据，Low+ReadOnly|ConcurrencySafe 免审直通
    public sealed class GitStatusTool : PuddingToolBase<GitStatusArgs>
    {
        protected override Task<ToolExecutionResult> ExecuteCoreAsync(
            GitStatusArgs args, ToolExecutionContext context, CancellationToken ct)
        {
            var repoPath = args.Path
                ?? HostFileToolPaths.ResolveWorkspaceRoot(context.WorkingDirectory);

            using var repo = new Repository(repoPath);
            var status = repo.RetrieveStatus(new StatusOptions { IncludeIgnored = args.IncludeIgnored });

            var entries = status.Select(e => new
            {
                path = e.FilePath,
                state = e.State.ToString()
            }).ToList();

            return Task.FromResult(ToolExecutionResult.Ok(JsonSerializer.Serialize(new
            {
                path = repoPath,
                branch = GitHeadIdentity.Describe(repo),
                has_changes = status.IsDirty,
                entries
            })));
        }
    }
}
