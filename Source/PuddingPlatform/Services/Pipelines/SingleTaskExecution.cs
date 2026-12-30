using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingExecutionResources.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class SingleTaskExecution(TaskPipelineContext pipeline)
{
    internal static async Task RequireBoundAsync(PlatformDbContext db, TaskPipelineRunRecord run,
        TaskGatePolicy policy, CancellationToken ct)
    {
        if (!await WorkflowPlanStore.BoundRun(db, run, policy.Hash).AnyAsync(ct)) throw new GateIssue("workflow_binding_changed");
        await PipelineLifecycle.CheckTaskDependenciesAsync(db, run.WorkspaceId, run.TaskId, ct);
    }

    // The pilot has one billable implementation round per attempt. HG-3 technical retries
    // reuse the immutable candidate and never dispatch another implementation round.
    internal async Task<PipelineNodeAgentTurnResult> RunBudgetedAsync(TaskGatePolicy policy,
        PipelineNodeAgentTurnRequest request, CancellationToken ct)
    {
        var limits = policy.Workflow!;
        var remaining = limits.Deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || request.Attempt > limits.MaxAttempts || request.Attempt > limits.MaxRounds)
            throw new GateIssue("workflow_budget_exhausted");
        var scope = await new ExecutionBudgetAccountMapper(pipeline.Budgets).ResolveAsync(new(BudgetAccountKind.Task,
            policy.TaskId, policy.WorkspaceId, policy.AuthorId, "workflow-" + policy.TaskId,
            new(MaxCalls: Math.Min(limits.MaxRounds, limits.MaxAttempts), MaxCost: limits.MaxCost, MaxConcurrentAttempts: 1),
            "workflow-credit", BudgetEnforcementMode.Enforced), ct);
        var operation = $"workflow:{request.RunId}:{request.Node.NodeId}:{request.Attempt}";
        var reserved = await pipeline.Budgets.ReserveAsync(new(operation, operation, scope.AccountId, [scope.AccountId],
            scope.Identity, "workflow", "single-v1", "fixed-round-v1", 10_000_000, 1_000_000,
            limits.CostPerRound, scope.CostUnit, limits.Deadline), ct);
        var permit = await pipeline.Budgets.MarkDispatchedAsync(new(reserved.ReservationId, operation, request.Attempt,
            reserved.CancellationRevision), ct);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(remaining);
        PipelineNodeAgentTurnResult turn;
        try
        {
            turn = await pipeline.AgentRunner.RunNodeTurnAsync(request, lifetime.Token);
        }
        catch
        {
            await pipeline.Budgets.MarkUnknownAsync(new(permit.ReservationId, operation, permit.OwnerEpoch,
                "workflow_interrupted"), CancellationToken.None);
            throw;
        }
        var usage = turn.Usage;
        var receipt = await pipeline.Budgets.SettleAsync(new(permit.ReservationId, operation, permit.OwnerEpoch,
            new(usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.PromptCacheHitTokens ?? 0),
            limits.CostPerRound, scope.CostUnit, turn.SubAgentRunId ?? operation, DateTimeOffset.UtcNow), CancellationToken.None);
        if (receipt.Overrun || turn.BudgetExhausted || limits.Deadline <= DateTimeOffset.UtcNow)
            throw new GateIssue("workflow_budget_exhausted");
        return turn;
    }

    internal async Task<bool> ExecuteSingleAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node,
        WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var policy = PipelineStartup.Policy(pipeline.Gates?.CurrentValue, run.WorkspaceId, run.TaskId) ?? throw new GateIssue("policy_missing");
        if (lease.EffectiveMode != WorkspaceIsolationMode.IsolatePerNode || lease.DegradedToFallback ||
            lease.BaseCommitSha != policy.BaseCommit || !File.Exists(Path.Combine(lease.WorkingDirectoryPath, ".git")))
            throw new GateIssue("workflow_isolation_required");
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        await RequireBoundAsync(db, run, policy, ct);
        var spec = run.Definition!.Nodes.Single();
        pipeline.Executing[(run.RunId, node.NodeId, node.Attempt)] = false;
        var turn = await RunBudgetedAsync(policy, new()
        {
            WorkspaceId = run.WorkspaceId, RunId = run.RunId, TaskId = run.TaskId, ActorId = run.CreatedBy,
            Attempt = node.Attempt, Node = spec, RootSessionId = run.RootSessionId, SubSessionId = node.SubSessionId!,
            LoopIndex = 1, WorkingDirectoryPath = lease.WorkingDirectoryPath, ConversationHistory = node.Messages,
            GraphDefaultRouteKey = run.Definition.DefaultNodeRouteKey, Prompt = PipelineNodePrompt.BuildNodeExecutionPrompt(run, spec, [], lease)
        }, ct);
        pipeline.Executing[(run.RunId, node.NodeId, node.Attempt)] = true;
        if (!turn.Succeeded) throw new GateIssue(turn.Error ?? "workflow_execution_failed");
        return await SubmitCandidateAsync(run, node, lease, policy, turn, null, ct);
    }

    internal async Task<bool> SubmitCandidateAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord node,
        WorkspaceIsolationLease lease, TaskGatePolicy policy, PipelineNodeAgentTurnResult turn,
        WorkflowDispatch? dispatch, CancellationToken ct)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var snapshot = await pipeline.Isolation.CaptureSnapshotAsync(lease, true, $"workflow: {run.RunId} #{node.Attempt}", ct);
        var head = await new TaskGateGit(policy, lease.WorkingDirectoryPath).HeadAsync(ct);
        if (head != snapshot.HeadCommitSha) throw new GateIssue("delivery_changed");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await RequireBoundAsync(db, run, policy, ct);
        if (dispatch != null && !await PipelineRelay.ConsumeAsync(db, dispatch, ct)) return false;
        var task = await WorkflowContextStore.ReadTaskAsync(db, run.WorkspaceId, run.TaskId, ct);
        var requirements = TaskGateStore.Requirements(task);
        using var cause = EventCausationContext.Push(run.CorrelationId ?? run.RunId,
            run.TriggerEventId ?? run.RunId, run.TriggerDepth, run.GraphId);
        var gate = await TaskGateStore.QueueAsync(db, task, policy.AuthorId, "workflow",
            new { run.RunId, node.NodeId, node.Attempt, head, requirements, policyHash = policy.Hash },
            requirements.Select((_, i) => $"criterion-{i + 1}").ToArray(), ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await WorkflowPlanStore.SubmitNodeAsync(db, head, node, now, run, lease, gate.GateRunId, ct) != 1) return false;
        await WorkflowPlanStore.InsertWaitAsync(
            db, run, node, head, lease, turn, gate.GateRunId, policy.Workflow!.Deadline, ct);
        await TaskPipelineStore.AppendMessageInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), run.RunId, node.NodeId,
            "assistant", policy.Workflow?.Relay?.ExecutorPool != null ? dispatch!.Receiver : policy.AuthorId,
            turn.Reply, turn.Reasoning, turn.ToolCallsJson, now, ct);
        await TaskPipelineStore.AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), run.RunId,
            "pipeline.node.verifying", node.NodeId, "task-gate", gate.GateRunId, now, ct);
        if (dispatch != null)
            await MessageFabricNodeAdapter.RegisterAsync(db, policy, run.RunId, node.NodeId, node.Attempt,
                MessageFabricNodeAdapter.Reviewer, policy.ReviewerAgentId, "review-" + gate.GateRunId,
                gate.GateRunId, policy.Workflow!.Deadline.ToUnixTimeMilliseconds(), null, ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
