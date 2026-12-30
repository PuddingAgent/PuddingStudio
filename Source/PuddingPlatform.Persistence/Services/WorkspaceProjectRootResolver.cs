using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

/// <summary>
/// 工作区项目基路径解析器：优先返回工作区配置的 <c>ProjectBasePath</c>，
/// 未配置时回退到 <see cref="PuddingDataPaths.WorkspaceRoot(string)"/>。
/// <para>
/// 架构不变量：<see cref="PuddingDataPaths.WorkspaceRoot(string)"/> 始终固定指向平台托管数据目录，
/// 本解析器只决定工作区项目工作根，不覆写托管数据目录。
/// </para>
/// </summary>
public sealed class WorkspaceProjectRootResolver : IWorkspaceProjectRootResolver
{
    private readonly PuddingDataPaths _dataPaths;
    private readonly IWorkspaceProjectRootCache _cache;
    private readonly IServiceScopeFactory? _scopeFactory;

    public WorkspaceProjectRootResolver(
        PuddingDataPaths dataPaths,
        IWorkspaceProjectRootCache cache,
        IServiceScopeFactory? scopeFactory = null)
    {
        _dataPaths = dataPaths ?? throw new ArgumentNullException(nameof(dataPaths));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _scopeFactory = scopeFactory;
    }

    public string ResolveProjectRoot(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            throw new ArgumentException("Workspace identifier cannot be empty.", nameof(workspaceId));

        if (workspaceId.Contains('/') || workspaceId.Contains('\\') || workspaceId.EndsWith('.') ||
            workspaceId.EndsWith(' ') || workspaceId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Expected a single workspace identifier.", nameof(workspaceId));

        var configured = TryGetConfiguredProjectBasePath(workspaceId);
        return !string.IsNullOrWhiteSpace(configured)
            ? configured
            : _dataPaths.WorkspaceRoot(workspaceId);
    }

    public string? TryGetConfiguredProjectBasePath(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return null;

        var key = workspaceId.Trim();
        if (_cache.TryGet(key, out var cached))
            return string.IsNullOrWhiteSpace(cached) ? null : cached;

        if (_scopeFactory is null)
            return null;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<PlatformDbContext>();
            if (db is null)
                return null;

            var row = db.Workspaces
                .AsNoTracking()
                .Where(w => w.WorkspaceId == key)
                .Select(w => new { w.ProjectBasePath })
                .FirstOrDefault();

            if (row is not null)
            {
                var normalized = string.IsNullOrWhiteSpace(row.ProjectBasePath) ? null : row.ProjectBasePath.Trim();
                _cache.Set(key, normalized);
                return normalized;
            }
        }
        catch
        {
            // 若数据库尚未就绪，安全回退到默认托管目录，不阻断只读查询。
        }

        return null;
    }
}
