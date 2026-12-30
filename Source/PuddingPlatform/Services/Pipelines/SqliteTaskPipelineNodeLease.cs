using System.Data;
using System.Text;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingPlatform.Services.Tasks;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private async Task<WorkspaceIsolationLease> EnsureNodeLeaseAsync(
        TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord nodeRun,
        PipelineNodeSpec nodeSpec,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(nodeRun.LeaseId)
            && !string.IsNullOrWhiteSpace(nodeRun.WorkingDirectoryPath)
            && Directory.Exists(nodeRun.WorkingDirectoryPath))
        {
            return new WorkspaceIsolationLease
            {
                LeaseId = nodeRun.LeaseId,
                RunId = run.RunId,
                NodeId = nodeRun.NodeId,
                Attempt = nodeRun.Attempt,
                EffectiveMode = nodeRun.EffectiveIsolationMode ?? WorkspaceIsolationMode.DirectoryWeakIsolation,
                WorkingDirectoryPath = nodeRun.WorkingDirectoryPath,
                GitRepositoryRoot = nodeRun.GitRepositoryRoot,
                SharedFromLeaseId = nodeRun.SharedFromLeaseId,
                GitBranchName = nodeRun.GitBranchName,
                BaseCommitSha = nodeRun.BaseCommitSha,
                HeadCommitSha = nodeRun.HeadCommitSha
            };
        }

        var def = run.Definition!;
        var policy = nodeSpec.Isolation ?? def.DefaultIsolation;
        var selectedSources = CollectUpstreamHandoffs(run, nodeSpec.NodeId).Select(h => h.FromNodeId).ToHashSet();
        var upstreamEdges = def.Edges.Where(e => e.ToNodeId == nodeSpec.NodeId && selectedSources.Contains(e.FromNodeId)).ToArray();
        WorkspaceIsolationLease? upstreamLease = null;
        int upstreamConsumerCount = 1;

        if (upstreamEdges.Length > 0)
        {
            var upstreamNodeId = upstreamEdges[0].FromNodeId;
            upstreamConsumerCount = def.Edges.Count(e => e.FromNodeId == upstreamNodeId);
            var upRun = run.Nodes.FirstOrDefault(n => n.NodeId == upstreamNodeId);
            if (upRun is not null && !string.IsNullOrWhiteSpace(upRun.LeaseId) && !string.IsNullOrWhiteSpace(upRun.WorkingDirectoryPath))
            {
                upstreamLease = new WorkspaceIsolationLease
                {
                    LeaseId = upRun.LeaseId,
                    RunId = run.RunId,
                    NodeId = upRun.NodeId,
                    Attempt = upRun.Attempt,
                    EffectiveMode = upRun.EffectiveIsolationMode ?? WorkspaceIsolationMode.DirectoryWeakIsolation,
                    WorkingDirectoryPath = upRun.WorkingDirectoryPath,
                    GitBranchName = upRun.GitBranchName,
                    BaseCommitSha = upRun.BaseCommitSha,
                    HeadCommitSha = upRun.HeadCommitSha
                };
            }
        }

        // Managed lease storage must never follow a project or explicit repository override.
        var dataWorkspaceRoot = _dataPaths?.WorkspaceRoot(run.WorkspaceId)
            ?? _workspaceRootResolver?.Invoke(run.WorkspaceId)
            ?? Path.Combine(Path.GetTempPath(), "pudding-workspaces", run.WorkspaceId);
        var storageRoot = Path.Combine(dataWorkspaceRoot, ".pudding-pipelines");
        var repository = TryResolveExplicitRepositoryRoot(run, def);
        if (run.GraphId == SingleGraph && repository == null) throw new GateIssue("workflow_repository_missing");
        var effectiveRepoRoot = repository ?? _projectRoots?.ResolveProjectRoot(run.WorkspaceId) ?? dataWorkspaceRoot;

        return await _isolation.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = effectiveRepoRoot,
            PipelineStorageRoot = storageRoot,
            RunId = run.RunId,
            NodeId = nodeSpec.NodeId,
            Attempt = nodeRun.Attempt,
            Policy = policy,
            UpstreamLease = upstreamLease,
            UpstreamConsumerCount = upstreamConsumerCount
        }, ct);
    }

    private async Task TryReleaseNodeLeaseAsync(TaskPipelineNodeRunRecord node, bool removeBranch, CancellationToken ct, bool requireRelease = false)
    {
        if (string.IsNullOrWhiteSpace(node.LeaseId) || string.IsNullOrWhiteSpace(node.WorkingDirectoryPath))
            return;

        try
        {
            await _isolation.ReleaseAsync(new WorkspaceIsolationLease
            {
                LeaseId = node.LeaseId,
                RunId = node.RunId,
                NodeId = node.NodeId,
                Attempt = node.Attempt,
                EffectiveMode = node.EffectiveIsolationMode ?? WorkspaceIsolationMode.DirectoryWeakIsolation,
                WorkingDirectoryPath = node.WorkingDirectoryPath,
                GitRepositoryRoot = node.GitRepositoryRoot,
                SharedFromLeaseId = node.SharedFromLeaseId,
                GitBranchName = node.GitBranchName,
                BaseCommitSha = node.BaseCommitSha,
                HeadCommitSha = node.HeadCommitSha
            }, removeBranch, ct);
            if (requireRelease && string.IsNullOrEmpty(node.SharedFromLeaseId) && Directory.Exists(node.WorkingDirectoryPath))
                throw new IOException("隔离目录仍被占用。");
        }
        catch (Exception ex)
        {
            if (requireRelease) throw new InvalidOperationException("工作树释放失败，请重试停止执行。", ex);
            _logger.LogDebug(ex, "[TaskPipeline] Failed to release lease {LeaseId}", node.LeaseId);
        }
    }

    private async Task<PipelineNodeAgentTurnResult> ExecuteBuiltinToolNodeAsync(
        TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord nodeRun,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        IReadOnlyList<TaskPipelineHandoffRecord> upstreamHandoffs,
        CancellationToken ct)
    {
        if (string.Equals(nodeSpec.ComponentType, "builtin.task.intake", StringComparison.OrdinalIgnoreCase))
        {
            var (payload, summaryText) = BuildIntakeDocument(run, nodeRun);
            var intakePath = Path.Combine(lease.WorkingDirectoryPath, "intake.json");
            await File.WriteAllTextAsync(intakePath, payload, Encoding.UTF8, ct);
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = true,
                Reply = summaryText
            };
        }

        if (string.Equals(nodeSpec.ComponentType, "builtin.git.commit", StringComparison.OrdinalIgnoreCase))
        {
            var snap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: true,
                commitMessage: $"feat(pipeline): finalize run {run.RunId}", ct);
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = true,
                Reply = $"提交节点完成：分支 `{snap.GitBranchName ?? "dir"}`，提交 `{snap.HeadCommitSha ?? "n/a"}`，变更文件 {snap.ChangedFiles.Count} 个。"
            };
        }

        return new PipelineNodeAgentTurnResult
        {
            Succeeded = true,
            Reply = $"工具节点 `{nodeSpec.ComponentType}` 已完成执行（上游交接 {upstreamHandoffs.Count} 份）。"
        };
    }

    private async Task<bool> UpdateNodeRunningStateAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord candidate, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var tx = transaction.GetDbTransaction();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var runId = run.RunId;
        var nodeId = candidate.NodeId;
        var changed = await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $st,
                lease_id = $lid,
                effective_isolation_mode = $mode,
                working_directory_path = $dir,
                git_repository_root = $groot,
                git_branch_name = $branch,
                base_commit_sha = $baseSha,
                head_commit_sha = $headSha,
                shared_from_lease_id = $shared,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid AND attempt = $attempt AND status = $expected;
            """, ct,
            ("$st", (int)PipelineNodeLifecycleStatus.Running), ("$attempt", candidate.Attempt), ("$expected", (int)PipelineNodeLifecycleStatus.Claimed),
            ("$lid", lease.LeaseId),
            ("$mode", (int)lease.EffectiveMode),
            ("$dir", lease.WorkingDirectoryPath),
            ("$groot", lease.GitRepositoryRoot),
            ("$branch", lease.GitBranchName),
            ("$baseSha", lease.BaseCommitSha),
            ("$headSha", lease.HeadCommitSha),
            ("$shared", lease.SharedFromLeaseId),
            ("$uat", nowMs),
            ("$rid", runId),
            ("$nid", nodeId));

        if (changed == 0) return false;
        await ExecAsync(conn, tx, """
            INSERT OR IGNORE INTO pipeline_node_attempts(run_id,node_id,attempt,started_at)
            VALUES($rid,$nid,$attempt,$now)
            """, ct, ("$rid", runId), ("$nid", nodeId), ("$attempt", candidate.Attempt), ("$now", nowMs));
        if (run.GraphId == SingleGraph && run.RevisionId == RelayRevision)
        {
            await RegisterRelayAsync(db, run, candidate, lease, ct);
            await AppendEventInternalAsync(conn, tx, runId, "pipeline.node.queued", nodeId, "system",
                $"节点「{nodeId}」已登记，等待执行", nowMs, ct);
        }
        else
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeStarted, nodeId, "system",
                $"节点「{nodeId}」开始执行（隔离模式：{lease.EffectiveMode}）", nowMs, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task RecordNodeTurnMessageAsync(
        string runId,
        string nodeId,
        string content,
        string? reasoning,
        string? toolCallsJson,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await AppendMessageInternalAsync(conn, tx, runId, nodeId, "assistant", $"subagent:{nodeId}",
            content, reasoning, toolCallsJson, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
        await tx.CommitAsync(ct);
    }
}
