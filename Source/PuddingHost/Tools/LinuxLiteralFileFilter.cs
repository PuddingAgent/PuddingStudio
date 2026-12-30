using PuddingLinuxTools;
using PuddingRuntime.Services.Search;

namespace PuddingAgent.Tools;

/// <summary>Keep the standalone GNU grep adapter independent of the Runtime search port.</summary>
internal sealed class LinuxLiteralFileFilter : ILiteralFileFilter
{
    private readonly LinuxGrep _grep = new();

    public Task<IReadOnlySet<string>?> FindCandidatesAsync(
        IReadOnlyList<string> files, string query, bool caseSensitive, CancellationToken cancellationToken) =>
        _grep.FindCandidatesAsync(files, query, caseSensitive, cancellationToken);
}
