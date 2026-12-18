using System.Collections.Concurrent;
using PuddingCode.Runtime;

namespace PuddingPlatform.Services;

/// <summary>
/// 线程安全的工作区项目基路径内存缓存实现（O(1) 无锁读）。
/// </summary>
public sealed class WorkspaceProjectRootCache : IWorkspaceProjectRootCache
{
    private readonly ConcurrentDictionary<string, string?> _entries = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string workspaceId, out string? projectBasePath)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            projectBasePath = null;
            return false;
        }

        return _entries.TryGetValue(workspaceId.Trim(), out projectBasePath);
    }

    public void Set(string workspaceId, string? projectBasePath)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return;

        var normalized = string.IsNullOrWhiteSpace(projectBasePath) ? null : projectBasePath.Trim();
        _entries[workspaceId.Trim()] = normalized;
    }

    public void Remove(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return;

        _entries.TryRemove(workspaceId.Trim(), out _);
    }

    public void ReplaceAll(IReadOnlyDictionary<string, string?> entries)
    {
        _entries.Clear();
        foreach (var (workspaceId, projectBasePath) in entries)
        {
            Set(workspaceId, projectBasePath);
        }
    }
}
