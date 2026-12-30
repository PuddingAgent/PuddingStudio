using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingExecutionResources.Contracts;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;
using static PuddingPlatform.Services.Pipelines.MessageFabricNodeAdapter;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineRelay(TaskPipelineContext pipeline)
{
    internal async Task RegisterRelayAsync(PlatformDbContext db, TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord node, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var options = pipeline.Gates?.CurrentValue ?? throw new GateIssue("policy_missing");
        var policy = PipelineStartup.Policy(options, run.WorkspaceId, run.TaskId) ?? throw new GateIssue("policy_missing");
        var limits = policy.Workflow!;
        var relay = limits.Relay ?? throw new GateIssue("workflow_relay_missing");
        if (pipeline.RelayAdapter == null) throw new GateIssue("workflow_adapter_missing");
        if (lease.EffectiveMode != WorkspaceIsolationMode.IsolatePerNode || lease.DegradedToFallback ||
            lease.BaseCommitSha != policy.BaseCommit || !File.Exists(Path.Combine(lease.WorkingDirectoryPath, ".git")))
            throw new GateIssue("workflow_isolation_required");
        await SingleTaskExecution.RequireBoundAsync(db, run, policy, ct);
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
            var original = await WorkflowReceiptStore.OriginalWriter(db, run, Writer).FirstOrDefaultAsync(ct);
            receiver = await pipeline.RelayAdapter.SelectAsync(db, policy, pool, run.CreatedBy, original, ct);
        }
        var prompt = PipelineNodePrompt.BuildNodeExecutionPrompt(run, spec, [], lease);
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
    internal async Task ReserveRelayAsync(PlatformDbContext db, WorkflowDispatch d, TaskGatePolicy policy, CancellationToken ct)
    {
        var limits = policy.Workflow!;
        var scope = await new ExecutionBudgetAccountMapper(pipeline.Budgets).ResolveAsync(new(BudgetAccountKind.Task,
            policy.TaskId, policy.WorkspaceId, policy.AuthorId, "workflow-" + policy.TaskId,
            new(MaxCalls: limits.MaxRounds, MaxCost: limits.MaxCost, MaxConcurrentAttempts: 1),
            "workflow-credit", BudgetEnforcementMode.Enforced), ct);
        var reserved = await pipeline.Budgets.ReserveAsync(new(d.Operation, d.Operation, scope.AccountId, [scope.AccountId],
            scope.Identity, "workflow", "relay-v2", "fixed-round-v1", 10_000_000, 1_000_000,
            limits.CostPerRound, scope.CostUnit, limits.Deadline), ct);
        var row = await WorkflowContextStore.ReadReservationAsync(db, d, ct);
        if (row.State == 0)
            await pipeline.Budgets.MarkDispatchedAsync(new(reserved.ReservationId, d.Operation, d.Generation,
                reserved.CancellationRevision), ct);
        else if (row.State != 1 || row.OwnerEpoch != d.Generation)
            throw new GateIssue("workflow_budget_unavailable");
    }

    internal async Task SettleRelayAsync(PlatformDbContext db, WorkflowDispatch d, TaskGatePolicy policy,
        PipelineNodeAgentTurnResult turn, CancellationToken ct)
    {
        var usage = turn.Usage;
        var reservation = await WorkflowContextStore.ReadReservationAsync(db, d, ct);
        var receipt = await pipeline.Budgets.SettleAsync(new(reservation.ReservationId, d.Operation, d.Generation,
            new(usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.PromptCacheHitTokens ?? 0),
            policy.Workflow!.CostPerRound, reservation.CostUnit, d.Command!, DateTimeOffset.UtcNow), ct);
        if (receipt.Overrun || turn.BudgetExhausted) throw new GateIssue("workflow_budget_exhausted");
        if (!turn.Succeeded) throw new GateIssue(turn.Error ?? "workflow_execution_failed");
    }

    internal async Task ApplyRelayAsync(PlatformDbContext db, WorkflowDispatch d, TaskPipelineRunRecord run,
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
        await pipeline.SingleTaskExecution.SubmitCandidateAsync(run, node, new()
        {
            RunId = run.RunId, NodeId = node.NodeId, Attempt = node.Attempt, LeaseId = node.LeaseId!,
            WorkingDirectoryPath = node.WorkingDirectoryPath!, GitBranchName = node.GitBranchName,
            GitRepositoryRoot = node.GitRepositoryRoot, BaseCommitSha = node.BaseCommitSha,
            EffectiveMode = WorkspaceIsolationMode.IsolatePerNode
        }, policy, turn, d, ct);
    }

    internal sealed record PlanOutput(string Scope, string Tests, string Rollback);

    internal static async Task FinishPlanAsync(PlatformDbContext db, WorkflowDispatch d, TaskPipelineRunRecord run,
        TaskGatePolicy policy, string reply, CancellationToken ct)
    {
        var plan = GateJson.Read<PlanOutput>(reply);
        if (new[] { plan.Scope, plan.Tests, plan.Rollback }.Any(v => string.IsNullOrWhiteSpace(v) || v.Length > 8192))
            throw new GateIssue("workflow_plan_incomplete");
        var output = GateJson.Serialize(plan);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await SingleTaskExecution.RequireBoundAsync(db, run, policy, ct);
        if (!await ConsumeAsync(db, d, ct)) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WorkflowReceiptStore.FinishPlanAsync(db, now, d, output, ct);
        await TaskPipelineStore.AppendMessageInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), d.Run, d.Node,
            "assistant", d.Receiver, output, null, null, now, ct);
        await TaskPipelineStore.AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), d.Run,
            "pipeline.node.completed", d.Node, d.Receiver, d.Operation, now, ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task<bool> ConsumeAsync(PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
    {
        if (await WorkflowReceiptStore.ConsumeDispatchAsync(db, d, ct) != 1) return false;
        await WorkflowReceiptStore.DeleteSubscriptionAsync(db, d, ct);
        return true;
    }

    internal async Task FailRelayAsync(string run, string node, int attempt, string error, string? operation, CancellationToken ct)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await WorkflowReceiptStore.FailAttemptAsync(db, now, error, run, node, attempt, ct) != 1) return;
        await WorkflowReceiptStore.FailRunAsync(db, now, run, node, attempt, error, operation, ct);
        await TaskPipelineStore.AppendEventInternalAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), run,
            "pipeline.node.failed", node, "workflow", error, now, ct);
        await tx.CommitAsync(ct);
    }
}
