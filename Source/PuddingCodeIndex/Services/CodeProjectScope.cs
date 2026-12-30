using PuddingCodeIndex.Contracts;
namespace PuddingCodeIndex.Services;

/// <summary>Shared scope selection for symbol queries and summaries.</summary>
public static class CodeProjectScope
{
    /// <summary>
    /// Resolve and ensure project scope. Auto-detects and registers when no
    /// existing scope matches.
    /// </summary>
    public static async Task<string?> ResolveAndEnsureProjectIdAsync(
        ICodeIndexScopeResolver? resolver,
        string workspaceId,
        string? projectId,
        string? filePath,
        string? scopePath,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
            return projectId.Trim();

        if (resolver is null)
            return null;

        // When no hints are given, don't fall back to process working directory.
        // code_symbol_search will search all projects; other tools report "required".
        if (string.IsNullOrWhiteSpace(filePath) && string.IsNullOrWhiteSpace(scopePath))
            return null;

        var resolution = await resolver.ResolveAndEnsureAsync(
            workspaceId, filePath, scopePath, cancellationToken: ct).ConfigureAwait(false);

        return resolution.Scope?.ScopeId;
    }
}
