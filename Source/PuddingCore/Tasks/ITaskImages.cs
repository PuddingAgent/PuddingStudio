namespace PuddingCode.Tasks;

public sealed record TaskImageFields(string? Description, string? AcceptanceCriteria);

/// <summary>Always retain the original artifact id, even when delivering a smaller preview.</summary>
public sealed record TaskImageInfo(string ArtifactId, string? CommentId, string? MimeType, long? SizeBytes);
public sealed record TaskImageFrame(TaskImageInfo Source, string FrameId);
public sealed record TaskImageBatch(IReadOnlyList<TaskImageFrame> Attached, IReadOnlyList<TaskImageInfo> Omitted,
    string? Notice);

/// <summary>Call after authorizing the card or discussion. The workspace and root come from the turn.</summary>
public interface ITaskImages
{
    Task<TaskImageBatch> ReadAsync(string workspace, string? taskId, TaskPostPage? page, CancellationToken ct,
        bool includeRecent = true, string? artifactId = null, bool supportsVision = true,
        IReadOnlyList<string>? existing = null);
    Task CheckPostAsync(string workspace, string agent, string taskId, ActiveTaskRuntimeContext? active,
        bool manager, CancellationToken ct);
    Task<string> EmbedAsync(string workspace, string? directory, string content, string[] images, CancellationToken ct);
    Task<TaskImageFields> EmbedAsync(string workspace, string? directory, TaskImageFields fields, string[] images, CancellationToken ct);
}
