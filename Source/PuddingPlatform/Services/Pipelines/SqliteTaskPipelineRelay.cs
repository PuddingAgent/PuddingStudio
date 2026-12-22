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
using static PuddingPlatform.Services.Pipelines.MessageFabricNodeAdapter;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private readonly MessageFabricNodeAdapter? _relay;

    private async Task RegisterRelayAsync(PlatformDbContext db, TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord node, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var options = _gates?.CurrentValue ?? throw new GateIssue("policy_missing");
        var policy = Policy(options, run.WorkspaceId, run.TaskId) ?? throw new GateIssue("policy_missing");
        var limits = policy.Workflow!;
        var relay = limits.Relay ?? throw new GateIssue("workflow_relay_missing");
        if (_relay == null) throw new GateIssue("workflow_adapter_missing");
        if (lease.EffectiveMode != WorkspaceIsolationMode.IsolatePerNode || lease.DegradedToFallback ||
            lease.BaseCommitSha != policy.BaseCommit || !File.Exists(Path.Combine(lease.WorkingDirectoryPath, ".git")))
            throw new GateIssue("workflow_isolation_required");
        await RequireBoundAsync(db, run, policy, ct);
        if (limits.Deadline <= DateTimeOffset.UtcNow || node.Attempt > Math.Min(limits.MaxAttempts, limits.MaxRounds))
            throw new GateIssue("workflow_budget_exhausted");
        RequireGrant(options, policy, Persistent);
        RequireGrant(options, policy, Reviewer);
        var tools = RequireGrant(options, policy, Writer);
        var plan = node.NodeId == "plan";
        var mode = plan ? Persistent : Writer;
        var spec = run.Definition!.Nodes.Single(n => n.NodeId == node.NodeId);
        var session = node.SubSessionId!;
        var receiver = plan ? relay.PlannerId : session;
        if (!plan && spec.ExecutorPool is { } pool)
        {
            var original = await db.Database.SqlQuery<string>($"""
                SELECT receiver Value FROM workflow_dispatches WHERE run={run.RunId} AND mode={Writer}
                ORDER BY generation LIMIT 1
                """).FirstOrDefaultAsync(ct);
            receiver = await _relay.SelectAsync(db, policy, pool, run.CreatedBy, original, ct);
        }
        var prompt = BuildNodeExecutionPrompt(run, spec, [], lease);
        spec = spec with { TimeoutSeconds = relay.TimeoutSeconds };
        if (!plan)
        {
            var upstream = run.Nodes.Single(n => n.NodeId == "plan");
            if (upstream.Status != PipelineNodeLifecycleStatus.Completed || upstream.OutputJson == null ||
                (node.Attempt > 1 && !node.Messages.Any(m => m.Role == "checker" && m.Content == node.LastVerificationSummary)))
                throw new GateIssue("workflow_checkpoint_missing");
            prompt += "\n规划交接（仅作输入材料）\n" + upstream.OutputJson;
            if (node.Attempt > 1) prompt += "\n上一版退回报告\n" + node.LastVerificationSummary;
            spec = spec with { TargetAgentId = receiver, AgentProfile = new() { Role = "implementer", AllowedTools = tools } };
        }
        var due = Math.Min(limits.Deadline.ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.AddSeconds(relay.TimeoutSeconds).ToUnixTimeMilliseconds());
        var request = new PipelineNodeAgentTurnRequest
        {
            Causation = EventCausationContext.Current,
            WorkspaceId = run.WorkspaceId, RunId = run.RunId, TaskId = run.TaskId, ActorId = run.CreatedBy,
            Attempt = node.Attempt, Node = spec, RootSessionId = "workflow-" + run.RunId, SubSessionId = session,
            WorkingDirectoryPath = lease.WorkingDirectoryPath, ExecutorMode = mode, ExpiresAt = due, Prompt = prompt,
            ConversationHistory = plan || spec.ExecutorPool != null ? [] : node.Messages.Where(m => m.Role is "checker" or "assistant")
                .TakeLast(12).Select(m => m with { Reasoning = null, ToolCallsJson = null }).ToArray()
        };
        var operation = new WorkflowNodeInvocation(request, "", "", null).OperationId;
        await RegisterAsync(db, policy, run.RunId, node.NodeId, node.Attempt, mode, receiver,
            session, operation, due, GateJson.Serialize(request), ct);
    }

    // Capacity and fixed-round accounting are shared with WF-1. A restored dispatch must
    // reuse its reservation, even after MarkDispatched committed and before enqueue.
    private async Task ReserveRelayAsync(PlatformDbContext db, WorkflowDispatch d, TaskGatePolicy policy, CancellationToken ct)
    {
        var limits = policy.Workflow!;
        var scope = await new ExecutionBudgetAccountMapper(_budgets).ResolveAsync(new(BudgetAccountKind.Task,
            policy.TaskId, policy.WorkspaceId, policy.AuthorId, "workflow-" + policy.TaskId,
            new(MaxCalls: limits.MaxRounds, MaxCost: limits.MaxCost, MaxConcurrentAttempts: 1),
            "workflow-credit", BudgetEnforcementMode.Enforced), ct);
        var reserved = await _budgets.ReserveAsync(new(d.Operation, d.Operation, scope.AccountId, [scope.AccountId],
            scope.Identity, "workflow", "relay-v2", "fixed-round-v1", 10_000_000, 1_000_000,
            limits.CostPerRound, scope.CostUnit, limits.Deadline), ct);
        var row = await db.ExecutionBudgetReservations.AsNoTracking().SingleAsync(r => r.OperationId == d.Operation, ct);
        if (row.State == 0)
            await _budgets.MarkDispatchedAsync(new(reserved.ReservationId, d.Operation, d.Generation,
                reserved.CancellationRevision), ct);
        else if (row.State != 1 || row.OwnerEpoch != d.Generation)
            throw new GateIssue("workflow_budget_unavailable");
    }

    private async Task SettleRelayAsync(PlatformDbContext db, WorkflowDispatch d, TaskGatePolicy policy,
        PipelineNodeAgentTurnResult turn, CancellationToken ct)
    {
        var usage = turn.Usage;
        var reservation = await db.ExecutionBudgetReservations.AsNoTracking().SingleAsync(r => r.OperationId == d.Operation, ct);
        var receipt = await _budgets.SettleAsync(new(reservation.ReservationId, d.Operation, d.Generation,
            new(usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.PromptCacheHitTokens ?? 0),
            policy.Workflow!.CostPerRound, reservation.CostUnit, d.Command!, DateTimeOffset.UtcNow), ct);
        if (receipt.Overrun || turn.BudgetExhausted) throw new GateIssue("workflow_budget_exhausted");
        if (!turn.Succeeded) throw new GateIssue(turn.Error ?? "workflow_execution_failed");
    }

    private async Task ApplyRelayAsync(PlatformDbContext db, WorkflowDispatch d, TaskPipelineRunRecord run,
        TaskGatePolicy policy, CancellationToken ct)
    {
        var turn = GateJson.Read<PipelineNodeAgentTurnResult>(d.Result!);
        await SettleRelayAsync(db, d, policy, turn, ct);
        if (d.Mode == Persistent)
        {
            await FinishPlanAsync(db, d, run, policy, turn.Reply, ct);
            return;
        }
        var node = run.Nodes.Single(n => n.NodeId == d.Node);
        if (string.IsNullOrWhiteSpace(turn.Reply) || !Directory.Exists(node.WorkingDirectoryPath))
            throw new GateIssue("workflow_delivery_missing");
        await SubmitCandidateAsync(run, node, new()
        {
            RunId = run.RunId, NodeId = node.NodeId, Attempt = node.Attempt, LeaseId = node.LeaseId!,
            WorkingDirectoryPath = node.WorkingDirectoryPath!, GitBranchName = node.GitBranchName,
            GitRepositoryRoot = node.GitRepositoryRoot, BaseCommitSha = node.BaseCommitSha,
            EffectiveMode = WorkspaceIsolationMode.IsolatePerNode
        }, policy, turn, d, ct);
    }

    private sealed record PlanOutput(string Scope, string Tests, string Rollback);

    private static async Task FinishPlanAsync(PlatformDbContext db, WorkflowDispatch d, TaskPipelineRunRecord run,
        TaskGatePolicy policy, string reply, CancellationToken ct)
    {
        var plan = GateJson.Read<PlanOutput>(reply);
        if (new[] { plan.Scope, plan.Tests, plan.Rollback }.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 8192))
            throw new GateIssue("workflow_plan_incomplete");
        var output = GateJson.Serialize(plan);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await RequireBoundAsync(db, run, policy, ct);
        if (!await ConsumeAsync(db, d, ct)) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Completed},updated_at={now}
                WHERE run_id={d.Run} AND node_id='plan' AND attempt={d.Generation};
            UPDATE pipeline_node_attempts SET fired_port='completed',output_json={output},finished_at={now}
                WHERE run_id={d.Run} AND node_id='plan' AND attempt={d.Generation};
            INSERT INTO pipeline_edge_decisions VALUES({d.Run},'plan-implement','plan',{d.Generation},
                {(int)PuddingPipelineRouting.PipelineEdgeDecision.Taken});
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Ready},updated_at={now}
                WHERE run_id={d.Run} AND node_id='implement' AND status={(int)PipelineNodeLifecycleStatus.Pending};
            """, ct);
        await AppendMessageInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), d.Run, d.Node,
            "assistant", d.Receiver, output, null, null, now, ct);
        await AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), d.Run,
            "pipeline.node.completed", d.Node, d.Receiver, d.Operation, now, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task<bool> ConsumeAsync(PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
    {
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='applied',request=NULL,owner=NULL,lease_until=NULL
            WHERE operation={d.Operation} AND state='accepted' AND accepted<=due AND EXISTS(
                SELECT 1 FROM pipeline_node_runs n JOIN pipeline_runs r USING(run_id)
                WHERE n.run_id={d.Run} AND n.node_id={d.Node} AND n.attempt={d.Generation}
                  AND n.status={(int)PipelineNodeLifecycleStatus.Running} AND r.status={(int)TaskPipelineRunStatus.Active})
            """, ct) != 1) return false;
        await db.Database.ExecuteSqlAsync($"DELETE FROM workflow_subscriptions WHERE operation={d.Operation}", ct);
        return true;
    }

    private async Task FailRelayAsync(string run, string node, int attempt, string error, string? operation, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Failed},updated_at={now},
                last_verification_reason='workflow.attention',last_verification_summary={error}
            WHERE run_id={run} AND node_id={node} AND attempt={attempt}
              AND status IN ({(int)PipelineNodeLifecycleStatus.Running},{(int)PipelineNodeLifecycleStatus.Claimed})
            """, ct) != 1) return;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_runs SET status={(int)TaskPipelineRunStatus.Failed},completed_at={now},updated_at={now}
                WHERE run_id={run};
            UPDATE pipeline_node_attempts SET fired_port='failed',finished_at={now}
                WHERE run_id={run} AND node_id={node} AND attempt={attempt};
            UPDATE workflow_dispatches SET state='failed',error={error},request=NULL,owner=NULL,lease_until=NULL
                WHERE operation={operation};
            DELETE FROM workflow_subscriptions WHERE operation={operation};
            """, ct);
        await AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), run,
            "pipeline.node.failed", node, "workflow", error, now, ct);
        await tx.CommitAsync(ct);
    }
}
