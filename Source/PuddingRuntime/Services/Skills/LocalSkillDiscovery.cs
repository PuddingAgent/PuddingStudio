namespace PuddingRuntime.Services.Skills;

/// <summary>Only the calling agent's enabled index is searchable. Do not open skill bodies here.</summary>
internal static class LocalSkillDiscovery
{
    internal static string Brief(string? value, int max = 80)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim().ReplaceLineEndings(" ");
        if (text.Length <= max) return text;
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)] + "…";
    }

    internal static IEnumerable<AgentSkillIndexEntry> Search(
        IEnumerable<AgentSkillIndexEntry> skills, string query)
    {
        var terms = query.Split([' ', ',', '，', '、', '\t', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        int Score(AgentSkillIndexEntry s) => terms.Sum(t =>
            s.SkillId.Equals(t, StringComparison.OrdinalIgnoreCase) ? 1000 :
            s.Name.Equals(t, StringComparison.OrdinalIgnoreCase) ? 500 :
            s.SkillId.Contains(t, StringComparison.OrdinalIgnoreCase) || s.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ? 20 :
            s.Keywords.Concat(s.Tags).Any(k => k.Contains(t, StringComparison.OrdinalIgnoreCase)) ? 10 :
            s.Summary.Contains(t, StringComparison.OrdinalIgnoreCase) || s.Description?.Contains(t, StringComparison.OrdinalIgnoreCase) == true ? 2 : 0);
        return skills.Where(s => s.Enabled).Select(s => (Skill: s, Score: Score(s)))
            .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score)
            .ThenByDescending(hit => hit.Skill.Starred).ThenBy(hit => hit.Skill.SkillId, StringComparer.OrdinalIgnoreCase)
            .Take(8).Select(hit => hit.Skill);
    }
}
