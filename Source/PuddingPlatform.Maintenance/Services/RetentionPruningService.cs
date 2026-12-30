using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingPlatform.Services;

/// <summary>
/// platform.db 自动保留期调度器（ADR-076 §5.2）。
///
/// 本服务自 ADR-076 实施起只负责"何时清理"：到期判断、抖动与策略读取；
/// 所有数据库删除统一委托 StorageMaintenanceCoordinator（唯一在线维护 writer），
/// 不再自行开启写连接，也不存在第二个清理 BackgroundService。
///
/// 策略来源：&lt;DataRoot&gt;/config/system.json → storageManagement.automaticCleanup。
/// 首期未实现长期聚合，因此 diagnostics.telemetry-raw / diagnostics.context-layer-raw
/// 的自动清理默认保持关闭（目录 RequiresRollupBeforeAutomatic），人工清理不受影响。
/// conversation_events 是 Evidence 路径：协调器执行 ArchiveAndDeleteRows（先归档后删）。
/// </summary>
public sealed class RetentionPruningService : BackgroundService
{
    private readonly StorageRetentionPolicyService _policyService;
    private readonly StorageAutomaticCleanupLoop _loop;
    private readonly StorageAutomaticCleanupOptions _options;
    private readonly ILogger<RetentionPruningService> _logger;

    public RetentionPruningService(
        StorageRetentionPolicyService policyService,
        StorageAutomaticCleanupLoop loop,
        ILogger<RetentionPruningService> logger,
        StorageAutomaticCleanupOptions options)
    {
        _policyService = policyService;
        _loop = loop;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // BackgroundService.StartAsync 会同步执行到第一个未完成 await；
        // 先 Yield 保证宿主启动与 Desktop Ready 信号永不被保留期扫描阻塞。
        await Task.Yield();

        try
        {
            await RunLoopAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("[RetentionPruning] cancelled by host shutdown");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[RetentionPruning] scheduler failed");
        }
    }

    /// <summary>主循环：启动延迟后按策略间隔到期清理。public 便于测试直调。</summary>
    public async Task RunLoopAsync(CancellationToken ct = default)
    {
        var policy = await _policyService.GetEffectivePolicyAsync(ct);
        await Task.Delay(TimeSpan.FromSeconds(policy.StartupDelaySeconds), ct);

        // 首轮锚点只采样一次。唤醒、重读策略或失败重试都不能把首次到期时间向后推。
        var firstDueAt = DateTimeOffset.UtcNow + _options.FirstRunJitter;
        var recheck = _options.EvaluationInterval;
        if (recheck <= TimeSpan.Zero)
        {
            recheck = TimeSpan.FromMinutes(1);
            _logger.LogWarning("[RetentionPruning] non-positive evaluation interval clamped to {Interval}", recheck);
        }

        while (!ct.IsCancellationRequested)
        {
            var delay = recheck;
            try
            {
                _policyService.InvalidateCache();
                policy = await _policyService.GetEffectivePolicyAsync(ct);
                if (policy.AutomaticCleanupEnabled)
                {
                    var remaining = DueAt(policy, firstDueAt) - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        await _loop.RunAsync(policy, ct);
                        await _policyService.MarkAutomaticRunCompletedAsync(ct);
                        continue;
                    }

                    if (remaining < delay)
                        delay = remaining;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // 已逾期时也必须等待，避免故障导致连续建单。
                _logger.LogError(ex, "[RetentionPruning] sweep failed; retrying after {Delay}", delay);
            }

            await Task.Delay(delay, ct);
        }
    }

    internal static DateTimeOffset DueAt(EffectiveStoragePolicy policy, DateTimeOffset firstDueAt) =>
        policy.LastCompletedAtUtc?.AddHours(policy.RunIntervalHours) ?? firstDueAt;

    /// <summary>立即执行一轮，仍遵守自动清理开关和各目标的保留策略。</summary>
    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        var policy = await _policyService.GetEffectivePolicyAsync(ct);
        if (!policy.AutomaticCleanupEnabled)
        {
            _logger.LogInformation("[RetentionPruning] disabled by policy, skip sweep");
            return;
        }

        await _loop.RunAsync(policy, ct);
    }
}
