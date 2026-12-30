using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    [HttpGet("{taskId}/checklist/steps")]
    public Task<IActionResult> EvidenceSteps(string workspaceId, string taskId, CancellationToken ct = default) =>
        EvidenceCommand(workspaceId, taskId, "checklist_get", new(), ct);

    // The unconstrained {itemId} route still edits ordinary acceptance items.
    [HttpPatch("{taskId}/checklist/{stepKey:regex(^(triage_approved|research|plan_and_test_spec|implement_and_self_test|independent_verify|merge|archive_and_close)$)}")]
    [RequireWorkspaceCapability(WorkspaceCapability.TaskWrite)]
    public Task<IActionResult> UpdateStep(string workspaceId, string taskId, string stepKey,
        [FromBody] TaskEvidenceInput input, CancellationToken ct = default) =>
        EvidenceCommand(workspaceId, taskId, "checklist_update", input with { StepKey = stepKey }, ct);

    [HttpPost("{taskId}/request-review")]
    [RequireWorkspaceCapability(WorkspaceCapability.TaskWrite)]
    public Task<IActionResult> RequestReview(string workspaceId, string taskId, [FromBody] TaskEvidenceInput input,
        CancellationToken ct = default) => EvidenceCommand(workspaceId, taskId, "request_review", input, ct);

    [HttpPost("{taskId}/verify-signoff")]
    [RequireWorkspaceCapability(WorkspaceCapability.QaVerify)]
    public Task<IActionResult> VerifySignoff(string workspaceId, string taskId, [FromBody] TaskEvidenceInput input,
        CancellationToken ct = default) => EvidenceCommand(workspaceId, taskId, "verify_signoff", input, ct);

    private async Task<IActionResult> EvidenceCommand(string ws, string id, string action,
        TaskEvidenceInput input, CancellationToken ct)
    {
        try { return Ok(await _commands.EvidenceAsync(ws, id, ResolveAuthorId(), false, action, input, ct)); }
        catch (TaskStoreException ex) { return ToError(ex); }
    }
}
