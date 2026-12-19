namespace PuddingCliQuota;

/// <summary>单个额度窗口项（如周限额 / 5 小时限额）。</summary>
public sealed record CliQuotaLimitEntry(
    string Window,
    string WindowKind,
    int? RemainingPercent,
    bool IsDisabled,
    DateTimeOffset? ResetAtUtc
);

/// <summary>单个模型组的额度聚合（如 Gemini Models / Claude and GPT models）。</summary>
public sealed record CliQuotaModelGroup(
    string GroupName,
    IReadOnlyList<CliQuotaLimitEntry> Limits
);

/// <summary>
/// CLI 额度查询快照。
/// <para>
/// 不变量：无法取得有效额度时一律 <see cref="IsAvailable"/> = <c>false</c> 且 <see cref="Groups"/> 为空，
/// 绝不用 0% 冒充失败或缺失数据；<c>disabled</c> 窗口用 <see cref="CliQuotaLimitEntry.IsDisabled"/> = <c>true</c>
/// 且 <see cref="CliQuotaLimitEntry.RemainingPercent"/> = <c>null</c> 表达。
/// </para>
/// </summary>
public sealed record CliQuotaSnapshot(
    string Tool,
    string Driver,
    bool IsAvailable,
    IReadOnlyList<CliQuotaModelGroup> Groups,
    DateTimeOffset QueriedAtUtc,
    DateTimeOffset? CacheExpiresAtUtc,
    bool FromCache,
    string? Error,
    string? ErrorCode
);

/// <summary>子进程执行结果（供可测性注入）。</summary>
public sealed record CliProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    string? LaunchError = null
);

/// <summary>CLI 额度查询子进程运行端口。</summary>
public interface ICliUsageCommandRunner
{
    Task<CliProcessResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default);
}

/// <summary>本机 CLI 可执行文件定位端口。</summary>
public interface ICliExecutableLocator
{
    string? FindExecutable(string toolOrDriver);
}

/// <summary>CLI 额度查询服务契约。</summary>
public interface ICliQuotaService
{
    /// <summary>查询指定 CLI 工具的额度快照（支持 60–300s 内存缓存与强制刷新）。</summary>
    Task<CliQuotaSnapshot> GetQuotaAsync(
        string tool = "agy",
        bool forceRefresh = false,
        CancellationToken ct = default);

    /// <summary>查询所有受支持 CLI 工具的额度快照（本期仅 agy）。</summary>
    Task<IReadOnlyList<CliQuotaSnapshot>> ListQuotasAsync(
        bool forceRefresh = false,
        CancellationToken ct = default);

    /// <summary>
    /// 同步非阻塞读取未过期缓存。缓存未命中或已过期直接返回 <c>null</c>，绝不启动子进程。
    /// 供 Agent 列表等高频读路径附加额度摘要使用。
    /// </summary>
    CliQuotaSnapshot? TryGetCachedQuota(string tool = "agy");

    /// <summary>清空指定工具（或全部工具）的额度缓存，用于回合结束后失效旧快照。</summary>
    void InvalidateCache(string? tool = null);
}

/// <summary>CLI 额度查询配置。</summary>
public sealed record CliQuotaOptions
{
    public static readonly TimeSpan MinCacheTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxCacheTtl = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(180);
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);

    public TimeSpan CacheTtl { get; }
    public TimeSpan CommandTimeout { get; }

    public CliQuotaOptions(TimeSpan? cacheTtl = null, TimeSpan? commandTimeout = null)
    {
        var ttl = cacheTtl ?? DefaultCacheTtl;
        if (ttl < MinCacheTtl || ttl > MaxCacheTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cacheTtl),
                ttl,
                $"缓存 TTL 必须在 {MinCacheTtl.TotalSeconds:0}s 到 {MaxCacheTtl.TotalSeconds:0}s 之间。");
        }

        var timeout = commandTimeout ?? DefaultCommandTimeout;
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(commandTimeout),
                timeout,
                "子进程超时时间必须大于 0。");
        }

        CacheTtl = ttl;
        CommandTimeout = timeout;
    }
}
