namespace PuddingFullTextIndex.Contracts;

/// <summary>A null body removes a message. Revisions increase within a workspace.</summary>
public sealed record MessageIndexChange(long Revision, long Id, long CreatedAt, string? Body);

/// <summary>Workspace message search. The source provides current rows changed since the committed revision.</summary>
public interface IMessageFullTextIndex
{
    Task<IReadOnlyList<long>> SearchMessagesAsync(
        string workspaceId, string query, long from, long until, int limit,
        Func<long, CancellationToken, IAsyncEnumerable<MessageIndexChange>> changes,
        CancellationToken ct);
}
