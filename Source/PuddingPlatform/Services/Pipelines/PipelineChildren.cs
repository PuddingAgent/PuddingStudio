using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingWorkspaceIsolation.Contracts;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineChildren(TaskPipelineContext pipeline)
{
    internal async Task<bool> ExecuteWorkflowCallAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node,
        PipelineNodeSpec spec, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        // 首次执行只负责把计划和子运行一起落库。等待期间父节点不占用执行名额。
        // 恢复时以已保存的子运行清单为准，不能按最新模板重拆需求。
        List<ChildPipelineStore.ChildResult> children;
        await using (var db = await pipeline.DbFactory.CreateDbContextAsync(ct))
        {
            var conn = await TaskPipelineStore.OpenAsync(db, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var tx = transaction.GetDbTransaction();
            children = await ChildPipelineStore.ReadChildrenAsync(conn, tx, run.RunId, node, ct);
            if (children.Count == 0)
            {
                await PipelineLifecycle.CheckTaskDependenciesAsync(db, run.WorkspaceId, run.TaskId, ct);
                await ChildPipelineStore.ExpandWorkflowAsync(conn, tx, run, node, spec, ct);
                await transaction.CommitAsync(ct);
                return true;
            }
            await transaction.CommitAsync(ct);
        }

        var failed = children.Where(c => c.Status != nameof(TaskPipelineRunStatus.Completed)).ToArray();
        var summary = failed.Length == 0
            ? $"已汇总 {children.Count} 个子工作流的结果。"
            : $"有 {failed.Length} 个子工作流未完成，请检查 " + string.Join("、", failed.Select(c => c.RunId));
        var output = JsonSerializer.Serialize(new { count = children.Count, results = children }, PipelineDslJson.Options);
        return await pipeline.Components.CompleteDeterministicOrBranchComponentAsync(run, spec with { ApprovalGateMode = node.ApprovalGateMode },
            lease, failed.Length == 0, failed.Length == 0 ? "completed" : "failed", summary,
            failed.Length == 0 ? "workflow.joined" : "workflow.child_failed", output, ct);
    }
}
