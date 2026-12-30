namespace PuddingWorkspaceIsolation.Contracts;

/// <summary>节点工作区隔离模式（ADR-100 D3）。</summary>
public enum WorkspaceIsolationMode
{
    /// <summary>为本节点基于上游提交创建独立 git worktree 与分支。</summary>
    IsolatePerNode = 0,
    /// <summary>线性串行共享同一 worktree；并发扇出时自动升格为 IsolatePerNode。</summary>
    ShareSerialWorktree = 1,
    /// <summary>非 Git 或轻量流程：按 (runId, nodeId) 分配独立工作目录弱隔离。</summary>
    DirectoryWeakIsolation = 2
}

/// <summary>流水线级/节点级工作区隔离策略。</summary>
public sealed record WorkspaceIsolationPolicy
{
    public WorkspaceIsolationMode Mode { get; init; } = WorkspaceIsolationMode.ShareSerialWorktree;
    public WorkspaceIsolationMode FallbackMode { get; init; } = WorkspaceIsolationMode.DirectoryWeakIsolation;
    public string? BaseBranch { get; init; }
    public string BranchPrefix { get; init; } = "pudding/pipe";
    public bool CleanupOnRunCompleted { get; init; } = true;
}

/// <summary>为流水线节点申请隔离工作区的输入请求。</summary>
public sealed record WorkspaceIsolationAcquireRequest
{
    public string? PoolWorkspaceId { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required string PipelineStorageRoot { get; init; }
    public required string RunId { get; init; }
    public required string NodeId { get; init; }
    public int Attempt { get; init; } = 1;
    public WorkspaceIsolationPolicy Policy { get; init; } = new();
    /// <summary>上游节点的租约（用于串行共享或基于上游 commit 开新 worktree）。</summary>
    public WorkspaceIsolationLease? UpstreamLease { get; init; }
    /// <summary>上游节点的并发下游消费者数量；大于 1 时 ShareSerialWorktree 自动升格为 IsolatePerNode。</summary>
    public int UpstreamConsumerCount { get; init; } = 1;
}

/// <summary>节点持有的工作区隔离租约。</summary>
public sealed record WorkspaceIsolationLease
{
    /// <summary>Refuse to discard uncommitted changes during reclamation.</summary>
    public bool RequireCleanWorktree { get; init; }
    public required string LeaseId { get; init; }
    public required string RunId { get; init; }
    public required string NodeId { get; init; }
    public int Attempt { get; init; } = 1;
    public WorkspaceIsolationMode EffectiveMode { get; init; }
    public bool DegradedToFallback { get; init; }
    public required string WorkingDirectoryPath { get; init; }
    public string? GitRepositoryRoot { get; init; }
    public string? GitBranchName { get; init; }
    public string? BaseCommitSha { get; init; }
    public string? HeadCommitSha { get; init; }
    public string? SharedFromLeaseId { get; init; }
    public DateTimeOffset AcquiredAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReleasedAtUtc { get; init; }
}

/// <summary>节点收尾或校验期冻结的工作区快照与变更摘要。</summary>
public sealed record WorkspaceIsolationSnapshot
{
    public required string LeaseId { get; init; }
    public WorkspaceIsolationMode EffectiveMode { get; init; }
    public string? GitBranchName { get; init; }
    public string? BaseCommitSha { get; init; }
    public string? HeadCommitSha { get; init; }
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();
    public string DiffSummary { get; init; } = string.Empty;
    public bool HasChanges { get; init; }
    public required string EvidenceFingerprint { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>工作区隔离租约管理端口（Git Worktree / 目录弱隔离）。</summary>
public interface IWorkspaceIsolationManager
{
    bool IsCurrent(WorkspaceIsolationLease lease) => !lease.LeaseId.StartsWith("iso_warm_", StringComparison.Ordinal);
    Task<WorkspaceIsolationLease> AcquireAsync(
        WorkspaceIsolationAcquireRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 采集当前隔离目录的变更快照。对于 Git Worktree，若 commitChanges=true 且存在未提交变更，
    /// 会生成节点阶段提交以冻结 HeadCommitSha 供下游分支继承。
    /// </summary>
    Task<WorkspaceIsolationSnapshot> CaptureSnapshotAsync(
        WorkspaceIsolationLease lease,
        bool commitChanges = true,
        string? commitMessage = null,
        CancellationToken cancellationToken = default);

    Task ReleaseAsync(
        WorkspaceIsolationLease lease,
        bool removeBranch = false,
        CancellationToken cancellationToken = default);

    /// <summary>校验候选路径是否严格位于租约允许的工作目录边界内。</summary>
    bool IsPathWithinLease(WorkspaceIsolationLease lease, string candidatePath);
}
