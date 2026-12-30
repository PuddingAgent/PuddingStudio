using PuddingCode.Tools;

namespace PuddingCode.Tasks;

public sealed record PublishArtifactArgs
{
    [ToolParam("当前工作目录内的相对文件路径，例如 dist/app.apk。")]
    public required string Path { get; init; }

    [ToolParam("目标平台：android、windows、macos、ios、web、report 或 other。")]
    public string? Platform { get; init; }

    [ToolParam("构建版本号。")]
    public string? Version { get; init; }

    [ToolParam("选填，加入当前工作区的未发布版本。")]
    public string? ReleaseId { get; init; }

    [ToolParam("已绑定任务时自动填充。私信认领后传本轮认领的完整任务 ID。")]
    public string? TaskId { get; init; }
}

public sealed record PublishedArtifact(string ArtifactId, string TaskId, string? ReleaseId, string Name,
    string? CommitSha, long SizeBytes, string Sha256, string DownloadUrl);

/// <summary>Caller identity, checkout and assignment come exclusively from the live execution.</summary>
public interface ITaskArtifactPublisher
{
    Task<PublishedArtifact> PublishAsync(string workspace, string agent, string task, string assignment,
        string directory, PublishArtifactArgs args, CancellationToken ct);
}
