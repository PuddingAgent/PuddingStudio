using System.Text.Json;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingRuntime.Models;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Agent 自适应心跳控制工具。Agent 在每次心跳工作完成后调用此工具，
/// 告诉系统：在空闲持续至少一段合理时间后再次唤醒我。
///
/// 不是精确闹钟 — Pudding 的「尽力模式」意味着：
/// - 如果中间有用户消息进来，心跳会被消息处理覆盖
/// - 如果 Agent 正忙，心跳不会强行打断
/// - 如果队列前面有其他 Agent，会依次排队
///
/// 安全护栏（Pudding 强制截断）：
///   min_idle_seconds: 60~86400 (默认 60)
///   max_idle_seconds: min~86400 (默认 min)
///   min ≤ max 强制验证
/// </summary>
[Tool(
    id: "sleep",
    name: "Agent sleep",
    description: "设置 Agent 的心跳间隔与唤醒周期。Agent 控制自身心跳频率。【何时用】每次心跳工作完成、需要安排下次唤醒时调用：有任务推进期用短间隔（如 3600~7200 秒），无任务时恢复长间隔（如 12600~14400 秒）。【怎么用】传 min_idle_seconds（最短空闲秒数，60~86400，默认60）与可选 max_idle_seconds（最长空闲秒数，min~86400，默认=min）；work_summary 填本次工作摘要（会入日志）。【坑】是「尽力模式」不是精确闹钟——用户消息、忙碌 Agent 会插队或延后；min 被强制夹取在 60~86400 且必须 ≤ max，否则报错；间隔越短唤醒越频繁、消耗配额越多，无任务时别设 60 秒空转。",
    category: ToolCategory.Orchestration,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.None,
    CatalogPath = "智能体/状态与设置", ShortDescription = "设置唤醒周期")]
public sealed class AgentSleepTool : PuddingToolBase<AgentSleepArgs>
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly AgentWakeQueue _wakeQueue;
    private readonly PuddingDataPaths _paths;
    private readonly ILogger<AgentSleepTool> _logger;

    public AgentSleepTool(
        AgentWakeQueue wakeQueue,
        PuddingDataPaths paths,
        ILogger<AgentSleepTool> logger)
    {
        _wakeQueue = wakeQueue;
        _paths = paths;
        _logger = logger;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        AgentSleepArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            var agentId = context.AgentInstanceId;
            var result = await ExecuteCoreInternalAsync(agentId, args, ct);
            return ToolExecutionResult.Ok(result);
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Fail(ex.Message);
        }
    }

    private async Task<string> ExecuteCoreInternalAsync(
        string agentId, AgentSleepArgs args, CancellationToken ct)
    {
        var preferencePath = Path.Combine(_paths.AgentInstanceRoot(agentId), "heartbeat.json");
        if (File.Exists(preferencePath))
        {
            var preference = JsonSerializer.Deserialize<HeartbeatPreference>(await File.ReadAllTextAsync(preferencePath, ct));
            if (preference?.Enabled == false)
                throw new InvalidOperationException("此 Agent 的心跳已在 heartbeat.json 中关闭；sleep 不会重新启用心跳，正常消息与任务不受影响。");
        }

        // ── Pudding 强制护栏：clamp 到安全区间 ──
        var minSeconds = Math.Clamp(args.MinIdleSeconds ?? 60, 60, 86400);
        var maxSeconds = Math.Clamp(args.MaxIdleSeconds ?? minSeconds, minSeconds, 86400);

        if (minSeconds > maxSeconds)
        {
            return JsonSerializer.Serialize(new
            {
                status = "error",
                message = "min_idle_seconds 不能大于 max_idle_seconds",
            });
        }

        var minIdle = TimeSpan.FromSeconds(minSeconds);
        var maxIdle = TimeSpan.FromSeconds(maxSeconds);

        await _wakeQueue.EnqueueAsync(agentId, minIdle, maxIdle, ct);

        // 持久化心跳偏好到磁盘
        await PersistHeartbeatAsync(agentId, minSeconds, maxSeconds, args.WorkSummary);

        if (!string.IsNullOrWhiteSpace(args.WorkSummary))
        {
            _logger.LogInformation("[AgentSleep] agent={Agent} summary={Summary}", agentId, args.WorkSummary);
        }

        _logger.LogInformation(
            "[AgentSleep] agent={Agent} min={Min}s max={Max}s",
            agentId, minSeconds, maxSeconds);

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            min_idle_seconds = minSeconds,
            max_idle_seconds = maxSeconds,
            message = $"已登记空闲 {minSeconds}～{maxSeconds} 秒后唤醒。",
        }, CompactJson);
    }

    /// <summary>
    /// 将心跳偏好写入 {AgentInstanceRoot(agentId)}/heartbeat.json。
    /// 写入失败不影响主流程（仅记录日志）。
    /// </summary>
    private async Task PersistHeartbeatAsync(string agentId, int minIdle, int maxIdle, string? summary)
    {
        try
        {
            var agentDir = _paths.AgentInstanceRoot(agentId);
            if (!Directory.Exists(agentDir))
                Directory.CreateDirectory(agentDir);

            var filePath = Path.Combine(agentDir, "heartbeat.json");
            var pref = new HeartbeatPreference
            {
                AgentId = agentId,
                MinIdleSeconds = minIdle,
                MaxIdleSeconds = maxIdle,
                WorkSummary = summary ?? "",
                UpdatedAt = DateTime.UtcNow,
            };

            var json = JsonSerializer.Serialize(pref,
                new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(filePath, json);

            _logger.LogDebug("[AgentSleep] Persisted heartbeat to {Path}", filePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AgentSleep] Failed to persist heartbeat for agent={Agent}", agentId);
        }
    }
}

public sealed record AgentSleepArgs
{
    [ToolParam("期望至少空闲多少秒后才考虑下次唤醒（60~86400）")]
    public int? MinIdleSeconds { get; init; }

    [ToolParam("期望最迟在空闲多少秒后必须唤醒（min~86400）")]
    public int? MaxIdleSeconds { get; init; }

    [ToolParam("本次心跳的工作摘要，会记录到日志中")]
    public string? WorkSummary { get; init; }
}
