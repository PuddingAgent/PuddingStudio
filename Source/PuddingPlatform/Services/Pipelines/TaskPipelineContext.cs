using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;
using System.Diagnostics;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>服务实例的装配和进程内运行状态。各存储对象仅接收数据库工厂、读取器或并发上限。</summary>
internal sealed class TaskPipelineContext
{
    internal PipelineChecks Checks { get; }
    internal PipelineChildren Children { get; }
    internal PipelineComponents Components { get; }
    internal PipelineDefinitionStore DefinitionStore { get; }
    internal PipelineDefinitions Definitions { get; }
    internal PipelineDispatchStore DispatchStore { get; }
    internal PipelineInbox Inbox { get; }
    internal PipelineIntervention Intervention { get; }
    internal PipelineLifecycle Lifecycle { get; }
    internal PipelineNodeLease NodeLease { get; }
    internal PipelineOutbox Outbox { get; }
    internal PipelineRelay Relay { get; }
    internal PipelineSettlement Settlement { get; }
    internal PipelineSignature Signature { get; }
    internal PipelineStartup Startup { get; }
    internal PipelineTransitionStore TransitionStore { get; }
    internal PipelineTriggerDispatcher TriggerDispatcher { get; }
    internal PipelineTriggerStore TriggerStore { get; }
    internal PipelineVerificationWriter VerificationWriter { get; }
    internal SingleTaskExecution SingleTaskExecution { get; }
    internal TaskPipelineExecutionCoordinator ExecutionCoordinator { get; }
    internal TaskPipelineStore Runs { get; }


    internal int ExecutionLimit => Math.Clamp(Gates?.CurrentValue.PipelineWorkers ?? PipelineDispatchStore.WorkerLimit, 1, PipelineDispatchStore.WorkerLimit);
    // ─── Core Execution Step (Isolation + SubAgent + L1/L2 Gate Loop) ────

    internal sealed record Flight(string RunId, CancellationTokenSource Source, TaskCompletionSource Done);
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<Flight, byte> Flights = new();
    internal readonly MessageFabricNodeAdapter? RelayAdapter;
    // Running is durable, this set is not. A crash must not leave a local check "in flight".
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<(string Run, string Node, int Attempt), bool>
        Executing = new();

    internal bool IsExecutingLocally(string run, string node, int attempt) =>
        Executing.TryGetValue((run, node, attempt), out var local) && local;

    internal readonly IDbContextFactory<PlatformDbContext> DbFactory;
    internal static readonly ActivitySource TriggerActivities = new("PuddingPlatform.PipelineTriggers");
    internal readonly int MaxTriggerDepth;
    internal readonly IExecutionControlService? Controls;
    internal readonly IWorkspaceIsolationManager Isolation;
    internal readonly ITaskPipelineNodeAgentRunner AgentRunner;
    internal readonly ILogger<SqliteTaskPipelineService> Logger;
    internal readonly PuddingDataPaths? DataPaths;
    internal readonly Func<string, string>? WorkspaceRootResolver;
    internal readonly IWorkspaceProjectRootResolver? ProjectRoots;
    internal readonly IConfiguration? Configuration;
    internal readonly IToolApprovalService? ToolApproval;

    internal TaskPipelineContext(
        IDbContextFactory<PlatformDbContext> dbFactory,
        IWorkspaceIsolationManager isolation,
        ITaskPipelineNodeAgentRunner agentRunner,
        ILogger<SqliteTaskPipelineService> logger,
        PuddingDataPaths? dataPaths = null,
        Func<string, string>? workspaceRootResolver = null,
        IWorkspaceProjectRootResolver? projectRoots = null,
        IExecutionControlService? controls = null,
        Microsoft.Extensions.Options.IOptionsMonitor<TaskGateOptions>? gates = null,
        ExecutionBudgetStore? budgets = null,
        MessageFabricNodeAdapter? relay = null,
        EventDispatchOptions? eventDispatch = null,
        IConfiguration? configuration = null,
        IToolApprovalService? toolApproval = null)
    {
        DbFactory = dbFactory;
        Isolation = isolation;
        AgentRunner = agentRunner;
        Logger = logger;
        DataPaths = dataPaths;
        WorkspaceRootResolver = workspaceRootResolver;
        ProjectRoots = projectRoots;
        Controls = controls;
        Gates = gates;
        Budgets = budgets ?? new(dbFactory);
        RelayAdapter = relay;
        MaxTriggerDepth = (eventDispatch ?? new()).MaxTriggerDepth;
        Configuration = configuration;
        ToolApproval = toolApproval;

        Runs = new(dbFactory);
        Checks = new(this);
        Children = new(this);
        Components = new(this);
        DefinitionStore = new(dbFactory);
        Definitions = new(this);
        DispatchStore = new(dbFactory, () => ExecutionLimit);
        Inbox = new(this);
        Intervention = new(this);
        Lifecycle = new(this);
        NodeLease = new(this);
        Outbox = new(this);
        Relay = new(this);
        Settlement = new(this);
        Signature = new(this);
        Startup = new(this);
        TransitionStore = new(dbFactory, Runs);
        TriggerDispatcher = new(this);
        TriggerStore = new(dbFactory);
        VerificationWriter = new(this);
        SingleTaskExecution = new(this);
        ExecutionCoordinator = new(this);
    }
    internal readonly ExecutionBudgetStore Budgets;
    internal readonly IOptionsMonitor<TaskGateOptions>? Gates;
}
