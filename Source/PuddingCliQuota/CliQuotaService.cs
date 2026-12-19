using System.Collections.Concurrent;

namespace PuddingCliQuota;

/// <summary>
/// CLI 额度查询服务（本期支持 <c>agy</c> / <c>antigravity</c>）。
/// <para>
/// - 启动子进程运行 <c>agy usage</c> 并解析为结构化模型组/窗口列表（含 <c>disabled</c>）；
/// - 成功快照按 <see cref="CliQuotaOptions.CacheTtl"/>（60–300s，默认 180s）缓存，并发请求合流避免重复拉起 12s 子进程；
/// - 任何失败（未安装/超时/非零退出/解析失败）一律返回 <c>IsAvailable = false</c> + 空组 + 明确错误，绝不伪造 0% 或成功缓存。
/// </para>
/// </summary>
public sealed class CliQuotaService : ICliQuotaService, IDisposable
{
    public const string AgyTool = "agy";
    public const string AgyDriver = "antigravity";

    private sealed record CacheEntry(CliQuotaSnapshot Snapshot, DateTimeOffset ExpiresAtUtc);

    private readonly ICliExecutableLocator _locator;
    private readonly ICliUsageCommandRunner _runner;
    private readonly CliQuotaOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _agyLock = new(1, 1);

    public CliQuotaService(
        ICliExecutableLocator? locator = null,
        ICliUsageCommandRunner? runner = null,
        CliQuotaOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _locator = locator ?? new DefaultAgyExecutableLocator();
        _runner = runner ?? new ProcessCliUsageCommandRunner();
        _options = options ?? new CliQuotaOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static bool IsAgyTool(string? toolOrDriver)
    {
        if (string.IsNullOrWhiteSpace(toolOrDriver))
            return false;
        var trimmed = toolOrDriver.Trim();
        return string.Equals(trimmed, AgyTool, StringComparison.OrdinalIgnoreCase)
               || string.Equals(trimmed, AgyDriver, StringComparison.OrdinalIgnoreCase);
    }

    public static string? NormalizeSupportedTool(string? toolOrDriver)
    {
        if (string.IsNullOrWhiteSpace(toolOrDriver))
            return AgyTool;
        return IsAgyTool(toolOrDriver) ? AgyTool : null;
    }

    public CliQuotaSnapshot? TryGetCachedQuota(string tool = AgyTool)
    {
        var canonical = NormalizeSupportedTool(tool);
        if (canonical is null)
            return null;

        if (!_cache.TryGetValue(canonical, out var entry))
            return null;

        if (_timeProvider.GetUtcNow() >= entry.ExpiresAtUtc)
            return null;

        return entry.Snapshot with { FromCache = true };
    }

    public void InvalidateCache(string? tool = null)
    {
        if (string.IsNullOrWhiteSpace(tool))
        {
            _cache.Clear();
            return;
        }

        var canonical = NormalizeSupportedTool(tool);
        if (canonical is not null)
            _cache.TryRemove(canonical, out _);
    }

    public async Task<IReadOnlyList<CliQuotaSnapshot>> ListQuotasAsync(
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var agy = await GetQuotaAsync(AgyTool, forceRefresh, ct).ConfigureAwait(false);
        return [agy];
    }

    public async Task<CliQuotaSnapshot> GetQuotaAsync(
        string tool = AgyTool,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var rawTool = string.IsNullOrWhiteSpace(tool) ? AgyTool : tool.Trim();
        var canonical = NormalizeSupportedTool(rawTool);
        var now = _timeProvider.GetUtcNow();

        if (canonical is null)
        {
            return Failure(
                tool: rawTool.ToLowerInvariant(),
                driver: rawTool.ToLowerInvariant(),
                queriedAtUtc: now,
                errorCode: "unsupported_tool",
                error: $"暂不支持查询 CLI 工具 '{rawTool}' 的额度（当前仅支持 agy）。");
        }

        if (!forceRefresh && TryGetCachedQuota(canonical) is { } cached)
            return cached;

        await _agyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && TryGetCachedQuota(canonical) is { } cachedAfterWait)
                return cachedAfterWait;

            var queriedAt = _timeProvider.GetUtcNow();
            var executable = _locator.FindExecutable(canonical);
            if (string.IsNullOrWhiteSpace(executable))
            {
                _cache.TryRemove(canonical, out _);
                return Failure(
                    AgyTool, AgyDriver, queriedAt,
                    errorCode: "not_installed",
                    error: "未在本机找到 agy 可执行文件，请检查 Antigravity CLI 安装后重试。");
            }

            var processResult = await _runner
                .RunAsync(executable, ["usage"], _options.CommandTimeout, ct)
                .ConfigureAwait(false);

            queriedAt = _timeProvider.GetUtcNow();

            if (processResult.TimedOut)
            {
                _cache.TryRemove(canonical, out _);
                return Failure(
                    AgyTool, AgyDriver, queriedAt,
                    errorCode: "timeout",
                    error: $"查询 agy 额度超时（超过 {(int)_options.CommandTimeout.TotalSeconds} 秒），请稍后重试。");
            }

            if (!string.IsNullOrWhiteSpace(processResult.LaunchError))
            {
                _cache.TryRemove(canonical, out _);
                return Failure(
                    AgyTool, AgyDriver, queriedAt,
                    errorCode: "process_error",
                    error: $"启动 agy usage 失败：{processResult.LaunchError}");
            }

            if (processResult.ExitCode != 0)
            {
                _cache.TryRemove(canonical, out _);
                var detail = TruncateSingleLine(processResult.StandardError);
                var message = string.IsNullOrEmpty(detail)
                    ? $"agy usage 执行失败（退出码 {processResult.ExitCode}）。"
                    : $"agy usage 执行失败（退出码 {processResult.ExitCode}）：{detail}";
                return Failure(
                    AgyTool, AgyDriver, queriedAt,
                    errorCode: "exit_nonzero",
                    error: message);
            }

            var parsed = AgyUsageParser.Parse(processResult.StandardOutput);
            if (!parsed.Success)
            {
                _cache.TryRemove(canonical, out _);
                return Failure(
                    AgyTool, AgyDriver, queriedAt,
                    errorCode: "parse_error",
                    error: parsed.Error ?? "无法解析 agy usage 输出。");
            }

            var expiresAt = queriedAt + _options.CacheTtl;
            var snapshot = new CliQuotaSnapshot(
                Tool: AgyTool,
                Driver: AgyDriver,
                IsAvailable: true,
                Groups: parsed.Groups,
                QueriedAtUtc: queriedAt,
                CacheExpiresAtUtc: expiresAt,
                FromCache: false,
                Error: null,
                ErrorCode: null);

            _cache[canonical] = new CacheEntry(snapshot, expiresAt);
            return snapshot;
        }
        finally
        {
            _agyLock.Release();
        }
    }

    public void Dispose() => _agyLock.Dispose();

    private static CliQuotaSnapshot Failure(
        string tool,
        string driver,
        DateTimeOffset queriedAtUtc,
        string errorCode,
        string error) =>
        new(
            Tool: tool,
            Driver: driver,
            IsAvailable: false,
            Groups: [],
            QueriedAtUtc: queriedAtUtc,
            CacheExpiresAtUtc: null,
            FromCache: false,
            Error: error,
            ErrorCode: errorCode);

    private static string TruncateSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var collapsed = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return collapsed.Length > 200 ? collapsed[..200] + "…" : collapsed;
    }
}
