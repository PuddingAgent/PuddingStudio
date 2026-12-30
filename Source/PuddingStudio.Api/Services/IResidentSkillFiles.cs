namespace PuddingHost.Controllers;

public sealed record ResidentSkill(string SkillId, string Name, bool Enabled, bool Starred, string Summary);
public sealed record ResidentSkillStar(string SkillId, bool Starred);

public interface IResidentSkillFiles
{
    int Limit { get; }
    Task<IReadOnlyList<ResidentSkill>> GetIndexAsync(string agentId, CancellationToken ct);
    Task<ResidentSkillStar> SetStarredAsync(string agentId, string skillId, bool starred, CancellationToken ct);
}
