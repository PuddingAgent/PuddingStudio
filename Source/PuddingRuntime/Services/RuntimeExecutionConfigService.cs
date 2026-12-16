using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services;

/// <summary>
/// 文件化运行时执行配置服务。
/// 子代理并发、轮次、工具调用、超时和默认权限模式会影响调度安全边界，必须由统一配置文件承载；
/// 不能散落在工具实现、Controller 或测试辅助代码中，否则后续调度策略会再次腐烂。
/// </summary>
public sealed class RuntimeExecutionConfigService : IRuntimeExecutionConfigService
{
    public const string FileName = "runtime.execution.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly PuddingDataPaths _paths;
    internal PuddingDataPaths Paths => _paths;
    private readonly ILogger<RuntimeExecutionConfigService> _logger;
    private readonly object _sync = new();
    private RuntimeExecutionOptions? _cached;

    public RuntimeExecutionConfigService(
        PuddingDataPaths paths,
        ILogger<RuntimeExecutionConfigService> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public RuntimeExecutionOptions GetOptions()
    {
        lock (_sync)
        {
            if (_cached is not null)
                return _cached;

            Directory.CreateDirectory(_paths.ConfigRoot);
            var path = _paths.SystemConfigFile(FileName);
            var loaded = Load(path);
            var normalized = Normalize(loaded);

            if (!File.Exists(path) || !Equals(loaded, normalized))
            {
                File.WriteAllText(path, JsonSerializer.Serialize(normalized, JsonOptions));
                _logger.LogInformation("[RuntimeExecutionConfig] Seeded or repaired {Path}", path);
            }

            _cached = normalized;
            return normalized;
        }
    }

    private RuntimeExecutionOptions Load(string path)
    {
        if (!File.Exists(path))
            return new RuntimeExecutionOptions();

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<RuntimeExecutionOptions>(json, JsonOptions)
                   ?? new RuntimeExecutionOptions();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Runtime execution config '{path}' is invalid or unreadable. Fix the JSON before starting sub-agent execution.",
                ex);
        }
    }

    private static RuntimeExecutionOptions Normalize(RuntimeExecutionOptions options)
    {
        var compaction = options.ContextCompaction ?? new ContextMaintenanceOptions();
        if (!(0 < compaction.TargetRatio && compaction.TargetRatio < compaction.PrepareRatio
            && compaction.PrepareRatio < compaction.CommitRatio && compaction.CommitRatio < compaction.BlockingRatio
            && compaction.BlockingRatio <= 1 && compaction.MinimumEpochRounds >= 0
            && compaction.CommitRatio < compaction.UploadBlockingRatio && compaction.UploadBlockingRatio <= 1))
            compaction = new ContextMaintenanceOptions();
        compaction = compaction with
        {
            PreparationIdleTimeoutSeconds = Math.Clamp(compaction.PreparationIdleTimeoutSeconds > 0
                ? compaction.PreparationIdleTimeoutSeconds : new ContextMaintenanceOptions().PreparationIdleTimeoutSeconds, 1, 86400),
        };
        // 工具曝光预算：0 表示该轴不限制；负值夹回 0（不因笔误放大投递面）。
        var toolExposure = options.ToolExposure ?? new ToolExposureOptions();
        toolExposure = toolExposure with
        {
            MaxVisibleTools = Math.Max(0, toolExposure.MaxVisibleTools),
            MaxVisibleToolBytes = Math.Max(0, toolExposure.MaxVisibleToolBytes),
        };
        var turns = options.Turns ?? new TurnExecutionOptions();
        var maxHardTimeout = Math.Max(1, turns.MaxHardTimeoutSeconds);
        var defaultHardTimeout = turns.DefaultHardTimeoutSeconds <= 0
            ? maxHardTimeout
            : Math.Min(turns.DefaultHardTimeoutSeconds, maxHardTimeout);
        var noProgressTimeout = Math.Max(1, turns.NoProgressTimeoutSeconds);
        var watchdogPollInterval = Math.Clamp(
            turns.WatchdogPollIntervalSeconds,
            1,
            noProgressTimeout);
        var firstChunkTimeout = Math.Max(1, turns.LlmFirstChunkTimeoutSeconds);
        var streamIdleTimeout = Math.Max(1, turns.LlmStreamIdleTimeoutSeconds);
        var subAgents = options.SubAgents ?? new SubAgentExecutionOptions();
        var maxPerTemplate = Math.Max(1, subAgents.MaxConcurrentPerTemplate);
        var maxPerWorkspace = Math.Max(maxPerTemplate, subAgents.MaxConcurrentPerWorkspace);
        // 配置即权威（N00/S3）：runtime.execution.json 显式配置的预算原样生效
        // （仅施加 ≥1 的健全性下限），不做向长程默认的隐式抬升，也不做向旧上限
        // 的隐式压回；未配置时由 SubAgentExecutionOptions 记录默认（600 轮 /
        // 2400 工具 / 24h）兜底。
        var maxRounds = Math.Max(1, subAgents.MaxRounds);
        var maxToolCallsTotal = Math.Max(1, subAgents.MaxToolCallsTotal);
        var maxTimeout = Math.Max(1, subAgents.MaxTimeoutSeconds);
        // Grace 是加法：正常轮之外追加的收尾轮（系统设置夹取 10-50），
        // 不从正常轮预算中预扣。
        var budgetGraceRounds = Math.Clamp(
            subAgents.BudgetGraceRounds,
            10,
            50);
        var configuredGraceTimeout = subAgents.BudgetGraceTimeoutSeconds > 0
            ? subAgents.BudgetGraceTimeoutSeconds
            : SubAgentExecutionOptions.DefaultBudgetGraceTimeoutSeconds;
        var budgetGraceTimeoutSeconds = Math.Clamp(
            configuredGraceTimeout,
            1,
            Math.Max(1, maxTimeout - 1));
        var parentFinalizationReserve = Math.Max(0, subAgents.ParentFinalizationReserveSeconds);
        // 派生预算可执行下限：非负即可（0 = 关闭该轴下限判定，耗尽轴仍拒绝），负值夹回 0。
        var minViableInputTokens = Math.Max(0, subAgents.MinViableInputTokens);
        var minViableOutputTokens = Math.Max(0, subAgents.MinViableOutputTokens);
        var minViableCost = Math.Max(0m, subAgents.MinViableCost);
        // 软压缩触发/目标比例必须形成有效区间：trigger ∈ (0,1]，target ∈ (0, trigger]。
        var softTrigger = subAgents.ContextSoftCompactionTriggerRatio > 0
            ? Math.Min(1.0, subAgents.ContextSoftCompactionTriggerRatio)
            : SubAgentExecutionOptions.DefaultContextSoftCompactionTriggerRatio;
        var softTarget = subAgents.ContextSoftCompactionTargetRatio > 0
            ? Math.Min(softTrigger, subAgents.ContextSoftCompactionTargetRatio)
            : SubAgentExecutionOptions.DefaultContextSoftCompactionTargetRatio;
        var transientDirectoryRetention = subAgents.TransientDirectoryRetention
            ?? new SubAgentTransientDirectoryRetentionOptions();
        var scanIntervalMinutes = Math.Clamp(
            transientDirectoryRetention.ScanIntervalMinutes,
            5,
            24 * 60);
        var scaffoldRetentionHours = Math.Clamp(
            transientDirectoryRetention.ScaffoldRetentionHours,
            1,
            365 * 24);
        var orphanRetentionHours = Math.Clamp(
            transientDirectoryRetention.OrphanRetentionHours,
            scaffoldRetentionHours,
            365 * 24);
        var quarantineRetentionDays = Math.Clamp(
            transientDirectoryRetention.QuarantineRetentionDays,
            1,
            90);
        var maxItemsPerSweep = Math.Clamp(
            transientDirectoryRetention.MaxItemsPerSweep,
            1,
            1000);
        var permissionMode = string.Equals(subAgents.DefaultPermissionMode, SubAgentPermissionModes.Low, StringComparison.OrdinalIgnoreCase)
            ? SubAgentPermissionModes.Low
            : SubAgentPermissionModes.Inherit;

        return options with
        {
            ContextCompaction = compaction,
            ToolExposure = toolExposure,
            Turns = turns with
            {
                DefaultHardTimeoutSeconds = defaultHardTimeout,
                MaxHardTimeoutSeconds = maxHardTimeout,
                NoProgressTimeoutSeconds = noProgressTimeout,
                WatchdogPollIntervalSeconds = watchdogPollInterval,
                LlmFirstChunkTimeoutSeconds = firstChunkTimeout,
                LlmStreamIdleTimeoutSeconds = streamIdleTimeout,
            },
            SubAgents = subAgents with
            {
                MaxConcurrentPerTemplate = maxPerTemplate,
                MaxConcurrentPerWorkspace = maxPerWorkspace,
                MaxRounds = maxRounds,
                MaxToolCallsTotal = maxToolCallsTotal,
                MaxTimeoutSeconds = maxTimeout,
                BudgetGraceRounds = budgetGraceRounds,
                BudgetGraceTimeoutSeconds = budgetGraceTimeoutSeconds,
                ParentFinalizationReserveSeconds = parentFinalizationReserve,
                MinViableInputTokens = minViableInputTokens,
                MinViableOutputTokens = minViableOutputTokens,
                MinViableCost = minViableCost,
                ContextSoftCompactionTriggerRatio = softTrigger,
                ContextSoftCompactionTargetRatio = softTarget,
                DefaultPermissionMode = permissionMode,
                TransientDirectoryRetention = transientDirectoryRetention with
                {
                    ScanIntervalMinutes = scanIntervalMinutes,
                    ScaffoldRetentionHours = scaffoldRetentionHours,
                    OrphanRetentionHours = orphanRetentionHours,
                    QuarantineRetentionDays = quarantineRetentionDays,
                    MaxItemsPerSweep = maxItemsPerSweep,
                },
            },
        };
    }
}
