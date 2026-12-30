using System.Text;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineNodePrompt
{
    internal static string BuildNodeExecutionPrompt(
        TaskPipelineRunRecord run,
        PipelineNodeSpec node,
        IReadOnlyList<TaskPipelineHandoffRecord> upstreamHandoffs,
        WorkspaceIsolationLease lease)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 流水线节点任务：{node.Title} (`{node.NodeId}`)");
        sb.AppendLine($"- 流水线：{run.Title} (`{run.RunId}`)");
        sb.AppendLine($"- 隔离工作目录：`{lease.WorkingDirectoryPath}`（模式：{lease.EffectiveMode}{(lease.GitBranchName is not null ? $"，分支 `{lease.GitBranchName}`" : "")}）");
        sb.AppendLine($"- 节点目标：{node.Objective}");
        if (lease.EffectiveMode == WorkspaceIsolationMode.DirectoryWeakIsolation)
        {
            sb.AppendLine("- 隔离环境说明：当前工作区未绑定 Git 仓库，已自动降级为独立隔离目录；请基于任务输入直接在本目录内创建/修改产物文件并完成自测。若任务明确要求修改某外部仓库代码而目录内尚未提供，请说明缺失的仓库路径或输入。");
        }

        if (!string.IsNullOrWhiteSpace(run.InputPayloadJson))
        {
            sb.AppendLine();
            sb.AppendLine("## 流水线初始输入");
            sb.AppendLine(run.InputPayloadJson);
        }
        else
        {
            var fallbackInitialPrompt = ExtractEntryNodeUserPrompt(run);
            if (!string.IsNullOrWhiteSpace(fallbackInitialPrompt))
            {
                sb.AppendLine();
                sb.AppendLine("## 流水线初始输入");
                sb.AppendLine(fallbackInitialPrompt);
            }
        }

        if (upstreamHandoffs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 上游节点交接包（Handoff Context）");
            foreach (var h in upstreamHandoffs)
            {
                sb.AppendLine($"### 来自 `{h.FromNodeId}`（v{h.Version}）");
                if (!string.IsNullOrWhiteSpace(h.GitBranchName))
                    sb.AppendLine($"- Git 分支：`{h.GitBranchName}`，提交：`{h.HeadCommitSha ?? "n/a"}`");
                if (h.ChangedFiles.Count > 0)
                    sb.AppendLine($"- 变更文件：{string.Join(", ", h.ChangedFiles)}");
                if (string.Equals(h.DownstreamContextMode, "replace", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(h.DownstreamMessageMarkdown))
                {
                    sb.AppendLine(h.DownstreamMessageMarkdown);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(h.SummaryMarkdown))
                        sb.AppendLine(h.SummaryMarkdown);
                    if (!string.IsNullOrWhiteSpace(h.DownstreamMessageMarkdown))
                    {
                        sb.AppendLine();
                        sb.AppendLine("**附加交接指令**：");
                        sb.AppendLine(h.DownstreamMessageMarkdown);
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static string? ExtractEntryNodeUserPrompt(TaskPipelineRunRecord run)
    {
        if (run.Definition is null || run.Nodes.Count == 0)
            return null;

        var nodesWithForwardIncoming = run.Definition.Edges
            .Where(e => PipelineEdgeOutcomes.IsForwardCompletionOutcome(e.Outcome))
            .Select(e => e.ToNodeId)
            .ToHashSet(StringComparer.Ordinal);

        var prompts = run.Nodes
            .Where(n => !nodesWithForwardIncoming.Contains(n.NodeId))
            .SelectMany(n => n.Messages)
            .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content.Trim())
            .Where(c => c.Length > 0)
            .ToArray();

        return prompts.Length == 0 ? null : string.Join("\n\n", prompts);
    }

    internal static string BuildOperatorInputText(TaskPipelineRunRecord run, IReadOnlyList<TaskPipelineHandoffRecord> upstream)
    {
        var sb = new StringBuilder();
        if (upstream.Count > 0)
        {
            foreach (var h in upstream)
            {
                if (!string.IsNullOrWhiteSpace(h.SummaryMarkdown))
                    sb.AppendLine(h.SummaryMarkdown);
                if (!string.IsNullOrWhiteSpace(h.DownstreamMessageMarkdown))
                    sb.AppendLine(h.DownstreamMessageMarkdown);
            }
        }
        if (sb.Length == 0 && !string.IsNullOrWhiteSpace(run.InputPayloadJson))
            sb.AppendLine(run.InputPayloadJson);
        if (sb.Length == 0)
            sb.AppendLine(run.Title);
        return sb.ToString().Trim();
    }
}
