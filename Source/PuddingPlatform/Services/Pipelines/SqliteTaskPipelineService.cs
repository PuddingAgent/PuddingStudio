using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;
using System.Data.Common;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>任务流水线服务入口。每个实例共享运行中的节点、取消句柄与执行依赖。</summary>
public sealed class SqliteTaskPipelineService : ITaskPipelineService
{
    private readonly TaskPipelineContext _pipeline;

    public SqliteTaskPipelineService(
        IDbContextFactory<PlatformDbContext> dbFactory,
        IWorkspaceIsolationManager isolation,
        ITaskPipelineNodeAgentRunner agentRunner,
        ILogger<SqliteTaskPipelineService> logger,
        PuddingDataPaths? dataPaths = null,
        Func<string, string>? workspaceRootResolver = null,
        IWorkspaceProjectRootResolver? projectRoots = null,
        IExecutionControlService? controls = null,
        Microsoft.Extensions.Options.IOptionsMonitor<TaskGateOptions>? gates = null,
        ExecutionBudgets.ExecutionBudgetStore? budgets = null,
        MessageFabricNodeAdapter? relay = null,
        EventDispatchOptions? eventDispatch = null,
        IConfiguration? configuration = null,
        IToolApprovalService? toolApproval = null)
        => _pipeline = new(dbFactory, isolation, agentRunner, logger, dataPaths, workspaceRootResolver, projectRoots, controls, gates, budgets, relay, eventDispatch, configuration, toolApproval);

    public Task<IReadOnlyList<TaskPipelineDefinitionRecord>> ListDefinitionsAsync(
        string workspaceId,
        CancellationToken ct = default)
        => _pipeline.Definitions.ListDefinitionsAsync(workspaceId, ct);

    public Task<TaskPipelineDefinitionRecord?> GetDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
        => _pipeline.DefinitionStore.GetDefinitionAsync(workspaceId, graphId, ct);

    public Task<TaskPipelineDefinitionRecord> SaveDefinitionFromDslAsync(
        SavePipelineDslRequest request,
        CancellationToken ct = default)
        => _pipeline.DefinitionStore.SaveDefinitionFromDslAsync(request, ct);

    public Task<bool> DeleteDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
        => _pipeline.DefinitionStore.DeleteDefinitionAsync(workspaceId, graphId, ct);

    public Task<TaskPipelineDefinitionRecord> SeedIssueToCommitTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
        => _pipeline.Definitions.SeedIssueToCommitTemplateAsync(workspaceId, actor, ct);

    public Task<TaskPipelineDefinitionRecord> SeedMainAgentDirectTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
        => _pipeline.Definitions.SeedMainAgentDirectTemplateAsync(workspaceId, actor, ct);

    internal const int WorkerLimit = PipelineDispatchStore.WorkerLimit;

    internal const int WorkspaceLimit = PipelineDispatchStore.WorkspaceLimit;

    internal int ExecutionLimit => _pipeline.ExecutionLimit;

    internal static Task<bool> FitsVerifierAsync(PlatformDbContext db, string workspace, int workers, CancellationToken ct)
        => PipelineDispatchStore.FitsVerifierAsync(db, workspace, workers, ct);

    internal static Task<List<string>> ListDispatchSlotsAsync(PlatformDbContext db, int limit, CancellationToken ct, int workers = WorkerLimit)
        => PipelineDispatchStore.ListDispatchSlotsAsync(db, limit, ct, workers);

    public Task<bool> ExecuteNextReadyNodeAsync(string runId, CancellationToken ct = default)
        => _pipeline.ExecutionCoordinator.ExecuteNextReadyNodeAsync(runId, ct);

    internal Task ConfirmAsync(TaskInboxReader inbox, string workspace, string run, string node, string actor,
        TaskInboxChoice choice, CancellationToken ct)
        => _pipeline.Inbox.ConfirmAsync(inbox, workspace, run, node, actor, choice, ct);

    public Task<TaskPipelineRunRecord> UpdateNodeApprovalGateAsync(
        string runId,
        string nodeId,
        PipelineApprovalGateMode mode,
        string actor = "user",
        CancellationToken ct = default)
        => _pipeline.Intervention.UpdateNodeApprovalGateAsync(runId, nodeId, mode, actor, ct);

    public Task<TaskPipelineRunRecord> ApproveNodeAsync(
        string runId,
        string nodeId,
        string? note = null,
        string? updatedDownstreamMessage = null,
        string actor = "user",
        CancellationToken ct = default)
        => _pipeline.Intervention.ApproveNodeAsync(runId, nodeId, note, updatedDownstreamMessage, actor, ct);

    public Task<TaskPipelineRunRecord> RejectNodeAsync(
        string runId,
        string nodeId,
        string reason,
        string actor = "user",
        CancellationToken ct = default)
        => _pipeline.Intervention.RejectNodeAsync(runId, nodeId, reason, actor, ct);

    public Task<TaskPipelineRunRecord> EscalateNodeToMainAgentAsync(
        string runId,
        string nodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
        => _pipeline.Intervention.EscalateNodeToMainAgentAsync(runId, nodeId, reason, actor, ct);

    public Task<TaskPipelineRunRecord> SendMessageToNodeAgentAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting = true,
        string actor = "user",
        string role = "user",
        CancellationToken ct = default)
        => _pipeline.Intervention.SendMessageToNodeAgentAsync(runId, nodeId, content, resumeIfWaiting, actor, role, ct);

    public Task<TaskPipelineHandoffRecord> EditHandoffAsync(
        EditPipelineHandoffRequest request,
        CancellationToken ct = default)
        => _pipeline.Intervention.EditHandoffAsync(request, ct);

    internal Task<IReadOnlyList<PipelineL1CheckResult>> RunL1ChecksAsync(
        TaskPipelineRunRecord run, PipelineNodeSpec nodeSpec, WorkspaceIsolationLease lease, WorkspaceIsolationSnapshot snapshot,
        CancellationToken ct, string? output = null)
        => _pipeline.Checks.RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, output);

    internal Task ReconcileRelayAsync(CancellationToken ct)
        => _pipeline.Outbox.ReconcileRelayAsync(ct);

    internal static Task RecoverInterruptedNodesAsync(PuddingPlatform.Data.PlatformDbContext db, long startedBefore, CancellationToken ct)
        => PipelineTransitionStore.RecoverInterruptedNodesAsync(db, startedBefore, ct);

    internal bool IsExecutingLocally(string run, string node, int attempt)
        => _pipeline.IsExecutingLocally(run, node, attempt);

    public Task<IReadOnlyList<TaskPipelineRunRecord>> ListRunsAsync(
        string workspaceId,
        string? taskId = null,
        int limit = 50,
        CancellationToken ct = default,
        string? rootSessionId = null)
        => _pipeline.Runs.ListRunsAsync(workspaceId, taskId, limit, ct, rootSessionId);

    public Task<TaskPipelineRunPage> ListRunsPageAsync(
        string workspaceId,
        string? taskId = null,
        int limit = 50,
        int offset = 0,
        CancellationToken ct = default,
        string? rootSessionId = null)
        => _pipeline.Runs.ListRunsPageAsync(workspaceId, taskId, limit, offset, ct, rootSessionId);

    public Task<TaskPipelineRunRecord?> GetRunAsync(string runId, CancellationToken ct = default)
        => _pipeline.Runs.GetRunAsync(runId, ct);

    public Task<TaskPipelineRunRecord> StartRunAsync(StartPipelineRunRequest request, CancellationToken ct = default)
        => _pipeline.Lifecycle.StartRunAsync(request, ct);

    internal static Task<string?> StartScheduledRunAsync(
        DbTransaction tx, StartPipelineRunRequest request, CancellationToken ct)
        => PipelineRunWriter.StartScheduledRunAsync(tx, request, ct);

    public Task<TaskPipelineRunRecord> PauseRunAsync(string runId, string actor = "user", CancellationToken ct = default)
        => _pipeline.TransitionStore.PauseRunAsync(runId, actor, ct);

    public Task<TaskPipelineRunRecord> ResumeRunAsync(string runId, string actor = "user", CancellationToken ct = default)
        => _pipeline.TransitionStore.ResumeRunAsync(runId, actor, ct);

    public Task<TaskPipelineRunRecord> CancelRunAsync(string runId, string actor = "user", CancellationToken ct = default)
        => _pipeline.Lifecycle.CancelRunAsync(runId, actor, ct);

    public Task<TaskPipelineRunRecord> RollbackRunToNodeAsync(
        string runId,
        string targetNodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
        => _pipeline.Lifecycle.RollbackRunToNodeAsync(runId, targetNodeId, reason, actor, ct);

    internal Task ReleaseMergedAsync(PlatformDbContext db, string gate, CancellationToken ct)
        => _pipeline.Settlement.ReleaseMergedAsync(db, gate, ct);

    internal static Task<WorkflowWait> GetWaitAsync(PlatformDbContext db, TaskGateLease lease, TaskGatePolicy policy,
        CancellationToken ct)
        => PipelineSettlement.GetWaitAsync(db, lease, policy, ct);

    internal static Task FinishWaitAsync(PlatformDbContext db, TaskGateLease lease, TaskGateSnapshot? snapshot,
        string? ticket, bool retry, CancellationToken ct)
        => PipelineSettlement.FinishWaitAsync(db, lease, snapshot, ticket, retry, ct);

    internal Task<bool> ValidateCrewDeliveryAsync(PlatformDbContext db, WorkflowWait wait, TaskGateReview review,
        CancellationToken ct)
        => _pipeline.Signature.ValidateCrewDeliveryAsync(db, wait, review, ct);

    internal const string SingleGraph = PipelineDefinitionStore.SingleGraph;

    internal static TaskGatePolicy? Policy(TaskGateOptions? options, string workspace, string? id)
        => PipelineStartup.Policy(options, workspace, id);

    internal static Task<string> StartTemplateAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        TaskGatePolicy policy, string actor, CancellationToken ct)
        => PipelineStartup.StartTemplateAsync(db, task, policy, actor, ct);

    public Task<IReadOnlyList<TaskPipelineTriggerRecord>> ListTriggersAsync(
        string workspaceId,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.ListTriggersAsync(workspaceId, ct);

    public Task<TaskPipelineTriggerRecord> UpsertTriggerAsync(
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.UpsertTriggerAsync(trigger, ct);

    public Task<bool> DeleteTriggerAsync(string workspaceId, string triggerId, CancellationToken ct = default)
        => _pipeline.TriggerStore.DeleteTriggerAsync(workspaceId, triggerId, ct);

    public Task<IReadOnlyList<TaskPipelineTriggerDeliveryRecord>> ListTriggerDeliveriesAsync(
        string workspaceId,
        int limit = 50,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.ListTriggerDeliveriesAsync(workspaceId, limit, ct);

    public Task<IReadOnlyList<TaskPipelineCustomEventRecord>> ListCustomEventsAsync(
        string workspaceId,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.ListCustomEventsAsync(workspaceId, ct);

    public Task<TaskPipelineCustomEventRecord> UpsertCustomEventAsync(
        TaskPipelineCustomEventRecord customEvent,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.UpsertCustomEventAsync(customEvent, ct);

    public Task<bool> DeleteCustomEventAsync(string workspaceId, string eventType, CancellationToken ct = default)
        => _pipeline.TriggerStore.DeleteCustomEventAsync(workspaceId, eventType, ct);

    public Task<IReadOnlyList<TaskPipelineCustomHookRecord>> ListCustomHooksAsync(
        string workspaceId,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.ListCustomHooksAsync(workspaceId, ct);

    public Task<TaskPipelineCustomHookRecord> UpsertCustomHookAsync(
        TaskPipelineCustomHookRecord customHook,
        CancellationToken ct = default)
        => _pipeline.TriggerStore.UpsertCustomHookAsync(customHook, ct);

    public Task<bool> DeleteCustomHookAsync(string workspaceId, string hookId, CancellationToken ct = default)
        => _pipeline.TriggerStore.DeleteCustomHookAsync(workspaceId, hookId, ct);

    public Task<PipelineTriggerDispatchResult> DispatchTriggerEventAsync(
        PipelineTriggerEventEnvelope envelope, CancellationToken ct = default)
        => _pipeline.TriggerDispatcher.DispatchTriggerEventAsync(envelope, ct);
}
