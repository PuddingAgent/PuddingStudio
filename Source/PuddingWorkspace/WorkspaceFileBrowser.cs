using System.Text;
using PuddingWorkspace.Contracts;

namespace PuddingWorkspace;

/// <summary>在一个已授权的根内分页浏览，按现有版本或指定版本引用文本。</summary>
public sealed class WorkspaceFileBrowser(IWorkspaceFileSource source)
{
    public const int MaxPageSize = 200;
    public const int MaxLines = 500;

    public WorkspaceFileTree Tree(string? rootId, string? path, string? filter, int offset, int limit,
        CancellationToken ct = default)
    {
        CheckRoot(rootId);
        var directory = string.IsNullOrEmpty(path) ? "" : Normalize(path);
        if (offset < 0 || offset > int.MaxValue - MaxPageSize || limit is < 1 or > MaxPageSize ||
            filter is { Length: > 128 } || filter?.Any(char.IsControl) == true)
            throw new WorkspaceException(WorkspaceErrorCodes.RequestInvalid, "请检查分页范围和文件名筛选条件");

        var items = new List<WorkspaceFileNode>(limit);
        var skip = offset;
        int? next = null;
        foreach (var child in source.Enumerate(directory, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(filter) && !child.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = directory == "" ? child.Name : directory + "/" + child.Name;
            if (child.Name.Contains('/') || !IsBrowsable(relative)) continue;
            if (skip > 0) { skip--; continue; }
            if (items.Count == limit)
            {
                next = offset + limit;
                break;
            }
            var reference = !child.IsDirectory && child.VersionRef is { } version
                ? FileReference(relative, version) : null;
            items.Add(new(child.Name, relative, child.IsDirectory, child.Size, child.Mtime,
                child.CanPreview, child.CanReadLines, reference));
        }
        return new(source.WorkspaceId, source.RootId, directory, items, next);
    }

    public async Task<WorkspaceFileLines> LinesAsync(string? rootId, string? path,
        int startLine, int endLine, string? versionRef, CancellationToken ct = default)
    {
        CheckRoot(rootId);
        var relative = Normalize(path);
        if (startLine < 1 || endLine < startLine || endLine - startLine >= MaxLines ||
            versionRef is { Length: > 128 } || (versionRef != null && string.IsNullOrWhiteSpace(versionRef)))
            throw new WorkspaceException(WorkspaceErrorCodes.RequestInvalid,
                $"请检查版本和行号，行号从 1 开始，每次最多读取 {MaxLines} 行");

        var text = await source.ReadTextAsync(relative, versionRef, ct).ConfigureAwait(false);
        if (versionRef != null && versionRef != text.VersionRef)
            throw new WorkspaceException(WorkspaceErrorCodes.VersionConflict, "文件已更新，请重新选择引用范围");

        var content = new StringBuilder();
        var count = 0;
        using var reader = new StringReader(text.Content);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            count++;
            if (count < startLine || count > endLine) continue;
            if (count > startLine) content.Append('\n');
            content.Append(line);
        }
        if (startLine > count)
            throw new WorkspaceException(WorkspaceErrorCodes.RangeNotSatisfiable, "起始行超出文件范围，请重新选择");
        var last = Math.Min(endLine, count);
        return new(relative, startLine, last, count, content.ToString(),
            FileReference(relative, text.VersionRef, new(startLine, last)));
    }

    private void CheckRoot(string? rootId)
    {
        WorkspaceFilePolicy.EnsureWorkspaceId(source.WorkspaceId);
        if (rootId != null && rootId != source.RootId)
            throw new WorkspaceException(WorkspaceErrorCodes.VersionConflict, "项目目录已变更，请重新打开文件列表");
    }

    private ResourceRef FileReference(string path, string version, ResourceAnchor? anchor = null) =>
        new(source.WorkspaceId, source.RootId, "file", path, version, anchor);

    private static string Normalize(string? path)
    {
        if (path == null || !IsBrowsable(path))
            throw new WorkspaceException(WorkspaceErrorCodes.PathRejected, "请使用文件列表中的相对路径");
        return path;
    }

    private static bool IsBrowsable(string path)
    {
        if (path.StartsWith('.') || path.Contains("/.", StringComparison.Ordinal)) return false;
        try { WorkspaceFilePolicy.Normalize(path); return true; }
        catch (WorkspaceException) { return false; }
    }
}
