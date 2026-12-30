namespace PuddingCode.Abstractions;

public interface IAgentLibraryProvider
{
    Task<LibraryRecord> AgentLibraryAsync(string workspaceId, string agent, CancellationToken ct);
}

public interface IDreamRevision
{
    long Revision { get; }
}

public sealed record PendingChapter(string ChapterId, string Content);

public interface IMemoryIndexSource
{
    Task<string> GetDatasetIdentityAsync(CancellationToken ct);
    Task<List<string>> IndexedMessageIdsAsync(List<string> ids, CancellationToken ct);
    Task<List<PendingChapter>> PendingChaptersAsync(CancellationToken ct);
}
