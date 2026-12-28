using System.Collections.Immutable;

namespace PuddingPlatform.Services.Scheduling;

// Resolve execution capabilities without changing the task type used by explicit routes and pipeline triggers.
internal static class TaskExecutionTypes
{
    internal static readonly ImmutableArray<string> Implementation =
        ["implementation", "coding", "feature", "bugfix", "defect", "security", "improvement", "refactor"];

    internal static string Canonical(string normalized) =>
        Implementation.Contains(normalized) ? "implementation" : normalized switch
        {
            "design" => "research",
            "docs" => "documentation",
            _ => normalized
        };
}
