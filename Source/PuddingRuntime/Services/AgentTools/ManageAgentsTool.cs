using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.AgentTools;

[Tool("manage_agents", "管理任务施工队",
    "为工作区任务组建、查询或回收幕后队员。先用 list_templates 查询来源。batch_spawn 仅创建配置，重试沿用 operation_id。batch_reclaim 停止执行并保留历史。",
    ToolCategory.Orchestration, ToolPermissionLevel.Medium, SubAgentExposure = SubAgentExposure.MainAgentOnly,
    ParameterSchemaResource = "manage-agents.schema.json",
    CatalogPath = "任务与工作流/任务看板", ShortDescription = "组建和回收任务施工队")]
public sealed class ManageAgentsTool(ITaskCrewAgentService service, IFleetTelemetryProvider? telemetry = null,
    IOptions<WorkspaceTaskFeatureOptions>? options = null)
    : PuddingToolBase<ManageAgentsArgs>
{
    private readonly ManageAgentsActionExecutor _executor = new(service, telemetry);

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(ManageAgentsArgs args,
        ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            if (options?.Value.Enabled == false || context.PermissionEvidence is not { IsAllowed: true } evidence ||
                context.ToolCallId != null && evidence.ToolCallId != context.ToolCallId ||
                context.ExecutionIdentity?.Kind == RuntimeExecutionKind.SubAgent)
                throw new CrewException(CrewError.Forbidden);
            var result = await _executor.ExecuteAsync(args, context.WorkspaceId, context.AgentInstanceId,
                ct, context.ExecutionIdentity?.VerifiedWebUserId);
            return ToolExecutionResult.Ok(result.GetRawText());
        }
        catch (CrewException ex)
        {
            return ToolExecutionResult.Fail(JsonSerializer.Serialize(new { error = new { code = ex.Code.ToString() } }));
        }
    }
}

public sealed record ManageAgentsArgs
{
    [ToolParam("batch_spawn / batch_reclaim / list_agents_in_task / list_templates")]
    public required string Action { get; init; }
    [ToolParam("指定任务 ID")] public string? BoundTaskId { get; init; }
    [ToolParam("批建幂等键")] public string? OperationId { get; init; }
    [ToolParam("每项含 name、role_tag (coder/verifier/planner/researcher)，clone_from_agent_id/template_id/cli_driver 三选一，可填 model_id、write_scopes、count (1..16)。共最多 32 人。")]
    public CrewWorker[]? Workers { get; init; }
    [ToolParam("定向回收的队员 ID，与 bound_task_id 二选一")] public string[]? AgentIds { get; init; }
    [ToolParam("回收原因")] public string? Reason { get; init; }
    [ToolParam("延长等待退出时间，仍需确认停稳")] public bool Force { get; init; }
    [ToolParam("包含已回收队员")] public bool IncludeReclaimed { get; init; }
    [ToolParam("all / builtin / cli")] public string? Kind { get; init; }

    // Keep untrusted identity fields out of the advertised schema, including explicit nulls.
    [JsonInclude, JsonExtensionData] internal Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed class ManageAgentsActionExecutor(ITaskCrewAgentService service, IFleetTelemetryProvider? telemetry = null)
{
    public static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<JsonElement> ExecuteAsync(ManageAgentsArgs args, string workspaceId, string callerAgentId,
        CancellationToken ct, string? actorId = null)
    {
        static bool HasIdentity(Dictionary<string, JsonElement>? fields) =>
            fields?.Keys.Any(k => k.Replace("_", "").ToLowerInvariant() is "workspaceid" or "actorid" or "calleragentid") == true;
        if (HasIdentity(args.Extra) || args.Workers?.Any(w => HasIdentity(w?.Extra)) == true)
            throw new CrewException(CrewError.Forbidden);
        // The API base supplies both snake_case and normalized aliases of compound names.
        if (args.Workers?.Any(w => w?.Extra is { Count: > 0 }) == true ||
            args.Extra?.Keys.Any(k => k is not ("bound_task_id" or "operation_id" or "agent_ids" or "include_reclaimed")) == true)
            throw new CrewException(CrewError.InvalidRequest);
        var caller = await service.ReadCallerAsync(workspaceId, callerAgentId, ct);
        if (caller is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null, Capabilities.AllowTools: true } ||
            caller.WorkspaceId != workspaceId || caller.AgentInstanceId != callerAgentId ||
            caller.Lifecycle is not (null or "Resident") ||
            caller.Capabilities.AllowedToolIds?.Contains("cap-manage-agents", StringComparer.OrdinalIgnoreCase) != true)
            throw new CrewException(CrewError.Forbidden);

        var who = new CrewPrincipal(workspaceId, callerAgentId, actorId);
        var task = args.BoundTaskId;
        object result = args.Action switch
        {
            "batch_spawn" when Valid(task) && Valid(args.OperationId) && ValidWorkers(args.Workers) =>
                await service.SpawnAsync(who, task!, args.OperationId!, args.Workers!, ct),
            "batch_reclaim" when Valid(args.Reason) &&
                (Valid(task) && args.AgentIds == null || task == null && args.AgentIds is { Length: > 0 } ids && ids.All(Valid)) =>
                await service.ReclaimAsync(who, task, args.AgentIds, args.Reason!, args.Force, ct),
            "list_agents_in_task" when Valid(task) => new
            {
                BoundTaskId = task, Agents = await service.ListAsync(workspaceId, task!, args.IncludeReclaimed, ct)
            },
            "list_templates" when args.Kind is null or "all" or "builtin" or "cli" =>
                new { Templates = await service.TemplatesAsync(who, args.Kind ?? "all", ct) },
            _ => throw new CrewException(CrewError.InvalidRequest)
        };
        if (telemetry != null && args.Action is "batch_spawn" or "batch_reclaim")
        {
            var receipt = JsonSerializer.SerializeToNode(result, Wire)!.AsObject();
            if (await telemetry.ReadAsync(who, task, ct) is { } snapshot)
                receipt["telemetry"] = JsonSerializer.SerializeToNode(snapshot, Wire);
            return JsonSerializer.SerializeToElement(receipt);
        }
        return JsonSerializer.SerializeToElement(result, Wire);
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool ValidWorkers(CrewWorker[]? workers)
    {
        if (workers is not { Length: > 0 and <= 32 }) return false;
        var total = 0;
        foreach (var worker in workers)
        {
            if (worker == null || !Valid(worker.Name) || worker.Name!.Length > 64 ||
                worker.RoleTag is not ("coder" or "planner" or "verifier" or "researcher") ||
                worker.Count is < 1 or > 16 || (total += worker.Count) > 32) return false;
            var sources = new[] { worker.TemplateId, worker.CloneFromAgentId, worker.CliDriver };
            if (sources.Count(s => s != null) != 1 || !sources.Any(Valid)) return false;
        }
        return true;
    }
}
