using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Platform;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

[Authorize]
[ApiController]
[Route("api/me/questions")]
public sealed class AgentUserQuestionsController(IAgentUserQuestionStore store, AgentUserQuestionService service) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? workspaceId, [FromQuery] string status = "pending",
        CancellationToken ct = default)
    {
        if (ChatOwner.Authenticated(User) is not { } user) return Unauthorized();
        if (status is not ("pending" or "answered" or "expired" or "cancelled"))
            return BadRequest(new { message = "请选择待回答、已回答、已过期或已取消的问题。" });
        return Ok(await store.ListAsync(user, workspaceId, status, ct));
    }

    [HttpGet("{questionId}")]
    public async Task<IActionResult> Get(string questionId, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } user) return Unauthorized();
        var item = await store.GetAsync(user, questionId, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{questionId}/answer")]
    [RequestSizeLimit(131072)]
    public async Task<IActionResult> Answer(string questionId, [FromBody] QuestionAnswerRequest answer, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } user) return Unauthorized();
        // Display hint only. Neither header grants access or supplies the route.
        var client = Request.Headers.ContainsKey("X-Device-Id") || Request.Headers["X-Client-Type"] == "mobile"
            ? "mobile" : "web";
        try
        {
            var (receipt, conflict) = await service.AnswerAsync(user, questionId, client, answer, ct);
            if (conflict is not null) return Conflict(conflict);
            return receipt is null ? NotFound() : Ok(receipt);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (QuestionAgentUnavailableException)
        {
            return StatusCode(503, new { message = "智能体暂时无法接收回复，请恢复智能体后重试。" });
        }
    }
}
