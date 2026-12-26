using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingCode.Scheduling;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Scheduling;

/// <summary>
/// Pure compiler from the canonical structured Task snapshot to a versioned
/// execution plan. It never inspects title prose and performs no I/O or model call.
/// </summary>
public static class TaskExecutionPlanCompiler
{
    private const string PlanKind = "workspace-task-v1";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private const string SupportedTaskTypes =
        "implementation, operations, deployment, test, research, review, documentation, general";

    public static bool TryCompile(
        WorkspaceTaskEntity task,
        TaskTypeRouteOptions? typeRoute,
        out TaskExecutionPlanSnapshot? plan,
        out string code) => TryCompile(task, typeRoute, out plan, out code, out _);

    public static bool TryCompile(
        WorkspaceTaskEntity task,
        TaskTypeRouteOptions? typeRoute,
        out TaskExecutionPlanSnapshot? plan,
        out string code,
        out string? failureDetail)
    {
        ArgumentNullException.ThrowIfNull(task);
        plan = null;
        failureDetail = null;
        code = "execution_plan_unavailable";

        // ADR-092 S1：空/空白类型已在 TryResolveKinds 归一为 general，因此走到这里的
        // false 必然是「未知非空类型」——用专用拒绝码并携带可诊断上下文，
        // 不再落入笼统的 execution_plan_unavailable（该码保留为其他失败原因的默认值）。
        if (!TryResolveKinds(task.TaskType, out var kinds))
        {
            code = "execution_plan_task_type_unsupported";
            failureDetail =
                $"task_type='{task.TaskType ?? "<null>"}'; supported_types=[{SupportedTaskTypes}]; " +
                "suggestion=re-submit with task_type=implementation if change capability is " +
                "required, or pick one of the supported task types.";
            return false;
        }
        if (!TryReadCapabilities(task.RequiredCapabilitiesJson, out var taskCapabilities))
        {
            code = "execution_plan_capabilities_invalid";
            return false;
        }

        var capabilities = taskCapabilities
            .Concat(typeRoute?.RequiredCapabilityIds ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var units = new List<TaskWorkUnitSnapshot>(kinds.Length);
        for (var index = 0; index < kinds.Length; index++)
        {
            var kind = kinds[index];
            var unitId = $"wu-{index + 1:D2}-{kind.ToString().ToLowerInvariant()}";
            units.Add(new TaskWorkUnitSnapshot
            {
                WorkUnitId = unitId,
                Sequence = index + 1,
                Kind = kind,
                Objective = Objective(kind),
                DependsOn = index == 0 ? [] : [units[index - 1].WorkUnitId],
                RequiredCapabilityIds = capabilities,
                ConflictScopes = kind is TaskWorkUnitKind.Change or TaskWorkUnitKind.Test
                    ? [$"workspace:{task.WorkspaceId}:default-checkout"]
                    : [],
                Budget = Budget(kind),
                RetryPolicy = "bounded-transient-v1",
            });
        }

        var material = new
        {
            schemaVersion = TaskExecutionPlanSnapshot.CurrentSchemaVersion,
            planVersion = TaskExecutionPlanSnapshot.CurrentPlanVersion,
            workspaceId = task.WorkspaceId,
            taskId = task.TaskId,
            taskVersion = task.Version,
            // 归一值：非空输入与既有 Trim+ToLower 行为逐字符一致（既有指纹不变）；
            // 空/空白此前编译失败，不存在存量指纹。
            taskType = NormalizeTaskType(task.TaskType),
            planKind = PlanKind,
            workUnits = units,
        };
        var fingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(material, JsonOpts))))
            .ToLowerInvariant();
        plan = new TaskExecutionPlanSnapshot
        {
            SchemaVersion = material.schemaVersion,
            PlanVersion = material.planVersion,
            WorkspaceId = material.workspaceId,
            TaskId = material.taskId,
            TaskVersion = material.taskVersion,
            TaskType = material.taskType,
            PlanKind = material.planKind,
            WorkUnits = units,
            Fingerprint = fingerprint,
        };
        code = "execution_plan_compiled";
        return true;
    }

    private static bool TryResolveKinds(string? taskType, out TaskWorkUnitKind[] kinds)
    {
        // ADR-092：general 是未分类默认值，走保守集合（不含 Change/Test），
        // 不默认授予变更能力；空/空白类型归一为 general。
        kinds = NormalizeTaskType(taskType) switch
        {
            "implementation" or "operations" or "deployment" =>
                [TaskWorkUnitKind.Explore, TaskWorkUnitKind.Plan, TaskWorkUnitKind.Change,
                    TaskWorkUnitKind.Test, TaskWorkUnitKind.Review],
            "test" =>
                [TaskWorkUnitKind.Explore, TaskWorkUnitKind.Plan, TaskWorkUnitKind.Test,
                    TaskWorkUnitKind.Review],
            "research" or "general" =>
                [TaskWorkUnitKind.Explore, TaskWorkUnitKind.Plan, TaskWorkUnitKind.Review],
            "review" => [TaskWorkUnitKind.Explore, TaskWorkUnitKind.Review],
            "documentation" =>
                [TaskWorkUnitKind.Explore, TaskWorkUnitKind.Plan, TaskWorkUnitKind.Change,
                    TaskWorkUnitKind.Review],
            _ => [],
        };
        return kinds.Length > 0;
    }

    private static string NormalizeTaskType(string? taskType) =>
        taskType?.Trim().ToLowerInvariant() switch
        {
            null or "" => "general",
            "bugfix" or "defect" or "security" or "improvement" or "feature" or "refactor" => "implementation",
            "design" => "research",
            "docs" => "documentation",
            var kind => kind
        };

    private static bool TryReadCapabilities(string? json, out string[] capabilities)
    {
        try
        {
            capabilities = string.IsNullOrWhiteSpace(json)
                ? []
                : JsonSerializer.Deserialize<string[]>(json) ?? [];
            return capabilities.All(value => !string.IsNullOrWhiteSpace(value));
        }
        catch (JsonException)
        {
            capabilities = [];
            return false;
        }
    }

    private static string Objective(TaskWorkUnitKind kind) => kind switch
    {
        TaskWorkUnitKind.Explore => "Collect canonical repository and runtime evidence before deciding changes.",
        TaskWorkUnitKind.Plan => "Freeze the implementation path, ownership boundaries and acceptance gates.",
        TaskWorkUnitKind.Change => "Apply the bounded implementation changes within the declared conflict scope.",
        TaskWorkUnitKind.Test => "Run focused verification and capture reproducible evidence and failures.",
        TaskWorkUnitKind.Review => "Review acceptance evidence, unresolved risk and completion proof.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    // 输入为单请求容量（发送前还与模型窗口取 min），累计输入只记账。
    // 输出与实际冻结价格计算的成本继续累计约束；不将输入重放量等同成本消耗。
    // 六轴保持 > 0（栅栏校验要求，见 ExecutionCommandReader）。
    private static TaskWorkUnitBudget Budget(TaskWorkUnitKind kind) => kind switch
    {
        TaskWorkUnitKind.Explore => NewBudget(25, 60, 30, 1_000_000, 100_000, 1.00m),
        TaskWorkUnitKind.Plan => NewBudget(25, 30, 20, 750_000, 100_000, 0.75m),
        TaskWorkUnitKind.Change => NewBudget(40, 120, 60, 2_500_000, 160_000, 2.50m),
        TaskWorkUnitKind.Test => NewBudget(30, 100, 60, 1_750_000, 120_000, 1.75m),
        TaskWorkUnitKind.Review => NewBudget(25, 60, 30, 1_000_000, 100_000, 1.00m),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static TaskWorkUnitBudget NewBudget(
        int rounds,
        int toolCalls,
        int minutes,
        long inputTokens,
        long outputTokens,
        decimal cost) => new()
    {
        MaxRounds = rounds,
        MaxToolCalls = toolCalls,
        MaxDurationSeconds = checked(minutes * 60),
        MaxInputTokens = inputTokens,
        MaxOutputTokens = outputTokens,
        MaxCost = cost,
    };
}
