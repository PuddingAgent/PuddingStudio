using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Configuration;

namespace PuddingCode.Tasks;

public sealed record CrewPrincipal(string WorkspaceId, string AgentId, string? ActorId);
public sealed record CrewWorker
{
    public string? Name { get; init; }
    [JsonPropertyName("role_tag")] public string? RoleTag { get; init; }
    [JsonPropertyName("clone_from_agent_id")] public string? CloneFromAgentId { get; init; }
    [JsonPropertyName("template_id")] public string? TemplateId { get; init; }
    [JsonPropertyName("cli_driver")] public string? CliDriver { get; init; }
    [JsonPropertyName("model_id")] public string? ModelId { get; init; }
    [JsonPropertyName("write_scopes")] public string[]? WriteScopes { get; init; }
    public int Count { get; init; } = 1;
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record CrewAgent(string AgentId, string DisplayName, string RoleTag, string Lifecycle,
    string Driver, string? ModelId, bool IsEnabled, DateTimeOffset? ReclaimedAtUtc);
public sealed record CrewSpawnResult(string OperationId, string BoundTaskId, bool IdempotentReplay, CrewAgent[] Spawned);
public sealed record CrewReclaimed(string AgentId, DateTimeOffset ReclaimedAtUtc, string? StoppedRunId, int ReleasedWorktrees);
public sealed record CrewSkipped(string AgentId, string Reason, DateTimeOffset? ReclaimedAtUtc = null);
public sealed record CrewReclaimResult(CrewReclaimed[] Reclaimed, CrewSkipped[] Skipped);
public sealed record CrewTemplate(string SourceKind, string Id, string DisplayName, string Driver, string? ModelId, string? RoleHint);

public sealed record ResidentProfile(string? DisplayName, string? Description, string? ProviderId, string? ModelId);
public sealed record ResidentAgent(string AgentId, string DisplayName, string? Description, string? TemplateId,
    string? ProviderId, string? ModelId, bool IsCli, bool AllowManage, bool IsEnabled, bool IsFrozen, string Revision);
public sealed record ResidentCreated(ResidentAgent Agent, bool IdempotentReplay);

public enum CrewError { Forbidden, InvalidRequest, OperationConflict, TaskNotFound, TaskEnded, OwnerUnavailable }
public sealed class CrewException(CrewError code) : Exception(code.ToString())
{
    public CrewError Code { get; } = code;
}

public interface IResidentAgentService
{
    Task<ResidentAgent[]> ListResidentsAsync(CrewPrincipal who, CancellationToken ct);
    Task<ResidentCreated> CreateResidentAsync(CrewPrincipal who, string operationId, ResidentProfile profile,
        string? templateId, CancellationToken ct);
    Task<ResidentAgent> UpdateResidentAsync(CrewPrincipal who, string target, ResidentProfile profile,
        bool? allowManage, CancellationToken ct);
    Task<ResidentAgent> SetResidentStateAsync(CrewPrincipal who, string target, bool enabled, CancellationToken ct);
    Task<ResidentAgent> ArchiveResidentAsync(CrewPrincipal who, string target, long? expectedRevision, CancellationToken ct);
}

public interface ITaskCrewAgentService : IAgentManagementGrantChecker, IResidentAgentService
{
    Task<CrewSpawnResult> SpawnAsync(CrewPrincipal who, string task, string op, CrewWorker[] workers, CancellationToken ct);
    Task<CrewReclaimResult> ReclaimAsync(CrewPrincipal who, string? task, string[]? ids, string reason, bool force, CancellationToken ct);
    Task<CrewAgent[]> ListAsync(string workspace, string task, bool includeReclaimed, CancellationToken ct);
    Task<CrewTemplate[]> TemplatesAsync(CrewPrincipal who, string kind, CancellationToken ct);
}

public interface IFleetTelemetryProvider
{
    Task<object?> ReadAsync(CrewPrincipal who, string? taskId, CancellationToken ct);
}
