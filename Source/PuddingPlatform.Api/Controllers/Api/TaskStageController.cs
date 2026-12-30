using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

[ApiController, Authorize, WorkspaceEvidenceAccess]
[Route("api/workspaces/{workspaceId}")]
public sealed class TaskStageController(StageSettings settings, TaskStageService stages) : ControllerBase
{
    private string Caller => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!;
    private StageActor Actor => new(Caller, true);

    private async Task<IActionResult> Run<T>(Func<Task<T>> work)
    {
        try { return Ok(await work()); }
        catch (StageException ex) when (ex.Code == TaskTriage.Code)
        { return Conflict(new { code = ex.Code, errorCode = ex.Code }); }
        catch (StageException ex) { return StatusCode(ex.Status, new { code = ex.Code }); }
        catch (JsonException) { return BadRequest(new { code = "stage.invalid_request" }); }
        catch (PuddingCode.Configuration.ModelConfigException) { return BadRequest(new { code = "stage.invalid_pool" }); }
        catch (TaskStoreException) { return BadRequest(new { code = "stage.invalid_policy" }); }
    }

    private static T Parse<T>(JsonElement body) => body.Deserialize<T>(JsonSerializerOptions.Web) ?? throw new JsonException();
    private static int? Expected(JsonElement body, string key = "expectedVersion") =>
        body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var v) ? v : null;

    [HttpGet("dispatch-policy-templates/{templateId?}")]
    public Task<IActionResult> Templates(string workspaceId, string? templateId, CancellationToken ct) =>
        Run(() => settings.ReadAsync(workspaceId, Caller, "templates", templateId, ct));

    [HttpPost("dispatch-policy-templates")]
    public Task<IActionResult> CreateTemplate(string workspaceId, [FromBody] JsonElement body, CancellationToken ct) =>
        Run(() => settings.TemplateAsync(workspaceId, null, Parse<DispatchPolicyTemplateDto>(body), null, ct));

    [HttpPut("dispatch-policy-templates/{templateId}")]
    public Task<IActionResult> UpdateTemplate(string workspaceId, string templateId, [FromBody] JsonElement body, CancellationToken ct) =>
        Run(() => settings.TemplateAsync(workspaceId, templateId, Parse<DispatchPolicyTemplateDto>(body), Expected(body), ct));

    [HttpDelete("dispatch-policy-templates/{templateId}")]
    public Task<IActionResult> DeleteTemplate(string workspaceId, string templateId, CancellationToken ct) =>
        Run(() => settings.TemplateAsync(workspaceId, templateId, null, null, ct));

    [HttpGet("verification-rule-packs/{packId?}")]
    public Task<IActionResult> Packs(string workspaceId, string? packId, CancellationToken ct) =>
        Run(() => settings.ReadAsync(workspaceId, Caller, "packs", packId, ct));

    [HttpPost("verification-rule-packs")]
    public Task<IActionResult> CreatePack(string workspaceId, [FromBody] JsonElement body, CancellationToken ct) =>
        Run(() => settings.PackAsync(workspaceId, Caller, null, Parse<VerificationRulePackDto>(body), null, ct));

    [HttpPut("verification-rule-packs/{packId}")]
    public Task<IActionResult> UpdatePack(string workspaceId, string packId, [FromBody] JsonElement body, CancellationToken ct) =>
        Run(() => settings.PackAsync(workspaceId, Caller, packId, Parse<VerificationRulePackDto>(body), Expected(body), ct));

    [HttpDelete("verification-rule-packs/{packId}")]
    public Task<IActionResult> DeletePack(string workspaceId, string packId, CancellationToken ct) =>
        Run(() => settings.PackAsync(workspaceId, Caller, packId, null, null, ct));

    [HttpGet("dispatch-throttling")]
    public Task<IActionResult> Limits(string workspaceId, CancellationToken ct) =>
        Run(() => settings.ReadAsync(workspaceId, Caller, "throttling", null, ct));

    [HttpPut("dispatch-throttling")]
    public Task<IActionResult> UpdateLimits(string workspaceId, [FromBody] JsonElement body, CancellationToken ct) =>
        Run(() => settings.UpdateAsync(workspaceId, Caller, Parse<WorkspaceDispatchThrottlingDto>(body), Expected(body, "expectedRevision"), ct));

    private async Task<object> ProjectRoom(string workspaceId, string taskId, CancellationToken ct)
    {
        var room = await stages.RoomAsync(workspaceId, taskId, Caller, ct);
        return new { task = TaskController.ToDto(room.Task), room.PolicyTemplate, room.Stages, room.ChecklistsByStageId,
            room.CrewSlots, room.FleetSummary, room.PendingHumanStage, room.RecentTimeline };
    }

    [HttpGet("tasks/{taskId}/room")]
    public Task<IActionResult> Room(string workspaceId, string taskId, CancellationToken ct) =>
        Run(() => ProjectRoom(workspaceId, taskId, ct));

    [HttpPost("tasks/batch-dispatch-policy")]
    public Task<IActionResult> Batch(string workspaceId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.BatchAsync(workspaceId, Actor, body, ct));

    [HttpPost("tasks/{taskId}/stages/apply-template")]
    public Task<IActionResult> Apply(string workspaceId, string taskId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(async () =>
        {
            await stages.BindAsync(workspaceId, taskId, Actor, body, true, ct);
            return await ProjectRoom(workspaceId, taskId, ct);
        });

    [HttpPost("tasks/{taskId}/crew/slots")]
    public Task<IActionResult> AddSlot(string workspaceId, string taskId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.SlotAsync(workspaceId, taskId, Actor, body, null, ct));

    [HttpDelete("tasks/{taskId}/crew/slots/{slotId}")]
    public Task<IActionResult> RemoveSlot(string workspaceId, string taskId, string slotId, CancellationToken ct) =>
        Run(() => stages.SlotAsync(workspaceId, taskId, Actor, new(), slotId, ct));

    [HttpPut("tasks/{taskId}/stages/{stageId}")]
    public Task<IActionResult> Edit(string workspaceId, string taskId, string stageId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.ActAsync(workspaceId, taskId, stageId, Actor, "edit", body, ct));

    [HttpPost("tasks/{taskId}/stages/{stageId}/dispatch")]
    public Task<IActionResult> Dispatch(string workspaceId, string taskId, string stageId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.ActAsync(workspaceId, taskId, stageId, Actor, "stage_dispatch", body, ct));

    [HttpPost("tasks/{taskId}/stages/{stageId}/checklist")]
    public Task<IActionResult> Checklist(string workspaceId, string taskId, string stageId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.ActAsync(workspaceId, taskId, stageId, Actor, "stage_update_checklist", body, ct));

    [HttpPost("tasks/{taskId}/stages/{stageId}/deliver")]
    public Task<IActionResult> Deliver(string workspaceId, string taskId, string stageId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.ActAsync(workspaceId, taskId, stageId, Actor, "stage_deliver", body, ct));

    [HttpPost("tasks/{taskId}/stages/{stageId}/decide")]
    public Task<IActionResult> Decide(string workspaceId, string taskId, string stageId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.ActAsync(workspaceId, taskId, stageId, Actor, "stage_decide", body, ct));

    [HttpPost("tasks/{taskId}/stages/{stageId}/rollback")]
    public Task<IActionResult> Rollback(string workspaceId, string taskId, string stageId, [FromBody] StageRequest body, CancellationToken ct) =>
        Run(() => stages.ActAsync(workspaceId, taskId, stageId, Actor, "stage_rollback", body, ct));
}
