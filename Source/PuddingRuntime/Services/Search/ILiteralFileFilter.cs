namespace PuddingRuntime.Services.Search;

/// <summary>Accept only files admitted by the caller. Null means the managed scan must handle the batch.</summary>
public interface ILiteralFileFilter
{
    Task<IReadOnlySet<string>?> FindCandidatesAsync(
        IReadOnlyList<string> files, string query, bool caseSensitive, CancellationToken cancellationToken);
}
