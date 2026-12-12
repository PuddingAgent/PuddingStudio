using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pudding.Api.Contracts;
using PuddingAgentConfiguration.Contracts;
using PuddingRuntime.Services.Skills;

namespace PuddingHost.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin")]
[Route("api/admin/resident-skills/{workspaceId}/{agentId}")]
public sealed class ResidentSkillsController(IAgentConfigurationStore agents,
    AgentSkillFileService files) : ControllerBase
{
    private async Task<bool> ExistsAsync(string workspaceId, string agentId, CancellationToken ct)
    {
        // Studio lists file-backed agents. Validate both the workspace reference
        // and the instance manifest through the same authoritative store.
        var agent = new AgentRef(workspaceId, agentId);
        try
        {
            return (await agents.ReadAsync(agent, ct)).Snapshot.Agent == agent;
        }
        catch (ConfigurationApiException ex) when (ex.Code is "resource.not_found" or "request.invalid")
        {
            return false;
        }
    }

    [HttpGet]
    public async Task<IActionResult> List(string workspaceId, string agentId, CancellationToken ct)
    {
        if (!await ExistsAsync(workspaceId, agentId, ct)) return NotFound();
        var index = await files.GetIndexAsync(agentId, ct);
        return Ok(new
        {
            limit = AgentSkillFileService.MaxStarredSkills,
            skills = index.Skills.Where(s => s.Enabled || s.Starred).Select(s => new
            {
                s.SkillId, s.Name, s.Enabled, s.Starred,
                summary = s.Summary.Length <= 180 ? s.Summary : s.Summary[..180] + "…"
            })
        });
    }

    public sealed record ResidentSkillStarRequest(bool Starred);

    [HttpPut("{skillId}")]
    public async Task<IActionResult> ChangeStar(string workspaceId, string agentId, string skillId,
        [FromBody] ResidentSkillStarRequest change, CancellationToken ct)
    {
        if (!await ExistsAsync(workspaceId, agentId, ct)) return NotFound();
        try
        {
            var updated = await files.SetStarredAsync(agentId, skillId, change.Starred, ct);
            return Ok(new { updated.Manifest.SkillId, updated.Manifest.Starred });
        }
        catch (ArgumentException) { return BadRequest(); }
        catch (DirectoryNotFoundException) { return NotFound(); }
        catch (InvalidOperationException) { return Conflict(); }
    }
}
