namespace PuddingWorkspace.Contracts;

/// <summary>绑定单个已授权根的只读适配器。实现负责链接、文件类型、大小和读前读后版本校验。</summary>
public interface IWorkspaceFileSource
{
    string WorkspaceId { get; }
    string RootId { get; }
    IEnumerable<WorkspaceChild> Enumerate(string directory, CancellationToken ct);
    Task<WorkspaceText> ReadTextAsync(string path, string? versionRef, CancellationToken ct);
}

public sealed record WorkspaceChild(string Name, bool IsDirectory, long? Size, DateTimeOffset Mtime,
    bool CanPreview, bool CanReadLines, string? VersionRef);

public sealed record WorkspaceText(string Content, string VersionRef);

public sealed record WorkspaceFileNode(string Name, string Path, bool IsDirectory, long? Size,
    DateTimeOffset Mtime, bool CanPreview, bool CanReadLines, ResourceRef? ResourceRef)
{
    public string? VersionRef => ResourceRef?.VersionRef;
}

public sealed record WorkspaceFileTree(string WorkspaceId, string RootId, string Path,
    IReadOnlyList<WorkspaceFileNode> Items, int? NextOffset);

public sealed record WorkspaceFileLines(string Path, int StartLine, int EndLine,
    int TotalLines, string Content, ResourceRef ResourceRef)
{
    public string VersionRef => ResourceRef.VersionRef;
}
