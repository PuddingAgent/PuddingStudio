using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPipelinePolicy;
using PuddingPipelineRouting;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using System.Data;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineLifecycle(TaskPipelineContext pipeline)
{
    internal async Task<TaskPipelineRunRecord> StartRunAsync(StartPipelineRunRequest request, CancellationToken ct = default)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var runId = await pipeline.Startup.StartPlanAsync(db, request, ct);
        await transaction.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal static async Task CheckTaskDependenciesAsync(
        PlatformDbContext db, string workspaceId, string? taskId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        var status = await WorkflowContextStore.ReadStatusAsync(db, workspaceId, taskId, ct);
        if (status.HasValue && (TaskStateMachine.IsHistoryOnly(status.Value) || status == WorkspaceTaskStatus.Completed))
            throw new PipelineTriggerRejectedException("任务已结束，不能启动工作流。");
        var evaluation = await TaskDependencyStore.EvaluateInContextAsync(db, workspaceId, taskId, ct)
            ?? throw new KeyNotFoundException("当前工作区找不到关联任务，请刷新看板后重新选择。");
        if (evaluation.State != TaskDependencyEvaluationState.Satisfied)
            throw new PipelineTaskBlockedException(evaluation);
    }

    internal async Task<TaskPipelineRunRecord> CancelRunAsync(string runId, string actor = "user", CancellationToken ct = default)
    {
        var existing = await pipeline.Runs.GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");

        // Fence new claims before signalling runners. Never remove the worktree out from under a writer.
        if (existing.Status is TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Failed)
            throw new InvalidOperationException("工作流已结束，请刷新后重试。");
        if (existing.Status != TaskPipelineRunStatus.Cancelled)
            await pipeline.TransitionStore.PauseRunAsync(runId, actor, ct);
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        // Descendants may own independent runners and leases. Stop them before releasing a parent lease.
        var children = await PipelineLifecycleStore.ChildRuns(db, runId, existing).ToListAsync(ct);
        foreach (var child in children) await CancelRunAsync(child, actor, ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        if (pipeline.Controls != null)
        {
            foreach (var (session, turn) in await TaskPipelineStore.RunningTurnsAsync(conn, null, existing, ct))
                await pipeline.Controls.SubmitAsync(new ExecutionControlCommand(session, turn,
                    ControlMessageKind.CancelRequested, "pipeline_stopped", actor, 1000), ct);
        }
        var flights = pipeline.Flights.Keys.Where(f => f.RunId == runId).ToArray();
        foreach (var flight in flights)
        {
            try { await flight.Source.CancelAsync(); }
            catch (ObjectDisposedException) when (flight.Done.Task.IsCompleted) { }
        }
        try { await Task.WhenAll(flights.Select(f => f.Done.Task)).WaitAsync(TimeSpan.FromSeconds(10), ct); }
        catch (TimeoutException) { throw new InvalidOperationException("正在等待节点停止，请稍后重试。"); }

        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if ((await TaskPipelineStore.RunningTurnsAsync(conn, tx, existing, ct)).Count != 0 || pipeline.Flights.Keys.Any(f => f.RunId == runId))
            throw new InvalidOperationException("仍有执行在运行，请等待节点停止后重试。");
        await PipelineLifecycleStore.CancelRunAsync(conn, tx, nowMs, runId, ct);
        await PipelineLifecycleStore.CancelNodesAsync(conn, tx, nowMs, runId, ct);
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunCancelled, null, actor, "流水线已取消", nowMs, ct);

        await tx.CommitAsync(ct);
        // A cancelled run with outstanding leases still blocks closing. A retry resumes cleanup.
        var stopped = (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
        foreach (var node in stopped.Nodes.Where(n => n.LeaseId != null))
        {
            await pipeline.NodeLease.TryReleaseNodeLeaseAsync(node, removeBranch: false, ct, requireRelease: true);
            await PipelineLifecycleStore.ClearLeaseAsync(conn, runId, node, ct);
        }
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal async Task<TaskPipelineRunRecord> RollbackRunToNodeAsync(
        string runId,
        string targetNodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
    {
        var run = await pipeline.Runs.GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = run.Definition
            ?? throw new InvalidOperationException("Pipeline run has no definition.");

        if (!def.Nodes.Any(n => n.NodeId == targetNodeId)) throw new KeyNotFoundException($"Node '{targetNodeId}' not found.");
        if (run.GraphId == PipelineDefinitionStore.SingleGraph)
            throw new InvalidOperationException("单卡模板由平台按本版验收结果控制返修。");
        var resetNodeIds = new PipelinePortRouter(def).ForwardClosure([targetNodeId]);

        await using (var check = await pipeline.DbFactory.CreateDbContextAsync(ct))
            await CheckTaskDependenciesAsync(check, run.WorkspaceId, run.TaskId, ct);
        // 释放受影响下游节点的隔离目录/Worktree
        var resetSet = new HashSet<string>(resetNodeIds, StringComparer.Ordinal);
        foreach (var node in run.Nodes.Where(n => resetSet.Contains(n.NodeId)))
            await pipeline.NodeLease.TryReleaseNodeLeaseAsync(node, removeBranch: false, ct);

        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var nodeId in resetNodeIds)
        {
            await PipelineTransitionStore.CancelChildRunsAsync(conn, tx, runId, nodeId, nowMs, ct);
            var nodeSpec = def.Nodes.First(n => n.NodeId == nodeId);
            var nextStatus = string.Equals(nodeId, targetNodeId, StringComparison.Ordinal)
                ? PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(nodeSpec.ApprovalGateMode)
                : PipelineNodeLifecycleStatus.Pending;

            await PipelineLifecycleStore.RollbackNodeAsync(conn, tx, nextStatus, nowMs, runId, nodeId, ct);

            await PipelineLifecycleStore.RollbackHandoffAsync(conn, tx, nowMs, runId, nodeId, ct);
        }

        await PipelineTransitionStore.RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunRolledBack, targetNodeId, actor,
            $"已撤回至节点「{targetNodeId}」，重置 {resetNodeIds.Count} 个节点" + (string.IsNullOrWhiteSpace(reason) ? "" : $"：{reason}"),
            nowMs, ct);

        await tx.CommitAsync(ct);
        return (await TaskPipelineStore.GetRunInternalAsync(conn, runId, ct))!;
    }

    internal static string Truncate(string text, int maxLen)
        => string.IsNullOrEmpty(text) || text.Length <= maxLen ? text : text[..maxLen] + "…";
}
