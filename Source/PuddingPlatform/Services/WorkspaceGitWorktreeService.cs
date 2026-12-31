using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingGit;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services;

public sealed record WorktreeProtectDetail(string Code, string Message);

public sealed record WorktreeOverviewItem(
    string WorktreeId,
    string Name,
    string Kind,
    bool IsMain,
    string? Branch,
    string Head,
    bool Detached,
    bool Locked,
    bool Prunable,
    string LifecycleState,
    string StatusCategory,
    bool Reclaimable,
    bool Occupied,
    bool? Dirty,
    int DirtyCount,
    int IgnoredCount,
    bool HasNestedRepository,
    bool? MergedIntoDefault,
    string? TaskId,
    string? TaskDisplayKey,
    string? Title,
    string? AssignmentId,
    string? AgentId,
    string? BaseCommit,
    string? Purpose,
    string RegistrationState,
    string? CreatedAtUtc,
    string? LastUsedAtUtc,
    long? EstimatedBytes,
    string[] ProtectReasons,
    WorktreeProtectDetail[] ProtectDetails,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorktreePath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConfirmToken = null);

public sealed record WorktreePreviewRow(string WorktreeId, string Name, string? Branch, string Head);

public sealed record WorktreeListResult(
    IReadOnlyList<WorktreeOverviewItem> Items,
    bool Truncated,
    string Scope,
    string? DefaultBranch)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorktreePreviewRow[]? Preview { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Stale { get; init; }
}

public sealed record WorktreeReclaimPreviewResult(
    IReadOnlyList<WorktreeOverviewItem> Items,
    int ReclaimableCount,
    int BlockedCount,
    long TotalEstimatedBytes,
    string ExpiresAtUtc);

public sealed record WorktreeCreateRequest(
    string RootId,
    string Name,
    string Branch,
    bool CreateBranch = false,
    string? BaseRef = null,
    string? Purpose = null,
    string? TaskId = null);

public sealed record WorktreeReclaimPreviewRequest(
    string RootId,
    string[]? WorktreeIds = null,
    bool IncludeBuildOutputs = false,
    int IdleDays = 0);

public sealed record WorktreeReleaseRequest(
    string RootId,
    bool Accepted = false);

public sealed record WorktreeRemoveResult(
    bool Removed,
    string WorktreeId,
    string? Branch,
    bool BranchPreserved);

internal enum WorktreeAuthStatus
{
    Authorized,
    WorkspaceDenied,
    ReadDenied,
    ManageDenied
}

internal sealed record WorktreeAuthResult(WorktreeAuthStatus Status, GitWorkspace? Workspace);

public sealed class WorktreeOperationException(
    int statusCode,
    string code,
    string message,
    IReadOnlyList<WorktreeProtectDetail>? details = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public IReadOnlyList<WorktreeProtectDetail> Details { get; } = details ?? [];
}

/// <summary>
/// Full worktree inventory aggregation (main + task-managed + #449 registered + unregistered),
/// controlled creation, two-step reclaim preview, and safe removal enforcing the 8 red lines.
/// Shares .git/pudding-lifecycle.lock and pudding-lifecycle.json with Tools/Dev/worktree.py.
/// </summary>
public sealed class WorkspaceGitWorktreeService(
    PlatformDbContext db,
    PuddingDataPaths paths,
    WorkspacePathValidator validator,
    TaskCrewWorktrees trees,
    ILogger<WorkspaceGitWorktreeService> logger)
{
    public const string ReadPermission = WorkspaceGitReader.ReadPermission;
    public const string PhysicalPermission = WorkspaceGitReader.PhysicalPermission;
    public const string ManagePermission = "ws:git.manage";

    private static readonly TimeSpan ConfirmTokenTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProcessLockTimeout = TimeSpan.FromSeconds(10);

    private static readonly Regex SafeWorktreeNamePattern = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<WorkspaceTaskStatus> ActiveTaskStatuses =
    [
        WorkspaceTaskStatus.Reserved,
        WorkspaceTaskStatus.Assigned,
        WorkspaceTaskStatus.InProgress,
        WorkspaceTaskStatus.Blocked,
        WorkspaceTaskStatus.NeedsReview
    ];

    private sealed class RepoGate
    {
        public readonly SemaphoreSlim Mutex = new(1, 1);
        public int Users;
    }

    private sealed record ReclaimConfirmation(
        string Token,
        string WorkspaceId,
        string RootId,
        string WorktreeId,
        string Directory,
        string Head,
        string? Branch,
        bool IncludeBuildOutputs,
        int IdleDays,
        string Actor,
        DateTimeOffset ExpiresAtUtc);

    private sealed record TaskOwnerRow(
        string TaskId,
        string DisplayKey,
        string Title,
        WorkspaceTaskStatus TaskStatus,
        string AssignmentId,
        string? AgentId,
        bool Occupied,
        string? StageKind = null);

    private sealed record TaskManagedMatch(
        string TaskId,
        string DisplayKey,
        string Title,
        WorkspaceTaskStatus TaskStatus,
        string AssignmentId,
        string? AgentId,
        string BaseCommit,
        bool Occupied,
        string OwnerKey,
        string LeaseId);

    private sealed record EvaluatedTree(
        WorktreeOverviewItem Item,
        string Directory,
        TaskManagedMatch? TaskMatch,
        GitLifecycle? Lifecycle);

    private static readonly Dictionary<string, RepoGate> RepoGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, ReclaimConfirmation> Confirmations =
        new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, byte> AdditionalProtectedRoots =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Registers an extra protected host/application root directory (e.g. DesktopHome or test host root).</summary>
    public static IDisposable RegisterProtectedHostDirectory(string directory)
    {
        var normalized = NormalizeFullPath(directory);
        AdditionalProtectedRoots[normalized] = 0;
        return new ProtectedDirectoryRegistration(normalized);
    }

    private sealed class ProtectedDirectoryRegistration(string normalized) : IDisposable
    {
        public void Dispose() => AdditionalProtectedRoots.TryRemove(normalized, out _);
    }

    internal async Task<WorktreeAuthResult> AuthorizeAsync(
        string workspaceId,
        string actor,
        WorkspaceAccessPolicy minPolicy,
        bool requireManage,
        CancellationToken ct)
    {
        if (!DeliverablePathResolver.ValidSegment(workspaceId))
            return new(WorktreeAuthStatus.WorkspaceDenied, null);

        var type = await WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, actor, minPolicy, ct);
        if (type == null)
            return new(WorktreeAuthStatus.WorkspaceDenied, null);

        bool read = type == UserType.Admin;
        bool physical = read;
        bool manage = read;

        if (!read)
        {
            var permissions = await db.AppUserRoles.AsNoTracking()
                .Where(r => r.User.UserId == actor && r.User.IsEnabled)
                .Select(r => r.Role.PermissionsJson)
                .ToListAsync(ct);

            foreach (var json in permissions)
            {
                try
                {
                    var codes = JsonSerializer.Deserialize<string[]>(json) ?? [];
                    read |= codes.Contains(ReadPermission);
                    physical |= codes.Contains(PhysicalPermission);
                    manage |= codes.Contains(ManagePermission);
                }
                catch (JsonException) { }
            }
        }

        if (requireManage && !manage)
            return new(WorktreeAuthStatus.ManageDenied, null);
        if (!requireManage && !read)
            return new(WorktreeAuthStatus.ReadDenied, null);

        var workspace = await WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, actor, minPolicy)
            .Where(w => w.WorkspaceId == workspaceId && w.IsEnabled)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
            .SingleOrDefaultAsync(ct);
        if (workspace == null)
            return new(WorktreeAuthStatus.WorkspaceDenied, null);

        var managed = string.IsNullOrWhiteSpace(workspace.ProjectBasePath);
        var root = managed
            ? paths.WorkspaceRoot(workspace.WorkspaceId)
            : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(workspace.ProjectBasePath, validator);
        if (root == null || !DocumentPreviewPathPolicy.IsRegularPath(root, true, out _))
            throw new DirectoryNotFoundException();

        var resolved = new GitWorkspace(
            workspaceId,
            root,
            WorkspaceFileBrowserFactory.ComputeRootId(workspaceId, root),
            managed,
            physical);
        return new(WorktreeAuthStatus.Authorized, resolved);
    }

    // Only the GET projection can be cached. Reclaim preview and mutations always inspect live.
    private static readonly MemoryCache Snapshots = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private const int InspectionConcurrency = 6;
    private static readonly SemaphoreSlim InspectionSlots = new(InspectionConcurrency);
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(3);

    private sealed record ListKey(GitWorkspace Workspace, string Actor, string Scope, bool IncludeBuildOutputs, int IdleDays);
    private sealed record Snapshot(long Timestamp, WorktreeListResult Result, IReadOnlyList<GitWorktree> Trees,
        GitBranch? Default, Dictionary<string, TaskManagedMatch> Matches, IReadOnlyList<string> Protected);

    internal static void InvalidateLists(string project) => Snapshots.Remove(project);

    private static WorktreeOverviewItem Stale(WorktreeOverviewItem item) => item with
    {
        Reclaimable = false, StatusCategory = "protected", LifecycleState = "orphan",
        RegistrationState = "unknown", ConfirmToken = null,
        ProtectReasons = ["refresh_failed"],
        ProtectDetails = [new("refresh_failed", "刷新失败，显示上次结果。请刷新后再操作。")]
    };

    internal async Task<WorktreeListResult?> ListAsync(
        GitWorkspace ws,
        string actor,
        string scope,
        bool summary,
        bool includeBuildOutputs,
        int idleDays,
        CancellationToken ct)
    {
        if (scope is not ("all" or "managed"))
            throw new WorktreeOperationException(400, "invalid_git_argument", "scope 仅支持 all 或 managed。");
        if (idleDays is < 0 or > 3650)
            throw new WorktreeOperationException(400, "invalid_git_argument", "idleDays 必须是非负整数。");

        // A write retires the whole project generation, including in-flight reads.
        var generation = Snapshots.GetOrCreate(ws.Project, entry =>
        {
            entry.SetSize(1).SetSlidingExpiration(TimeSpan.FromMinutes(2));
            return new object();
        });
        var key = (generation, new ListKey(ws, actor, scope, includeBuildOutputs, idleDays));
        Snapshots.TryGetValue(key, out Snapshot? previous);
        try
        {
            var projectRepo = await GitRepository.OpenAsync(ws.Project, ct: ct);
            if (projectRepo == null)
            {
                InvalidateLists(ws.Project);
                return null;
            }
            var inventory = await projectRepo.AllWorktreesAsync(ct);
            var matches = await LoadTaskManagedMatchesAsync(ws, inventory.Items, ct);
            var branch = await ResolveDefaultBranchAsync(projectRepo, ct);
            var protectedDirs = CollectProtectedDirectories();
            bool same = previous != null && previous.Result.Truncated == inventory.Truncated &&
                previous.Default == branch && previous.Trees.SequenceEqual(inventory.Items) &&
                previous.Protected.SequenceEqual(protectedDirs) && previous.Matches.Count == matches.Count &&
                matches.All(m => previous.Matches.GetValueOrDefault(m.Key) == m.Value);
            if (same && Stopwatch.GetElapsedTime(previous!.Timestamp) < FreshFor)
                return previous.Result;

            var selected = inventory.Items.Where(t => scope == "all" ||
                (!t.Main && matches.ContainsKey(NormalizeFullPath(t.Directory)))).ToArray();
            // The panel opts in to a cheap first paint. No task paths, permissions or
            // guessed clean/reclaimable states are exposed before pointer checks finish.
            if (summary && selected.Length != 0)
            {
                return new WorktreeListResult([], inventory.Truncated, scope, branch?.Name)
                {
                    Preview = selected.Select(tree =>
                    {
                        var dir = NormalizeFullPath(tree.Directory);
                        return DescribeTree(ws, tree, dir, matches.GetValueOrDefault(dir));
                    }).ToArray()
                };
            }

            var rows = new WorktreeOverviewItem[selected.Length];
            // All DB and lease queries are complete. Preserve Git's ordering independently of completion order.
            await Parallel.ForEachAsync(Enumerable.Range(0, selected.Length),
                new ParallelOptions { MaxDegreeOfParallelism = InspectionConcurrency, CancellationToken = ct }, async (i, token) =>
            {
                await InspectionSlots.WaitAsync(token);
                try
                {
                    var tree = selected[i];
                    var dir = NormalizeFullPath(tree.Directory);
                    var row = await EvaluateSingleTreeAsync(ws, projectRepo, tree, dir, inventory.Items,
                        matches.GetValueOrDefault(dir), branch?.Name, protectedDirs, includeBuildOutputs,
                        idleDays, false, token, branch);
                    rows[i] = row.Item;
                }
                finally { InspectionSlots.Release(); }
            });

            bool failed = false, stale = false;
            for (int i = 0; i < rows.Length; i++)
            {
                if (!rows[i].ProtectReasons.Contains("inspection_failed")) continue;
                failed = true;
                if (same && previous!.Result.Items[i].WorktreeId == rows[i].WorktreeId)
                {
                    rows[i] = Stale(previous.Result.Items[i]);
                    stale = true;
                }
            }
            var result = new WorktreeListResult(rows, inventory.Truncated, scope, branch?.Name) { Stale = stale };
            if (!failed && !inventory.Truncated && rows.All(r => !r.ProtectReasons.Contains("invalid_lifecycle")))
                Snapshots.Set(key, new Snapshot(Stopwatch.GetTimestamp(), result, inventory.Items,
                    branch, matches, protectedDirs), new MemoryCacheEntryOptions()
                    .SetSize(1 + inventory.Items.Count).SetAbsoluteExpiration(TimeSpan.FromMinutes(1)));
            return result;
        }
        catch (GitReadException ex) when (previous != null && !ct.IsCancellationRequested &&
            ex.Code is "git_timeout" or "git_read_failed" or "git_unavailable")
        {
            return previous.Result with { Items = previous.Result.Items.Select(Stale).ToArray(), Stale = true };
        }
    }

    internal async Task<WorktreeOverviewItem> CreateAsync(
        GitWorkspace ws,
        GitRepository projectRepo,
        string actor,
        string traceId,
        WorktreeCreateRequest request,
        CancellationToken ct)
    {
        ValidateRootId(ws, request.RootId);
        var sanitizedName = ValidateWorktreeName(request.Name);
        if (!IsValidBranchName(request.Branch))
            throw new WorktreeOperationException(400, "invalid_git_argument", "分支名称不合法。");

        string taskLabel = "manual";
        if (!string.IsNullOrWhiteSpace(request.TaskId))
        {
            var trimmedTaskId = request.TaskId.Trim();
            if (trimmedTaskId.Length > 64 || trimmedTaskId.Any(char.IsControl))
                throw new WorktreeOperationException(400, "invalid_git_argument", "任务编号格式无效。");
            var taskExists = await db.WorkspaceTasks.AsNoTracking()
                .AnyAsync(t => t.WorkspaceId == ws.Id && t.TaskId == trimmedTaskId, ct);
            if (!taskExists)
                throw new WorktreeOperationException(404, "git_resource_not_found", "关联的任务不存在或不属于当前工作区。");
            taskLabel = trimmedTaskId;
        }

        string purpose = string.IsNullOrWhiteSpace(request.Purpose) ? "studio-worktree" : request.Purpose.Trim();
        if (purpose.Length > 256 || purpose.Any(char.IsControl))
            throw new WorktreeOperationException(400, "invalid_git_argument", "工作树用途说明不合法。");

        if (request.BaseRef != null && string.IsNullOrWhiteSpace(request.BaseRef))
            throw new WorktreeOperationException(400, "invalid_git_argument", "baseRef 不能为空白。");

        // Server-generated controlled path only. Never accept arbitrary client paths.
        var baseDir = ControlledWorktreeBaseDirectory(ws);
        Directory.CreateDirectory(baseDir);
        var targetDir = NormalizeFullPath(Path.Combine(baseDir, sanitizedName));
        if (!IsDirectChildDirectory(baseDir, targetDir))
            throw new WorktreeOperationException(400, "invalid_git_argument", "工作树名称无法映射到受控目录。");
        if (Path.Exists(targetDir))
            throw new WorktreeOperationException(409, "worktree_path_exists", "同名工作树目录已存在，请更换名称。");

        var lifecycle = new GitLifecycleRegistration(taskLabel, actor, purpose);

        try
        {
            var created = await ExecuteSerializedAsync(ws.Project, async () =>
            {
                var writer = new GitWriteProcess(projectRepo, ws.Visible);
                return await writer.AddWorktreeAsync(
                    targetDir,
                    request.Branch,
                    request.CreateBranch,
                    request.BaseRef?.Trim(),
                    lifecycle,
                    ct);
            }, ct);

            Audit(actor, ws.Id, ComputeNonTaskWorktreeId(ws, created.Directory), "worktree.create",
                $"name={sanitizedName} branch={created.Branch}", null, created.Head, "ok", traceId);

            var (evaluated, _, _) = await EvaluateInventoryAsync(
                ws, projectRepo, includeBuildOutputs: false, idleDays: 0, estimateSize: false, ct);
            var item = evaluated.SingleOrDefault(e => SamePath(e.Directory, created.Directory))?.Item
                ?? throw new WorktreeOperationException(500, "git_write_failed", "工作树已创建但无法刷新状态。");
            return item;
        }
        catch (GitWriteException ex)
        {
            Audit(actor, ws.Id, null, "worktree.create",
                $"name={sanitizedName} branch={request.Branch}", null, null, ex.Code, traceId);
            throw MapGitWriteException(ex);
        }
    }

    internal async Task<WorktreeOverviewItem> ReleaseLifecycleAsync(
        GitWorkspace ws,
        GitRepository projectRepo,
        string actor,
        string traceId,
        string worktreeId,
        WorktreeReleaseRequest request,
        CancellationToken ct)
    {
        ValidateRootId(ws, request.RootId);
        if (string.IsNullOrWhiteSpace(worktreeId))
            throw new WorktreeOperationException(400, "invalid_git_argument", "工作树标识无效。");

        try
        {
            var directory = await ExecuteSerializedAsync(ws.Project, async () =>
            {
                var (evaluated, _, _) = await EvaluateInventoryAsync(
                    ws, projectRepo, includeBuildOutputs: false, idleDays: 0, estimateSize: false, ct);
                var match = evaluated.SingleOrDefault(e => e.Item.WorktreeId == worktreeId)
                    ?? throw new WorktreeOperationException(404, "git_resource_not_found", "找不到指定的工作树。");
                if (match.Item.IsMain)
                    throw new WorktreeOperationException(409, "main_worktree", "不能对主工作树执行释放标记。");
                if (match.Item.Kind != "registered")
                    throw new WorktreeOperationException(409, "worktree_protected", "仅已登记的生命周期工作树支持标记释放。");

                var writer = new GitWriteProcess(projectRepo, ws.Visible);
                await writer.FinishLifecycleAsync(match.Directory, request.Accepted, ct);
                return match.Directory;
            }, ct);

            Audit(actor, ws.Id, worktreeId, "worktree.release",
                $"accepted={request.Accepted}", null, null, "ok", traceId);

            var (refreshed, _, _) = await EvaluateInventoryAsync(
                ws, projectRepo, includeBuildOutputs: false, idleDays: 0, estimateSize: false, ct);
            return refreshed.Single(e => SamePath(e.Directory, directory)).Item;
        }
        catch (GitWriteException ex)
        {
            Audit(actor, ws.Id, worktreeId, "worktree.release",
                $"accepted={request.Accepted}", null, null, ex.Code, traceId);
            throw MapGitWriteException(ex);
        }
    }

    internal async Task<WorktreeReclaimPreviewResult> PreviewReclaimAsync(
        GitWorkspace ws,
        GitRepository projectRepo,
        string actor,
        WorktreeReclaimPreviewRequest request,
        CancellationToken ct)
    {
        ValidateRootId(ws, request.RootId);
        if (request.IdleDays is < 0 or > 3650)
            throw new WorktreeOperationException(400, "invalid_git_argument", "idleDays 必须是非负整数。");

        PruneExpiredConfirmations();

        var (evaluated, _, _) = await EvaluateInventoryAsync(
            ws, projectRepo, request.IncludeBuildOutputs, request.IdleDays, estimateSize: true, ct);

        IEnumerable<EvaluatedTree> selected = evaluated;
        if (request.WorktreeIds is { Length: > 0 })
        {
            var wanted = new HashSet<string>(request.WorktreeIds, StringComparer.Ordinal);
            var matched = evaluated.Where(e => wanted.Contains(e.Item.WorktreeId)).ToArray();
            if (matched.Length != wanted.Count)
                throw new WorktreeOperationException(404, "git_resource_not_found", "部分指定的工作树不存在，请刷新后重试。");
            selected = matched;
        }

        var expiresAt = DateTimeOffset.UtcNow.Add(ConfirmTokenTtl);
        var expiresAtIso = expiresAt.ToString("O", CultureInfo.InvariantCulture);

        List<WorktreeOverviewItem> resultItems = [];
        int reclaimableCount = 0;
        int blockedCount = 0;
        long totalBytes = 0;

        foreach (var entry in selected)
        {
            string? token = null;
            if (entry.Item.Reclaimable)
            {
                reclaimableCount++;
                totalBytes += entry.Item.EstimatedBytes ?? 0;
                token = IssueConfirmationToken(
                    ws,
                    entry,
                    request.IncludeBuildOutputs,
                    request.IdleDays,
                    actor,
                    expiresAt);
            }
            else
            {
                blockedCount++;
            }

            resultItems.Add(entry.Item with { ConfirmToken = token });
        }

        return new(resultItems, reclaimableCount, blockedCount, totalBytes, expiresAtIso);
    }

    internal async Task<WorktreeRemoveResult> RemoveAsync(
        GitWorkspace ws,
        GitRepository projectRepo,
        string actor,
        string traceId,
        string worktreeId,
        string? rootId,
        string? confirmToken,
        bool includeBuildOutputs,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rootId))
            throw new WorktreeOperationException(400, "invalid_git_argument", "缺少 rootId 参数。");
        ValidateRootId(ws, rootId);

        if (string.IsNullOrWhiteSpace(worktreeId))
            throw new WorktreeOperationException(400, "invalid_git_argument", "缺少 worktreeId 参数。");
        if (string.IsNullOrWhiteSpace(confirmToken))
            throw new WorktreeOperationException(400, "confirm_token_required", "删除工作树前必须先执行回收预演并携带有效 confirmToken。");

        PruneExpiredConfirmations();

        return await ExecuteSerializedAsync(ws.Project, async () =>
        {
            var (evaluated, _, _) = await EvaluateInventoryAsync(
                ws, projectRepo, includeBuildOutputs, idleDays: 0, estimateSize: false, ct);
            var target = evaluated.SingleOrDefault(e => e.Item.WorktreeId == worktreeId)
                ?? throw new WorktreeOperationException(404, "git_resource_not_found", "找不到指定的工作树，可能已被移除。");

            // Red lines #1 and #2 are permanent invariants regardless of confirmToken.
            if (target.Item.IsMain || target.Item.ProtectReasons.Contains("main_worktree", StringComparer.Ordinal))
            {
                Audit(actor, ws.Id, worktreeId, "worktree.remove",
                    $"branch={target.Item.Branch} reasons=main_worktree", target.Item.Head, null, "main_worktree", traceId);
                throw new WorktreeOperationException(409, "main_worktree",
                    "主工作树受永久保护，禁止移除。", target.Item.ProtectDetails);
            }
            if (target.Item.ProtectReasons.Contains("host_worktree", StringComparer.Ordinal))
            {
                Audit(actor, ws.Id, worktreeId, "worktree.remove",
                    $"branch={target.Item.Branch} reasons=host_worktree", target.Item.Head, null, "host_worktree", traceId);
                throw new WorktreeOperationException(409, "host_worktree",
                    "该工作树包含或位于宿主运行目录/Pudding 数据根目录，禁止移除。", target.Item.ProtectDetails);
            }

            if (!Confirmations.TryGetValue(confirmToken, out var activeConfirmation) ||
                activeConfirmation.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                !string.Equals(activeConfirmation.WorkspaceId, ws.Id, StringComparison.Ordinal) ||
                !string.Equals(activeConfirmation.RootId, ws.RootId, StringComparison.Ordinal) ||
                !string.Equals(activeConfirmation.WorktreeId, worktreeId, StringComparison.Ordinal) ||
                !string.Equals(activeConfirmation.Actor, actor, StringComparison.Ordinal) ||
                activeConfirmation.IncludeBuildOutputs != includeBuildOutputs)
            {
                throw new WorktreeOperationException(409, "invalid_confirm_token",
                    "确认令牌无效、已过期或与当前工作树不匹配，请重新预演后再试。");
            }

            if (activeConfirmation.IdleDays > 0)
            {
                var (withIdle, _, _) = await EvaluateInventoryAsync(
                    ws, projectRepo, includeBuildOutputs, activeConfirmation.IdleDays, estimateSize: false, ct);
                target = withIdle.SingleOrDefault(e => e.Item.WorktreeId == worktreeId)
                    ?? throw new WorktreeOperationException(404, "git_resource_not_found", "找不到指定的工作树，可能已被移除。");
            }

            if (!SamePath(target.Directory, activeConfirmation.Directory) ||
                !string.Equals(target.Item.Head, activeConfirmation.Head, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(target.Item.Branch, activeConfirmation.Branch, StringComparison.Ordinal))
            {
                Audit(actor, ws.Id, worktreeId, "worktree.remove",
                    $"branch={target.Item.Branch}", activeConfirmation.Head, target.Item.Head, "worktree_changed_since_preview", traceId);
                throw new WorktreeOperationException(409, "worktree_changed_since_preview",
                    "预演后工作树的分支或 HEAD 已发生变化，已中止删除，请重新预演。",
                    [new("worktree_changed_since_preview", "预演后工作树的分支或 HEAD 已发生变化。")]);
            }

            // Enforce all remaining red lines before invoking git worktree remove.
            if (!target.Item.Reclaimable || target.Item.ProtectDetails.Length > 0)
            {
                var primaryCode = SelectPrimaryBlockCode(target.Item.ProtectReasons);
                var summary = target.Item.ProtectDetails.FirstOrDefault()?.Message ?? "当前工作树受保护，禁止移除。";
                Audit(actor, ws.Id, worktreeId, "worktree.remove",
                    $"branch={target.Item.Branch} reasons={string.Join(',', target.Item.ProtectReasons)}",
                    target.Item.Head, null, primaryCode, traceId);
                throw new WorktreeOperationException(409, primaryCode, summary, target.Item.ProtectDetails);
            }

            var protectedDirs = CollectProtectedDirectories();

            // Pre-flight check on Windows/all OS: if any file inside the worktree is held open
            // by another process, abort BEFORE invoking `git worktree remove` so Git's non-atomic
            // subtree cleanup cannot partially delete sibling files or `.git/worktrees/<id>/pudding-lifecycle.json`.
            if (HasOpenFileHandles(target.Directory, ct))
            {
                Audit(actor, ws.Id, worktreeId, "worktree.remove",
                    $"branch={target.Item.Branch} reason=file_in_use", target.Item.Head, null, "worktree_remove_failed", traceId);
                throw new WorktreeOperationException(409, "worktree_remove_failed",
                    "工作树中存在被其他进程占用的文件，已中止移除并完整保留原目录及全部文件。",
                    [new("worktree_remove_failed", "工作树中存在被其他进程占用的文件，已中止移除。")]);
            }

            try
            {
                // GitWriteProcess.RemoveWorktreeAsync acquires .git/pudding-lifecycle.lock,
                // re-checks git safety invariants (main/host/dirty/ignored/hidden-index/nested-repo/index.lock),
                // and invokes `git worktree remove -- <target>` WITHOUT --force and WITHOUT deleting the branch.
                var writer = new GitWriteProcess(projectRepo, ws.Visible);
                await writer.RemoveWorktreeAsync(target.Directory, includeBuildOutputs, protectedDirs, ct);
            }
            catch (GitWriteException ex)
            {
                // Red line #8: on failure, preserve directory, files, lifecycle metadata, receipt, and branch intact.
                Audit(actor, ws.Id, worktreeId, "worktree.remove",
                    $"branch={target.Item.Branch}", target.Item.Head, null, ex.Code, traceId);
                throw MapGitWriteException(ex, isRemove: true);
            }

            Confirmations.TryRemove(confirmToken, out _);

            // Clean up TaskCrewWorktrees receipt only after the directory is actually gone; never delete the branch.
            if (target.TaskMatch != null)
            {
                await trees.TryDeleteReceiptAfterRemovalAsync(ws.Id, target.TaskMatch.OwnerKey, target.TaskMatch.LeaseId, ct);
            }

            Audit(actor, ws.Id, worktreeId, "worktree.remove",
                $"kind={target.Item.Kind} branch={target.Item.Branch}", target.Item.Head, null, "ok", traceId);

            return new WorktreeRemoveResult(true, worktreeId, target.Item.Branch, BranchPreserved: true);
        }, ct);
    }

    private async Task<(List<EvaluatedTree> Items, bool Truncated, string? DefaultBranch)> EvaluateInventoryAsync(
        GitWorkspace ws,
        GitRepository projectRepo,
        bool includeBuildOutputs,
        int idleDays,
        bool estimateSize,
        CancellationToken ct)
    {
        var inventory = await projectRepo.AllWorktreesAsync(ct);
        var taskMatches = await LoadTaskManagedMatchesAsync(ws, inventory.Items, ct);
        var defaultBranch = (await ResolveDefaultBranchAsync(projectRepo, ct))?.Name;
        var protectedDirs = CollectProtectedDirectories();

        List<EvaluatedTree> results = [];
        foreach (var tree in inventory.Items)
        {
            ct.ThrowIfCancellationRequested();
            var normalizedDir = NormalizeFullPath(tree.Directory);
            taskMatches.TryGetValue(normalizedDir, out var taskMatch);
            var evaluated = await EvaluateSingleTreeAsync(
                ws,
                projectRepo,
                tree,
                normalizedDir,
                inventory.Items,
                taskMatch,
                defaultBranch,
                protectedDirs,
                includeBuildOutputs,
                idleDays,
                estimateSize,
                ct);
            results.Add(evaluated);
        }

        return (results, inventory.Truncated, defaultBranch);
    }

    private static WorktreePreviewRow DescribeTree(
        GitWorkspace ws, GitWorktree tree, string normalizedDir, TaskManagedMatch? taskMatch)
    {
        bool isMain = tree.Main || SamePath(normalizedDir, ws.Project);
        string worktreeId = isMain
            ? WorkspaceFileBrowserFactory.ComputeRootId(ws.Id, ws.RootId + "\0main")
            : taskMatch != null
                ? WorkspaceFileBrowserFactory.ComputeRootId(ws.Id, ws.RootId + "\0" + taskMatch.LeaseId)
                : ComputeNonTaskWorktreeId(ws, normalizedDir);

        string displayName = isMain
            ? "主工作树"
            : taskMatch != null && !string.IsNullOrWhiteSpace(taskMatch.DisplayKey)
                ? taskMatch.DisplayKey
                : Path.GetFileName(normalizedDir);
        return new(worktreeId, displayName, tree.Branch, tree.Head);
    }

    private async Task<EvaluatedTree> EvaluateSingleTreeAsync(
        GitWorkspace ws,
        GitRepository projectRepo,
        GitWorktree tree,
        string normalizedDir,
        IReadOnlyList<GitWorktree> allTrees,
        TaskManagedMatch? taskMatch,
        string? defaultBranch,
        IReadOnlyList<string> protectedDirs,
        bool includeBuildOutputs,
        int idleDays,
        bool estimateSize,
        CancellationToken ct,
        GitBranch? listDefault = null)
    {
        bool isMain = tree.Main || SamePath(normalizedDir, ws.Project);
        string kind = isMain ? "main" : taskMatch != null ? "task_managed" : "unregistered";
        var description = DescribeTree(ws, tree, normalizedDir, taskMatch);

        List<WorktreeProtectDetail> reasons = [];
        void AddReason(string code, string message)
        {
            if (reasons.All(r => r.Code != code))
                reasons.Add(new(code, message));
        }

        // Red line #1: Main worktree
        if (isMain)
            AddReason("main_worktree", "主工作树受永久保护，禁止移除。");

        // Red line #2: Host / Pudding root worktree
        if (IsHostProtectedDirectory(normalizedDir, protectedDirs))
            AddReason("host_worktree", "该工作树包含或位于宿主运行目录/Pudding 数据根目录，禁止移除。");

        // Red line #5 (part 1): Contains another registered worktree
        if (allTrees.Any(other => !SamePath(other.Directory, normalizedDir) &&
            IsSameOrChildPath(normalizedDir, NormalizeFullPath(other.Directory))))
        {
            AddReason("contains_worktree", "该目录下嵌套了其他已登记的 Git 工作树，禁止移除。");
        }

        if (tree.Locked)
            AddReason("locked", "该工作树已被 Git 锁定（locked），禁止移除。");

        if (tree.Detached || string.IsNullOrWhiteSpace(tree.Branch))
            AddReason("detached_head", "该工作树处于分离 HEAD 状态，受保护禁止直接回收。");
        else if (!isMain && tree.Branch is "master" or "main")
            AddReason("default_branch", $"该工作树检出了默认主干分支 {tree.Branch}，受保护禁止移除。");

        GitLifecycle? lifecycle = null;
        bool inspectionFailed = false;
        bool? dirty = null;
        int dirtyCount = 0;
        int ignoredCount = 0;
        bool hasNestedRepo = false;
        bool hasBusyOperation = false;
        bool? mergedIntoDefault = null;
        long? estimatedBytes = null;
        string registrationState = isMain ? "main" : taskMatch != null ? "task_managed" : "unregistered";
        string? createdAtUtc = null;
        string? lastUsedAtUtc = null;
        bool occupied = false;

        if (taskMatch != null)
        {
            bool taskActive = taskMatch.Occupied || ActiveTaskStatuses.Contains(taskMatch.TaskStatus);
            occupied = taskActive;
            // Red line #4: In-flight task worktree
            if (taskActive)
                AddReason("worktree_occupied", "该工作树关联的任务仍在活跃执行或待复核中，禁止移除。");
        }

        if (tree.Prunable || tree.Bare || !Directory.Exists(normalizedDir))
        {
            inspectionFailed = true;
            AddReason("inspection_failed", "工作树目录缺失或已失效（prunable/bare），请人工检查后再处理。");
        }
        else
        {
            GitRepository? linked = null;
            try
            {
                linked = SamePath(ws.Project, normalizedDir) ? projectRepo
                    : await GitRepository.OpenAsync(ws.Project, normalizedDir, ct: ct);
            }
            catch (Exception ex) when (ex is GitReadException or IOException or UnauthorizedAccessException)
            {
                linked = null;
            }

            if (linked == null)
            {
                inspectionFailed = true;
                AddReason("inspection_failed", "无法安全打开或验证该工作树的 Git 指针，禁止自动回收。");
            }
            else
            {
                long activityNs = 0;
                try
                {
                    activityNs = linked.LastActivityNanoseconds();
                    lastUsedAtUtc = FromNanosecondsIso(activityNs);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    inspectionFailed = true;
                    AddReason("inspection_failed", "无法读取工作树最近活动时间戳。");
                }

                if (!isMain)
                {
                    try
                    {
                        lifecycle = await linked.ReadLifecycleAsync(ct);
                    }
                    catch (GitReadException)
                    {
                        inspectionFailed = true;
                        AddReason("invalid_lifecycle", "pudding-lifecycle.json 元数据损坏或与当前分支/路径不一致，禁止自动回收。");
                    }
                }

                if (!isMain && taskMatch == null)
                {
                    if (lifecycle != null)
                    {
                        kind = "registered";
                        registrationState = lifecycle.State;
                        createdAtUtc = lifecycle.Created;
                        lastUsedAtUtc = MaxTimestamp(lastUsedAtUtc, lifecycle.Used);

                        if (lifecycle.State == "active")
                        {
                            occupied = true;
                            AddReason("worktree_occupied", "该登记工作树仍处于活跃使用中（state=active），请先标记释放。");
                        }
                        else if (lifecycle.Head != tree.Head || lifecycle.Activity != activityNs)
                        {
                            AddReason("changed_since_finish", "工作树在标记释放后产生了新的提交或状态变动，禁止直接回收。");
                        }
                        else if (idleDays > 0 &&
                            DateTimeOffset.TryParse(lifecycle.Used, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var usedAt) &&
                            DateTimeOffset.UtcNow - usedAt < TimeSpan.FromDays(idleDays))
                        {
                            AddReason("cooldown", $"工作树仍在 {idleDays} 天冷却期内，暂不可回收。");
                        }
                    }
                    else if (!inspectionFailed)
                    {
                        kind = "unregistered";
                        registrationState = "unregistered";
                        AddReason("unregistered_worktree", "该工作树未登记归属（无任务租约且无 pudding-lifecycle.json），默认受保护。");
                    }
                }
                else if (lifecycle != null)
                {
                    createdAtUtc = lifecycle.Created;
                    lastUsedAtUtc = MaxTimestamp(lastUsedAtUtc, lifecycle.Used);
                }

                try
                {
                    var shouldEstimate = estimateSize && !isMain && !reasons.Any(r => r.Code == "contains_worktree");
                    var inspection = await linked.InspectWorktreeAsync(includeBuildOutputs, shouldEstimate, ct);
                    dirty = inspection.Dirty;
                    dirtyCount = inspection.DirtyCount;
                    ignoredCount = inspection.IgnoredCount;
                    hasNestedRepo = inspection.HasNestedRepository;
                    hasBusyOperation = inspection.HasBusyOperation;
                    estimatedBytes = inspection.EstimatedBytes;

                    // Red line #3: Dirty worktree (including untracked files)
                    if (inspection.Dirty)
                        AddReason("worktree_dirty", $"工作树存在 {inspection.DirtyCount} 处未提交改动或未跟踪文件，禁止移除。");

                    // Red line #6: Ignored files & hidden index protection
                    if (inspection.HasDisallowedIgnored)
                        AddReason("ignored_files", "工作树包含受保护的被忽略文件（如 .env、temp 或未勾选允许清理的构建产物），禁止移除。");
                    if (inspection.HasHiddenIndexEntries)
                        AddReason("hidden_index_entries", "工作树索引包含 skip-worktree/assume-unchanged 隐藏条目，禁止移除。");

                    if (inspection.HasBusyOperation)
                        AddReason("git_operation", "工作树存在进行中的 Git 操作或 index.lock，禁止移除。");

                    // Red line #5 (part 2): Nested repository
                    if (inspection.HasNestedRepository)
                        AddReason("nested_repository", "工作树子目录中检测到嵌套 Git 仓库（.git），禁止移除。");
                }
                catch (Exception ex) when (ex is GitReadException or IOException or UnauthorizedAccessException)
                {
                    inspectionFailed = true;
                    AddReason("inspection_failed", "巡检工作树文件状态失败，为防止误删已禁止回收。");
                }

                if (!isMain && GitRepository.IsCommitId(tree.Head))
                {
                    if (defaultBranch != null)
                    {
                        try
                        {
                            mergedIntoDefault = listDefault?.Commit == tree.Head ? true
                                : await projectRepo.IsAncestorAsync(tree.Head, defaultBranch, ct);
                        }
                        catch (GitReadException)
                        {
                            mergedIntoDefault = null;
                        }
                    }

                    bool explicitlyAccepted = lifecycle?.State == "accepted";
                    if (mergedIntoDefault != true && !explicitlyAccepted)
                    {
                        AddReason("not_merged", defaultBranch != null
                            ? $"该工作树当前提交尚未合入默认分支 {defaultBranch}，且未标记已验收，禁止移除。"
                            : "仓库缺少默认主干分支且该工作树未标记已验收，禁止移除。");
                    }
                }
            }
        }

        string lifecycleState = inspectionFailed || tree.Prunable || tree.Bare
            ? "orphan"
            : dirty == true
                ? "dirty"
                : reasons.Count == 0
                    ? "reclaimable"
                    : "active";

        bool reclaimable = lifecycleState == "reclaimable" && reasons.Count == 0;

        string statusCategory = isMain || reasons.Any(r => r.Code == "host_worktree")
            ? "permanent"
            : reclaimable
                ? "reclaimable"
                : occupied || dirty == true || hasBusyOperation
                    ? "in_use"
                    : "protected";

        var item = new WorktreeOverviewItem(
            WorktreeId: description.WorktreeId,
            Name: description.Name,
            Kind: kind,
            IsMain: isMain,
            Branch: tree.Branch,
            Head: tree.Head,
            Detached: tree.Detached,
            Locked: tree.Locked,
            Prunable: tree.Prunable,
            LifecycleState: lifecycleState,
            StatusCategory: statusCategory,
            Reclaimable: reclaimable,
            Occupied: occupied,
            Dirty: dirty,
            DirtyCount: dirtyCount,
            IgnoredCount: ignoredCount,
            HasNestedRepository: hasNestedRepo,
            MergedIntoDefault: mergedIntoDefault,
            TaskId: taskMatch?.TaskId ?? lifecycle?.Task,
            TaskDisplayKey: taskMatch?.DisplayKey,
            Title: taskMatch != null ? ws.Display(taskMatch.Title) : null,
            AssignmentId: taskMatch?.AssignmentId,
            AgentId: taskMatch?.AgentId ?? lifecycle?.Agent,
            BaseCommit: taskMatch?.BaseCommit,
            Purpose: lifecycle?.Purpose != null ? ws.Display(lifecycle.Purpose) : null,
            RegistrationState: registrationState,
            CreatedAtUtc: createdAtUtc,
            LastUsedAtUtc: lastUsedAtUtc,
            EstimatedBytes: estimatedBytes,
            ProtectReasons: reasons.Select(r => r.Code).ToArray(),
            ProtectDetails: reasons.ToArray(),
            WorktreePath: ws.Physical ? normalizedDir : null);

        return new(item, normalizedDir, taskMatch, lifecycle);
    }

    private async Task<Dictionary<string, TaskManagedMatch>> LoadTaskManagedMatchesAsync(
        GitWorkspace ws,
        IReadOnlyList<GitWorktree> inventory,
        CancellationToken ct)
    {
        var result = new Dictionary<string, TaskManagedMatch>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var branches = inventory
            .Where(t => !t.Main && !t.Prunable && !t.Bare && !string.IsNullOrWhiteSpace(t.Branch))
            .ToLookup(t => t.Branch!, StringComparer.Ordinal);
        if (branches.Count == 0) return result;

        var owners = await (from a in db.TaskAssignmentAttempts.AsNoTracking()
            join t in db.WorkspaceTasks on a.TaskId equals t.TaskId
            where a.WorkspaceId == ws.Id && t.WorkspaceId == ws.Id
            select new TaskOwnerRow(
                t.TaskId,
                t.DisplayKey,
                t.Title,
                t.Status,
                a.AttemptId,
                a.AgentId,
                t.ActiveAssignmentId == a.AttemptId && a.ReleasedAtUtc == null,
                null)).ToListAsync(ct);

        owners.AddRange(await db.Database.SqlQuery<TaskOwnerRow>($"""
            SELECT t.task_id TaskId, t.display_key DisplayKey, t.title Title, t.status TaskStatus,
                s.id AssignmentId, s.agent AgentId, s.state='running' Occupied, s.kind StageKind
            FROM task_stages s JOIN workspace_tasks t ON s.task=t.task_id AND s.ws=t.workspace_id
            WHERE s.ws={ws.Id} AND s.kind IN ('implement','research','plan')
            """).ToListAsync(ct));

        foreach (var owner in owners)
        {
            ct.ThrowIfCancellationRequested();
            var branch = TaskCrewWorktrees.BuildTaskBranchName(owner.TaskId, owner.AssignmentId);
            if (!branches.Contains(branch)) continue;

            string[] keys = owner.StageKind switch
            {
                "implement" => ["stage:" + owner.TaskId],
                not null => ["stage:" + owner.TaskId + ":" + owner.AssignmentId],
                _ => owner.AgentId != null
                    ? [
                        TaskCrewWorktrees.OwnerKey(false, owner.AgentId, owner.TaskId, owner.AssignmentId),
                        TaskCrewWorktrees.OwnerKey(true, owner.AgentId, owner.TaskId, owner.AssignmentId)
                    ]
                    : []
            };

            foreach (var key in keys)
            {
                foreach (var lease in await trees.ReadLeasesAsync(ws.Id, key, ct))
                {
                    if (lease.GitBranchName != branch || lease.DegradedToFallback ||
                        !TaskStageCheckBinding.SamePath(ws.Project, lease.GitRepositoryRoot))
                        continue;

                    var dir = NormalizeFullPath(lease.WorkingDirectoryPath);
                    var registered = branches[branch].FirstOrDefault(t => SamePath(t.Directory, dir));
                    if (registered == null) continue;

                    result[dir] = new TaskManagedMatch(
                        owner.TaskId,
                        owner.DisplayKey,
                        owner.Title,
                        owner.TaskStatus,
                        owner.AssignmentId,
                        owner.AgentId,
                        lease.BaseCommitSha ?? "",
                        owner.Occupied,
                        key,
                        lease.LeaseId);
                }
            }
        }

        return result;
    }

    private static async Task<GitBranch?> ResolveDefaultBranchAsync(GitRepository projectRepo, CancellationToken ct)
    {
        var branches = await projectRepo.BranchesAsync(ct);
        return branches.Items.FirstOrDefault(b => b.Name == "master")
            ?? branches.Items.FirstOrDefault(b => b.Name == "main");
    }

    private IReadOnlyList<string> CollectProtectedDirectories() => CollectProtectedDirectories(paths.DataRoot);

    internal static IReadOnlyList<string> CollectProtectedDirectories(string dataRoot)
    {
        List<string> dirs = [];
        void AddIfValid(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                dirs.Add(NormalizeFullPath(path));
        }

        AddIfValid(Environment.CurrentDirectory);
        AddIfValid(AppContext.BaseDirectory);
        AddIfValid(dataRoot);
        foreach (var extra in AdditionalProtectedRoots.Keys)
            AddIfValid(extra);
        return dirs;
    }

    internal static bool HasOpenFileHandles(string worktreeDir, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return false;
        Stack<string> pending = new();
        pending.Push(worktreeDir);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                    continue;
                }
                try
                {
                    using var probe = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsHostProtectedDirectory(string worktreeDir, IReadOnlyList<string> protectedDirs) =>
        protectedDirs.Any(dir => IsSameOrChildPath(worktreeDir, dir));

    private string ControlledWorktreeBaseDirectory(GitWorkspace ws)
    {
        var slug = SanitizeWorkspaceSlug(ws.Id);
        var hashPrefix = ws.RootId.Length >= 8 ? ws.RootId[..8] : ws.RootId;
        return NormalizeFullPath(Path.Combine(paths.RuntimeRoot, "git-worktrees", $"{slug}-{hashPrefix}"));
    }

    private static string SanitizeWorkspaceSlug(string workspaceId)
    {
        var sb = new StringBuilder(Math.Min(workspaceId.Length, 32));
        foreach (var ch in workspaceId)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(char.ToLowerInvariant(ch));
            if (sb.Length >= 32) break;
        }
        return sb.Length > 0 ? sb.ToString() : "workspace";
    }

    private static bool IsValidBranchName(string? name) =>
        name is { Length: > 0 and <= 128 } and not ("HEAD" or "@") &&
        !name.StartsWith('-') && !name.EndsWith('.') && !name.Contains("..") &&
        name.All(c => char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '.') &&
        name.Split('/').All(s => s.Length > 0 && !s.StartsWith('.') &&
            !s.EndsWith(".lock", StringComparison.OrdinalIgnoreCase));

    private static string ValidateWorktreeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new WorktreeOperationException(400, "invalid_git_argument", "工作树名称不能为空。");
        var trimmed = name.Trim();
        if (!SafeWorktreeNamePattern.IsMatch(trimmed) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.EndsWith('.') ||
            ReservedWindowsNames.Contains(trimmed) ||
            ReservedWindowsNames.Contains(Path.GetFileNameWithoutExtension(trimmed)))
        {
            throw new WorktreeOperationException(400, "invalid_git_argument",
                "工作树名称仅支持字母、数字、点、下划线和连字符，且不得包含路径遍历或系统保留名。");
        }
        return trimmed;
    }

    private static bool IsDirectChildDirectory(string parentDir, string candidateDir)
    {
        var parent = NormalizeFullPath(parentDir);
        var candidate = NormalizeFullPath(candidateDir);
        var candidateParent = Path.GetDirectoryName(candidate);
        return candidateParent != null && SamePath(parent, candidateParent);
    }

    private static void ValidateRootId(GitWorkspace ws, string? rootId)
    {
        if (string.IsNullOrWhiteSpace(rootId) || !string.Equals(rootId, ws.RootId, StringComparison.Ordinal))
            throw new WorktreeOperationException(404, "git_resource_not_found", "仓库 rootId 已失效或不存在，请刷新后重试。");
    }

    private static string ComputeNonTaskWorktreeId(GitWorkspace ws, string normalizedDir) =>
        WorkspaceFileBrowserFactory.ComputeRootId(ws.Id, ws.RootId + "\0wt\0" +
            (OperatingSystem.IsWindows() ? normalizedDir.ToLowerInvariant() : normalizedDir));

    private static string IssueConfirmationToken(
        GitWorkspace ws,
        EvaluatedTree entry,
        bool includeBuildOutputs,
        int idleDays,
        string actor,
        DateTimeOffset expiresAt)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Confirmations[token] = new ReclaimConfirmation(
            token,
            ws.Id,
            ws.RootId,
            entry.Item.WorktreeId,
            entry.Directory,
            entry.Item.Head,
            entry.Item.Branch,
            includeBuildOutputs,
            idleDays,
            actor,
            expiresAt);
        return token;
    }

    private static void PruneExpiredConfirmations()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in Confirmations)
        {
            if (value.ExpiresAtUtc <= now)
                Confirmations.TryRemove(key, out _);
        }
    }

    private static string SelectPrimaryBlockCode(IReadOnlyList<string> reasons)
    {
        string[] priority =
        [
            "main_worktree",
            "host_worktree",
            "worktree_dirty",
            "worktree_occupied",
            "nested_repository",
            "contains_worktree",
            "ignored_files",
            "hidden_index_entries",
            "git_operation",
            "locked",
            "not_merged",
            "unregistered_worktree",
            "changed_since_finish",
            "cooldown",
            "invalid_lifecycle",
            "inspection_failed"
        ];
        foreach (var code in priority)
        {
            if (reasons.Contains(code, StringComparer.Ordinal))
                return code;
        }
        return reasons.FirstOrDefault() ?? "worktree_protected";
    }

    private static WorktreeOperationException MapGitWriteException(GitWriteException ex, bool isRemove = false) =>
        ex.Code switch
        {
            "invalid_git_argument" => new(400, "invalid_git_argument", "工作树参数无效。"),
            "worktree_path_exists" => new(409, "worktree_path_exists", "目标工作树目录已存在。"),
            "branch_already_exists" => new(409, "branch_already_exists", "目标分支已存在。"),
            "branch_not_found" => new(404, "git_resource_not_found", "指定的分支不存在。"),
            "git_commit_unavailable" => new(404, "git_resource_not_found", "指定的起始提交或分支不可用。"),
            "branch_checked_out_in_other_worktree" => new(409, "branch_checked_out_in_other_worktree", "该分支已被其他工作树检出。"),
            "worktree_dirty" => new(409, "worktree_dirty", "工作树存在未提交改动或未跟踪文件，禁止移除。"),
            "worktree_occupied" => new(409, "worktree_occupied", "工作树正被占用，禁止执行该操作。"),
            "worktree_protected" => new(409, "worktree_protected", "工作树受保护，禁止移除或修改。"),
            "repo_busy_locked" => new(409, "repo_busy_locked", "仓库正在执行其他工作树或生命周期操作（已锁定），请稍后重试。"),
            "conflict" => new(409, "git_operation", "工作树存在进行中的 Git 操作或冲突，禁止执行。"),
            "invalid_worktree" or "invalid_lifecycle" => new(409, ex.Code, "工作树状态或生命周期元数据异常，已中止操作。"),
            "git_timeout" => new(504, "git_timeout", "Git 工作树操作超时，已回收子进程。"),
            _ => new(isRemove ? 409 : 500, isRemove ? "worktree_remove_failed" : "git_write_failed",
                isRemove ? "移除工作树失败，已保留原目录及全部文件未做强删。" : "执行 Git 工作树操作失败。")
        };

    private async Task<T> ExecuteSerializedAsync<T>(string projectRoot, Func<Task<T>> action, CancellationToken ct)
    {
        var key = NormalizeFullPath(Path.Combine(projectRoot, ".git"));
        RepoGate gate;
        lock (RepoGates)
        {
            if (!RepoGates.TryGetValue(key, out gate!))
                RepoGates[key] = gate = new RepoGate();
            gate.Users++;
        }

        bool entered = false;
        try
        {
            entered = await gate.Mutex.WaitAsync(ProcessLockTimeout, ct);
            if (!entered)
                throw new WorktreeOperationException(409, "repo_busy_locked",
                    "当前仓库有其他工作树操作正在执行，等待锁超时，请稍后重试。");
            return await action();
        }
        finally
        {
            if (entered)
            {
                InvalidateLists(projectRoot);
                gate.Mutex.Release();
            }
            lock (RepoGates)
            {
                if (--gate.Users == 0)
                {
                    RepoGates.Remove(key);
                    gate.Mutex.Dispose();
                }
            }
        }
    }

    private void Audit(
        string actor,
        string workspaceId,
        string? worktreeId,
        string action,
        string targetSummary,
        string? beforeRef,
        string? afterRef,
        string resultCode,
        string traceId)
    {
        logger.LogInformation(
            "GitWorktreeAudit ActorUserId={ActorUserId} WorkspaceId={WorkspaceId} WorktreeId={WorktreeId} Action={Action} TargetSummary={TargetSummary} BeforeRef={BeforeRef} AfterRef={AfterRef} ResultCode={ResultCode} TraceId={TraceId} OccurredAtUtc={OccurredAtUtc}",
            actor, workspaceId, worktreeId ?? "-", action, targetSummary, beforeRef ?? "-", afterRef ?? "-",
            resultCode, traceId, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
    }

    private static string FromNanosecondsIso(long nanoseconds)
    {
        var ticks = DateTime.UnixEpoch.Ticks + (nanoseconds / 100);
        var dto = new DateTimeOffset(ticks, TimeSpan.Zero);
        return dto.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
    }

    private static string? MaxTimestamp(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        if (DateTimeOffset.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var da) &&
            DateTimeOffset.TryParse(b, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var db))
        {
            return da >= db ? a : b;
        }
        return string.CompareOrdinal(a, b) >= 0 ? a : b;
    }

    private static string NormalizeFullPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string a, string b) =>
        Path.GetRelativePath(NormalizeFullPath(a), NormalizeFullPath(b)) == ".";

    private static bool IsSameOrChildPath(string parent, string candidate)
    {
        var rel = Path.GetRelativePath(parent, candidate);
        return rel == "." || (!Path.IsPathRooted(rel) && rel != ".." &&
            !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }
}
