using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public sealed record LaunchTaskDto : TaskWriteFieldsDto
{
    public required string Title { get; init; }
    public string? Description { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public IReadOnlyList<string>? ChecklistItems { get; init; }
    public string? WorkItemKind { get; init; }
    public string? TaskType { get; init; }
    public string? Priority { get; init; }
    public string? ModuleId { get; init; }
    public string? MilestoneId { get; init; }
    public string? DefectSeverity { get; init; }
    public string? CloneFromAgentId { get; init; }
    public string? RequiredProviderId { get; init; }
    public string? RequiredModelId { get; init; }
    public IReadOnlyList<string>? RequiredCapabilityIds { get; init; }
    public DateTimeOffset? DueAtUtc { get; init; }
}

public sealed record TaskLaunchDto(TaskDto Task, string AgentId, string SessionId, string AssignmentId,
    string DispatchStatus);

public partial class TaskController
{
    /// <summary>创建单据并立即尝试派单。201 表示首轮已送达消息系统，202 表示指派已落库、等待派发。</summary>
    [HttpPost("launch")]
    public async Task<ActionResult<TaskLaunchDto>> Launch(string workspaceId, [FromBody] LaunchTaskDto dto,
        [FromServices] TaskLaunchService launcher, CancellationToken ct = default)
    {
        if (ResolveAuthorId() is not { Length: > 0 } actor) return Forbid();
        try
        {
            var result = await launcher.LaunchAsync(new CreateTaskRequest
            {
                WorkspaceId = workspaceId, Title = dto.Title, Description = dto.Description,
                AcceptanceCriteria = dto.AcceptanceCriteria, WritePlan = dto.WriteIntent(),
                Priority = TaskWireMaps.PriorityFromString(dto.Priority ?? "p3"),
                TaskType = dto.TaskType ?? "general", WorkItemKind = TaskWireMaps.WorkItemKindFromString(dto.WorkItemKind),
                ModuleId = dto.ModuleId, MilestoneId = dto.MilestoneId, DueAtUtc = dto.DueAtUtc,
                RequiredProviderId = dto.RequiredProviderId, RequiredModelId = dto.RequiredModelId,
                RequiredCapabilityIds = dto.RequiredCapabilityIds ?? [],
                DefectSeverity = TaskWireMaps.DefectSeverityFromString(dto.DefectSeverity)
            }, actor, dto.ChecklistItems, ct, dto.CloneFromAgentId);
            var response = new TaskLaunchDto(await ToDtoAsync(result.Task, ct), result.AgentId,
                result.SessionId, result.AssignmentId, result.DispatchStatus);
            var route = new { workspaceId, taskId = result.Task.TaskId };
            return result.DispatchStatus switch
            {
                TaskDispatchOutboxStatuses.Sent => CreatedAtAction(nameof(Get), route, response),
                TaskDispatchOutboxStatuses.Dead => Conflict(response),
                _ => AcceptedAtAction(nameof(Get), route, response)
            };
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }
}
