using Microsoft.CodeAnalysis;
using PuddingCodeIndex.Contracts;

namespace PuddingCodeIntelligence.CSharp;

/// <summary>One verified scope. Never retain a workspace, document, syntax tree or compilation.</summary>
internal sealed class ProjectDocumentMap
{
    private readonly CodeWorkspaceDescriptor _scope;
    private readonly string _fingerprint;
    private readonly Dictionary<string, List<string>> _owners = new(StringComparer.OrdinalIgnoreCase);

    private ProjectDocumentMap(CodeWorkspaceDescriptor scope, string fingerprint)
    {
        _scope = scope with { ProjectFilePaths = scope.ProjectFilePaths?.ToArray() };
        _fingerprint = fingerprint;
    }

    public static ProjectDocumentMap? Capture(
        CodeWorkspaceDescriptor scope, string fingerprint, Solution solution, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(fingerprint) || scope.ProjectFilePaths is not { Count: > 0 })
            return null;

        var map = new ProjectDocumentMap(scope, fingerprint);
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            if (project.Language != LanguageNames.CSharp || string.IsNullOrEmpty(project.FilePath))
                continue;
            loaded.Add(project.FilePath);
            foreach (var document in project.Documents)
            {
                if (string.IsNullOrEmpty(document.FilePath))
                    continue;
                if (!map._owners.TryGetValue(document.FilePath, out var owners))
                    map._owners.Add(document.FilePath, owners = []);
                if (!owners.Contains(project.FilePath, StringComparer.OrdinalIgnoreCase))
                    owners.Add(project.FilePath);
            }
        }

        // A partial open cannot establish the full set of owners of linked files.
        return scope.ProjectFilePaths.Where(IsCSharpProject).All(loaded.Contains) ? map : null;
    }

    internal static bool IsCSharpProject(string path) =>
        string.Equals(Path.GetExtension(path), ".csproj", StringComparison.OrdinalIgnoreCase);

    public CodeWorkspaceDescriptor? Narrow(
        CodeWorkspaceDescriptor scope, string fingerprint, IReadOnlyList<string> files)
    {
        // The source coordinator hashes .csproj, .props, .targets and solution inputs for this scope.
        if (_fingerprint != fingerprint || _scope.WorkspaceId != scope.WorkspaceId
            || _scope.ProjectId != scope.ProjectId || _scope.ProjectPath != scope.ProjectPath
            || _scope.SolutionPath != scope.SolutionPath
            || !_scope.ProjectFilePaths!.SequenceEqual(scope.ProjectFilePaths ?? [], StringComparer.OrdinalIgnoreCase))
            return null;

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            if (!_owners.TryGetValue(path, out var owners))
                return null;
            selected.UnionWith(owners);
        }
        // Preserve project order and every owner. MSBuildWorkspace loads project references.
        var projects = _scope.ProjectFilePaths!.Where(selected.Contains).ToArray();
        return projects.Length == selected.Count && projects.Length > 0
            ? scope with { SolutionPath = null, ProjectFilePaths = projects }
            : null;
    }

    public bool StillOwns(Solution solution, IReadOnlyList<string> files)
    {
        foreach (var path in files)
        {
            var loaded = solution.GetDocumentIdsWithFilePath(path)
                .Select(id => solution.GetProject(id.ProjectId)?.FilePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!_owners[path].All(loaded.Contains))
                return false;
        }
        return true;
    }
}
