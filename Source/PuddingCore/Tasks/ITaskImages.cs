namespace PuddingCode.Tasks;

/// <summary>Call after authorizing the card or discussion. The workspace and root come from the turn.</summary>
public interface ITaskImages
{
    Task<IReadOnlyList<string>> ReadAsync(string workspace, string? taskId, TaskPostPage? page, CancellationToken ct);
    Task<string> EmbedAsync(string workspace, string? directory, string content, string[] images, CancellationToken ct);
}
