using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingExecutionResources.Contracts;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private readonly ExecutionBudgetStore _budgets;

    private static async Task RequireBoundAsync(PlatformDbContext db, TaskPipelineRunRecord run,
        TaskGatePolicy policy, CancellationToken ct)
    {
        if (!await db.Database.SqlQuery<int>($"""
            SELECT 1 AS Value FROM task_workflow_links l
            JOIN task_workflow_plans p USING(workspace_id,task_id,delivery_revision)
            JOIN workspace_tasks t USING(workspace_id,task_id,delivery_revision)
            WHERE l.run_id={run.RunId} AND l.workspace_id={run.WorkspaceId} AND l.task_id={run.TaskId}
              AND l.required=1 AND l.revision_id={run.RevisionId} AND p.policy_hash={policy.Hash}
              AND t.current_gate_run_id IS NULL AND t.active_assignment_id IS NULL
              AND t.status IN ({(int)WorkspaceTaskStatus.Ready},{(int)WorkspaceTaskStatus.NeedsReview})
            """).AnyAsync(ct)) throw new GateIssue("workflow_binding_changed");
        await CheckTaskDependenciesAsync(db, run.WorkspaceId, run.TaskId, ct);
    }

    // The pilot has one billable implementation round per attempt. HG-3 technical retries
    // reuse the immutable candidate and never dispatch another implementation round.
    private async Task<PipelineNodeAgentTurnResult> RunBudgetedAsync(TaskGatePolicy policy,
        PipelineNodeAgentTurnRequest request, CancellationToken ct)
    {
        var limits = policy.Workflow!;
        var remaining = limits.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || request.Attempt > limits.MaxAttempts || request.Attempt > limits.MaxRounds)
            throw new GateIssue("workflow_budget_exhausted");
        var scope = await new ExecutionBudgetAccountMapper(_budgets).ResolveAsync(new(BudgetAccountKind.Task,
            policy.TaskId, policy.WorkspaceId, policy.AuthorId, "workflow-" + policy.TaskId,
            new(MaxCalls: Math.Min(limits.MaxRounds, limits.MaxAttempts), MaxCost: limits.MaxCost, MaxConcurrentAttempts: 1),
            "workflow-credit", BudgetEnforcementMode.Enforced), ct);
        var operation = $"workflow:{request.RunId}:{request.Node.NodeId}:{request.Attempt}";
        var reserved = await _budgets.ReserveAsync(new(operation, operation, scope.AccountId, [scope.AccountId],
            scope.Identity, "workflow", "single-v1", "fixed-round-v1", 10_000_000, 1_000_000,
            limits.CostPerRound, scope.CostUnit, limits.Deadline), ct);
        var permit = await _budgets.MarkDispatchedAsync(new(reserved.ReservationId, operation, request.Attempt,
            reserved.CancellationRevision), ct);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(remaining);
        PipelineNodeAgentTurnResult turn;
        try
        {
            turn = await _agentRunner.RunNodeTurnAsync(request, lifetime.Token);
        }
        catch
        {
            await _budgets.MarkUnknownAsync(new(permit.ReservationId, operation, permit.OwnerEpoch,
                "workflow_interrupted"), CancellationToken.None);
            throw;
        }
        var usage = turn.Usage;
        var receipt = await _budgets.SettleAsync(new(permit.ReservationId, operation, permit.OwnerEpoch,
            new(usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.PromptCacheHitTokens ?? 0),
            limits.CostPerRound, scope.CostUnit, turn.SubAgentRunId ?? operation, DateTimeOffset.UtcNow), CancellationToken.None);
        if (receipt.Overrun || turn.BudgetExhausted || limits.Deadline <= DateTimeOffset.UtcNow)
            throw new GateIssue("workflow_budget_exhausted");
        return turn;
    }

    private async Task<bool> ExecuteSingleAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node,
        WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var policy = Policy(_gates?.CurrentValue, run.WorkspaceId, run.TaskId) ?? throw new GateIssue("policy_missing");
        if (lease.EffectiveMode != WorkspaceIsolationMode.IsolatePerNode || lease.DegradedToFallback ||
            lease.BaseCommitSha != policy.BaseCommit || !File.Exists(Path.Combine(lease.WorkingDirectoryPath, ".git")))
            throw new GateIssue("workflow_isolation_required");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await RequireBoundAsync(db, run, policy, ct);
        var spec = run.Definition!.Nodes.Single();
        _executing[(run.RunId, node.NodeId, node.Attempt)] = false;
        var turn = await RunBudgetedAsync(policy, new()
        {
            WorkspaceId = run.WorkspaceId, RunId = run.RunId, TaskId = run.TaskId, ActorId = run.CreatedBy,
            Attempt = node.Attempt, Node = spec, RootSessionId = run.RootSessionId, SubSessionId = node.SubSessionId!,
            LoopIndex = 1, WorkingDirectoryPath = lease.WorkingDirectoryPath, ConversationHistory = node.Messages,
            GraphDefaultRouteKey = run.Definition.DefaultNodeRouteKey, Prompt = PipelineNodePrompt.BuildNodeExecutionPrompt(run, spec, [], lease)
        }, ct);
        _executing[(run.RunId, node.NodeId, node.Attempt)] = true;
        if (!turn.Succeeded) throw new GateIssue(turn.Error ?? "workflow_execution_failed");
        return await SubmitCandidateAsync(run, node, lease, policy, turn, null, ct);
    }

    private async Task<bool> SubmitCandidateAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node,
        WorkspaceIsolationLease lease, TaskGatePolicy policy, PipelineNodeAgentTurnResult turn,
        WorkflowDispatch? dispatch, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var snapshot = await _isolation.CaptureSnapshotAsync(lease, true, $"workflow: {run.RunId} #{node.Attempt}", ct);
        var head = await new TaskGateGit(policy, lease.WorkingDirectoryPath).HeadAsync(ct);
        if (head != snapshot.HeadCommitSha) throw new GateIssue("delivery_changed");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await RequireBoundAsync(db, run, policy, ct);
        if (dispatch != null && !await ConsumeAsync(db, dispatch, ct)) return false;
        var task = await db.WorkspaceTasks.SingleAsync(t => t.WorkspaceId == run.WorkspaceId && t.TaskId == run.TaskId, ct);
        var requirements = TaskGateStore.Requirements(task);
        using var cause = EventCausationContext.Push(run.CorrelationId ?? run.RunId,
            run.TriggerEventId ?? run.RunId, run.TriggerDepth, run.GraphId);
        var gate = await TaskGateStore.QueueAsync(db, task, policy.AuthorId, "workflow",
            new { run.RunId, node.NodeId, node.Attempt, head, requirements, policyHash = policy.Hash },
            requirements.Select((_, i) => $"criterion-{i + 1}").ToArray(), ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Verifying},head_commit_sha={head},
                verification_loop_count={node.Attempt},last_verification_reason='workflow.verifying',
                last_verification_summary={gate.GateRunId},updated_at={now}
            WHERE run_id={run.RunId} AND node_id={node.NodeId} AND attempt={node.Attempt}
              AND status={(int)PipelineNodeLifecycleStatus.Running} AND lease_id={lease.LeaseId}
            """, ct) != 1) return false;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO pipeline_verification_waits(wait_id,run_id,node_id,attempt,commit_sha,worktree)
            VALUES({gate.GateRunId},{run.RunId},{node.NodeId},{node.Attempt},{head},{lease.WorkingDirectoryPath});
            UPDATE gate_runs SET deadline_utc={policy.Workflow!.Deadline} WHERE gate_run_id={gate.GateRunId};
            UPDATE pipeline_node_attempts SET sub_agent_run_id={turn.SubAgentRunId},actual_sub_session_id={turn.ActualSubSessionId}
              WHERE run_id={run.RunId} AND node_id={node.NodeId} AND attempt={node.Attempt}
            """, ct);
        await AppendMessageInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), run.RunId, node.NodeId,
            "assistant", policy.Workflow?.Relay?.ExecutorPool != null ? dispatch!.Receiver : policy.AuthorId,
            turn.Reply, turn.Reasoning, turn.ToolCallsJson, now, ct);
        await AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), run.RunId,
            "pipeline.node.verifying", node.NodeId, "task-gate", gate.GateRunId, now, ct);
        if (dispatch != null)
            await MessageFabricNodeAdapter.RegisterAsync(db, policy, run.RunId, node.NodeId, node.Attempt,
                MessageFabricNodeAdapter.Reviewer, policy.ReviewerAgentId, "review-" + gate.GateRunId,
                gate.GateRunId, policy.Workflow!.Deadline.ToUnixTimeMilliseconds(), null, ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
