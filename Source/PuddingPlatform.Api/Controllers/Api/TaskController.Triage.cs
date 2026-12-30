using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public sealed record TriageDto(string Action, string? Reason = null, int? ExpectedVersion = null,
    string? TargetKind = null, string? Priority = null, string? ModuleId = null, string? DispatchPolicyTemplateId = null,
    string? AcceptanceCriteria = null);

public sealed class QaVerifyDto
{
    public required string Decision { get; init; }
    public int? ExpectedVersion { get; init; }
    public string? Reason { get; init; }
    public string? FixedInReleaseId { get; init; }
}

public partial class TaskController
{
    [HttpPost("{taskId}/triage")]
    [RequireWorkspaceCapability(WorkspaceCapability.IssueTriage)]
    public async Task<ActionResult<TaskDto>> Triage(string workspaceId, string taskId,
        [FromBody] TriageDto dto, CancellationToken ct = default)
    {
        try
        {
            var priority = ParsePriority(dto.Priority);
            WorkspaceTask source;
            if (dto.TargetKind != null)
            {
                if (dto.Action != "accept") return BadRequest(new { message = "只有确认立项时才能转单。" });
                if (_conversions == null) return StatusCode(503, new { message = "转单暂不可用，请稍后重试。" });
                var result = await _conversions.ConvertIssueAsync(new ConvertIssueRequest
                {
                    WorkspaceId = workspaceId, TaskId = taskId, ActorId = ResolveAuthorId(),
                    TargetKind = TaskWireMaps.WorkItemKindFromString(dto.TargetKind),
                    Priority = priority, ModuleId = dto.ModuleId, DispatchPolicyTemplateId = dto.DispatchPolicyTemplateId,
                    ExpectedVersion = dto.ExpectedVersion, AcceptTriage = true, TriageReason = dto.Reason, AcceptanceCriteria = dto.AcceptanceCriteria
                }, ct);
                source = result.Source;
            }
            else
            {
                (source, _) = await TaskCommandService.DecideTriageAsync(_dbFactory, workspaceId, taskId,
                    dto.ExpectedVersion, ResolveAuthorId(), dto.Action, dto.Reason, priority,
                    dto.ModuleId, dto.DispatchPolicyTemplateId, null, ct, dto.AcceptanceCriteria);
            }
            return Ok(await ToDtoAsync(source, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpPost("{taskId}/qa-verify")]
    [Consumes("application/json")]
    [RequireWorkspaceCapability(WorkspaceCapability.QaVerify)]
    public Task<ActionResult<TaskDto>> QaVerify(string workspaceId, string taskId,
        [FromBody] QaVerifyDto dto, CancellationToken ct = default) =>
        VerifyAsync(workspaceId, taskId, dto, null, ct);

    // Keep requests without Content-Type unambiguous so authorization runs before model binding.
    [HttpPost("{taskId}/qa-verify", Order = 1)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(TaskDiscussionService.MaxBytes + 256 * 1024)]
    [RequireWorkspaceCapability(WorkspaceCapability.QaVerify)]
    public Task<ActionResult<TaskDto>> QaVerifyWithImage(string workspaceId, string taskId,
        [FromForm] QaVerifyDto dto, IFormFile file, CancellationToken ct = default) =>
        VerifyAsync(workspaceId, taskId, dto, file, ct);

    private async Task<ActionResult<TaskDto>> VerifyAsync(string workspaceId, string taskId,
        QaVerifyDto dto, IFormFile? file, CancellationToken ct)
    {
        try
        {
            byte[]? image = null;
            string? name = null;
            if (file != null)
            {
                if (file.Length is <= 0 or > TaskDiscussionService.MaxBytes)
                    return BadRequest(new { message = "请选择不超过 8 MB 的截图。" });
                using var buffer = new MemoryStream();
                await file.CopyToAsync(buffer, ct);
                image = buffer.ToArray();
                name = image switch
                {
                    [137, 80, 78, 71, 13, 10, 26, 10, ..] => "qa.png",
                    [255, 216, 255, ..] => "qa.jpg",
                    [82, 73, 70, 70, _, _, _, _, 87, 69, 66, 80, ..] => "qa.webp",
                    _ => null
                };
                if (name == null) return BadRequest(new { message = "请上传 PNG、JPEG 或 WebP 格式的截图。" });
            }
            var result = await _commands.QaVerifyAsync(workspaceId, taskId, dto.ExpectedVersion,
                ResolveAuthorId(), dto.Decision, dto.Reason, dto.FixedInReleaseId, name, image, ct);
            return Ok(await ToDtoAsync(result, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }
}
