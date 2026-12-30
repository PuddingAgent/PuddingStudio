using PuddingHost.Controllers;
using PuddingRuntime.Services.Skills;

namespace PuddingAgent.Services;

internal sealed class ResidentSkillFiles(AgentSkillFileService files) : IResidentSkillFiles
{
    public int Limit => AgentSkillFileService.MaxStarredSkills;

    public async Task<IReadOnlyList<ResidentSkill>> GetIndexAsync(string agentId, CancellationToken ct)
    {
        var index = await files.GetIndexAsync(agentId, ct);
        return index.Skills.Select(s => new ResidentSkill(s.SkillId, s.Name, s.Enabled, s.Starred, s.Summary)).ToArray();
    }

    public async Task<ResidentSkillStar> SetStarredAsync(string agentId, string skillId, bool starred, CancellationToken ct)
    {
        var updated = await files.SetStarredAsync(agentId, skillId, starred, ct);
        return new ResidentSkillStar(updated.Manifest.SkillId, updated.Manifest.Starred);
    }
}
