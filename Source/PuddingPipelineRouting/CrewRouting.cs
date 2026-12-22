using PuddingPipelineDsl;

namespace PuddingPipelineRouting;

public sealed record CrewCandidate(string Id, string Role, string Driver, bool Available, bool FromParent = false);

public static class CrewRouting
{
    public static bool InScope(string task, string? parent, string? bound) =>
        !string.IsNullOrWhiteSpace(bound) && (bound == task || bound == parent);

    // The caller supplies a task-scoped roster and fences the result in the dispatch transaction.
    public static CrewCandidate? Select(PipelineExecutorPool pool, IEnumerable<CrewCandidate> roster,
        IReadOnlyCollection<string> excluded) => !pool.IsValid ? null : roster
        .Where(m => m.Available && m.Role == pool.RoleTag && !string.IsNullOrWhiteSpace(m.Id) &&
            m.Driver is "codex" or "antigravity" or "dsh" or "builtin" && !excluded.Contains(m.Id))
        .OrderBy(m => m.FromParent).ThenBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
}
