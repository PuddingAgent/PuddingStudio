using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

using Microsoft.Extensions.Logging;

using PuddingCodeIntelligence.Contracts;
using PuddingCodeIndex.Contracts;

namespace PuddingCodeIntelligence.CSharp;

/// <summary>
/// Bootstraps a Roslyn <see cref="MSBuildWorkspace"/>, registers the MSBuild
/// locator once per process, and loads solutions or individual projects.
/// </summary>
internal sealed class RoslynWorkspaceBootstrapper
{
    private static readonly object Lock = new();
    private static bool _msbuildRegistered;

    private readonly ILogger _logger;

    public RoslynWorkspaceBootstrapper(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Opens the workspace described by <paramref name="descriptor"/>.
    /// Tries .sln first, then .slnx, then falls back to enumerating .csproj.
    /// </summary>
    public async Task<Microsoft.CodeAnalysis.Workspace> OpenWorkspaceAsync(
        CodeWorkspaceDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        EnsureMsBuildRegistered();

        var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(OnWorkspaceFailed);

        try
        {
            var solution = await TryOpenSolutionAsync(workspace, descriptor, cancellationToken).ConfigureAwait(false);
            if (solution is not null)
                return workspace;

            return await OpenProjectsAsync(workspace, descriptor, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private void EnsureMsBuildRegistered()
    {
        if (_msbuildRegistered)
            return;

        lock (Lock)
        {
            if (_msbuildRegistered)
                return;

            if (!MSBuildLocator.IsRegistered)
                RegisterMsBuild();

            _msbuildRegistered = true;
        }
    }

    /// <summary>
    /// 注册 MSBuild。先走 <see cref="MSBuildLocator.RegisterDefaults()"/>——它只挑「版本不高于当前运行时」的 SDK；
    /// 一个都挑不到时（实测 2026-12-18 14:10 装 .NET 11 SDK 11.0.101 后，跑在 .NET 10 的宿主只剩这一个 SDK，
    /// 日志每 30 分钟报 <c>No instances of MSBuild could be detected</c>），
    /// 放开运行时版本限制只从已装 .NET SDK 里重挑并取最高版本——实测该组合的 MSBuildWorkspace 能正常打开项目。
    /// </summary>
    private void RegisterMsBuild()
    {
        try
        {
            MSBuildLocator.RegisterDefaults();
        }
        catch (InvalidOperationException)
        {
            var fallback = SelectHighestVersion(
                MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
                {
                    DiscoveryTypes = DiscoveryType.DotNetSdk,
                    AllowAllRuntimeVersions = true,
                }));
            if (fallback is null)
                throw;

            MSBuildLocator.RegisterInstance(fallback);
            _logger.LogInformation(
                "MSBuildLocator: RegisterDefaults found no SDK compatible with runtime {Runtime}; " +
                "registered SDK {Version} ({Path}) with AllowAllRuntimeVersions",
                Environment.Version, fallback.Version, fallback.MSBuildPath);
        }
    }

    /// <summary>回退注册时从候选实例里取版本最高者（空集返回 null）。</summary>
    internal static VisualStudioInstance? SelectHighestVersion(IEnumerable<VisualStudioInstance> instances)
        => MaxByVersion(instances, instance => instance.Version);

    /// <summary>按版本取最高者；拆出来是为了让单测能构造假实例（<see cref="VisualStudioInstance"/> 没有公开构造器）。</summary>
    internal static T? MaxByVersion<T>(IEnumerable<T> items, Func<T, Version> versionOf) where T : class
        => items.MaxBy(versionOf);

    private async Task<Solution?> TryOpenSolutionAsync(
        MSBuildWorkspace workspace,
        CodeWorkspaceDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        if (descriptor.SolutionPath is { Length: > 0 })
        {
            try
            {
                _logger.LogInformation("Opening solution: {SolutionPath}", descriptor.SolutionPath);
                return await workspace.OpenSolutionAsync(descriptor.SolutionPath, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to open solution {SolutionPath}", descriptor.SolutionPath);
            }
        }

        if (descriptor.ProjectFilePaths is { Count: > 0 })
        {
            var slnx = descriptor.ProjectFilePaths.FirstOrDefault(
                p => string.Equals(Path.GetExtension(p), ".slnx", StringComparison.OrdinalIgnoreCase));
            if (slnx is not null)
            {
                try
                {
                    _logger.LogInformation("Opening .slnx: {SlnxPath}", slnx);
                    return await workspace.OpenSolutionAsync(slnx, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Failed to open .slnx {SlnxPath}; will fall back to .csproj enumeration", slnx);
                }
            }
        }

        return null;
    }

    private async Task<Microsoft.CodeAnalysis.Workspace> OpenProjectsAsync(
        MSBuildWorkspace workspace,
        CodeWorkspaceDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var csprojFiles = descriptor.ProjectFilePaths is { Count: > 0 }
            ? descriptor.ProjectFilePaths
                .Where(p => string.Equals(Path.GetExtension(p), ".csproj", StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : [];

        if (csprojFiles.Length == 0)
        {
            _logger.LogWarning("No .csproj files found to index in {ProjectPath}", descriptor.ProjectPath);
            return workspace;
        }

        // MSBuild 会把被引用项目作为依赖一并装载：按列表逐个显式打开时，
        // 后出现的被引用项目已经在工作区里，OpenProjectAsync 必定抛 ArgumentException，
        // 而那份 MSBuild 评估是纯浪费（读整套引用程序集 + 重新求值）。
        // 先在候选里去掉重复项、再剔除已装载项，只对真正缺的项目调用。
        var planner = new ProjectOpenPlanner();
        planner.MarkLoaded(workspace.CurrentSolution.Projects.Select(project => project.FilePath));
        var attempted = 0;
        foreach (var csproj in planner.PlanOpenOrder(csprojFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempted++;
            var before = workspace.CurrentSolution;
            try
            {
                _logger.LogInformation("Opening project: {ProjectPath}", csproj);
                await workspace.OpenProjectAsync(csproj, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to open project {ProjectPath}", csproj);
            }

            // 一个项目可同时装入多个依赖。即使打开失败，也要识别已装入的部分。
            var after = workspace.CurrentSolution;
            if (after != before)
                planner.MarkLoaded(after.GetChanges(before).GetAddedProjects().Select(project => project.FilePath));
        }

        if (attempted < csprojFiles.Length)
            _logger.LogInformation(
                "Skipping {Skipped} of {Total} project(s) already present in the workspace (loaded as dependencies or listed twice).",
                csprojFiles.Length - attempted, csprojFiles.Length);

        return workspace;
    }

    private void OnWorkspaceFailed(WorkspaceDiagnosticEventArgs e)
    {
        var level = e.Diagnostic.Kind switch
        {
            WorkspaceDiagnosticKind.Failure => LogLevel.Warning,
            _ => LogLevel.Information,
        };

        _logger.Log(level, "Roslyn workspace diagnostic: {Message}", e.Diagnostic.Message);
    }
}
