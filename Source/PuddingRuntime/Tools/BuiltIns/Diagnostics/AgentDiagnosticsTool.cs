using System.Diagnostics;
using PuddingMemoryEngine.Services;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Tools;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.SubAgents;
using PuddingRuntime.Services.Diagnostics;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Agent 自我诊断工具 — 让 Agent 读取自身的运行时指标，
/// 实现自我观察 → 自我优化的反馈闭环。
///
/// 支持十种诊断模式：
///   - tool_stats: 查询工具调用统计（成功率、耗时、常见错误）；传入 tool_name 看单个工具，缺省或 `all` 看按失败数排名的全局总览。
///     统计覆盖样本内**全部**匹配活动，limit 只决定每次向 sink 的采样量与返回条数，不得截断统计口径，
///     并随附 sample 块上报样本边界
///   - slowest_tools: 列出最慢的 N 个工具
///   - cache_health: 查询缓存命中率和 prefix churn 来源
///   - goodput_attribution: 按 GoalRunId 只读归因用量账本（SourceId 中段 TraceId → goal_iterations/execution_runs），
///     给出每迭代 prompt/completion/cache-hit/miss/成本，并判定「零成本却非零 token 不得当节省」
///   - sub_agent_stats: 查询子代理调用统计
///   - compaction_stats: 查询压缩统计
///   - latency_breakdown: 查询延迟分解
///   - token_breakdown: 返回当前（或指定 session_id）最近一次请求的分层 token 分解（MessageTokens/ToolDefinitionTokens/SystemMessageTokens/HistoryMessageTokens）
///   - entropy_probe: 返回当前（或指定 session_id）最近一次请求各层的 gzip 压缩比（SystemMessage/HistoryMessage/ToolDefinition）
///   - context_health: 返回当前会话的上下文健康状态（用量比例、状态、剩余 token 等，对齐 ContextHealthSnapshot）
///   - runtime_identity: 返回当前进程与其已加载程序集的身份事实（PID/启动时间、程序集路径/大小/写入时间/
///     SHA-256/MVID/InformationalVersion），用于核实「重启后到底加载了哪份产物」；并报告模型词表在本进程是否精确生效
///     （<c>vocabulary</c>：资产来源、是否旁挂目录存在、每份词表的 <c>isExact</c> 与回退原因），不回显路径、凭据或环境变量
///   - host_metrics (别名 environment): 采集本机环境性能指标（CPU 占用/核数/本进程 CPU、物理内存与工作集、
///     各磁盘容量与低空间告警、Top N 内存/CPU 进程列表），不回显环境变量、凭据或完整命令行；探针不可用时优雅降级
///   - diagnose: 汇总工具/缓存/上下文/子代理四个维度并运行确定性诊断引擎，
///     返回带证据的判定（healthy/degraded/critical/unknown）与 findings；
///     证据不足时一律给 unknown，并把「跳过了哪些检查、为什么」一并返回
/// </summary>
[Tool(
    id: "agent_diagnostics",
    name: "Agent diagnostics",
    description: "查询当前 Agent 的运行时指标与本机环境性能（工具调用成功/失败率、平均耗时、缓存健康、本机 CPU/内存/磁盘/进程占用），用于自我诊断与排查。",
    category: ToolCategory.Query,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.None,
    CatalogPath = "智能体/状态与设置", ShortDescription = "诊断智能体")]
public sealed class AgentDiagnosticsTool : PuddingToolBase<AgentDiagnosticsArgs>
{
    private static readonly Lazy<HostMetricsService> FallbackHostMetrics = new(() => new HostMetricsService());
    private readonly IRuntimeActivitySink? _activitySink;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISubAgentDiagnosticsService? _subAgentDiagnostics;
    private readonly PuddingDataPaths? _dataPaths;
    private readonly IToolActivationDiagnostics? _toolActivation;
    private readonly IHostMetricsService? _hostMetrics;

    public AgentDiagnosticsTool(
        IRuntimeActivitySink? activitySink,
        IServiceScopeFactory scopeFactory,
        ISubAgentDiagnosticsService? subAgentDiagnostics = null,
        PuddingDataPaths? dataPaths = null,
        IToolActivationDiagnostics? toolActivation = null,
        IHostMetricsService? hostMetrics = null)
    {
        _activitySink = activitySink;
        _scopeFactory = scopeFactory;
        _subAgentDiagnostics = subAgentDiagnostics;
        _dataPaths = dataPaths;
        _toolActivation = toolActivation;
        _hostMetrics = hostMetrics;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var action = args.Action ?? "";
        var toolName = args.ToolName;
        var limit = Math.Clamp(args.Limit ?? 20, 1, 200);
        var sessionId = args.SessionId ?? context.SessionId;

                var result = action switch
        {
            "tool_stats" => await GetToolStatsAsync(toolName ?? "", limit, ct),
            "slowest_tools" => await GetSlowestToolsAsync(limit, ct),
            "cache_health" => await GetCacheHealthAsync(sessionId, ct),
            "goodput_attribution" => await GetGoodputAttributionAsync(args.GoalRunId, ct),
            "sub_agent_stats" => await GetSubAgentStatsAsync(args, context, ct),
            "compaction_stats" => await GetCompactionStatsAsync(args, limit, ct),
                        "latency_breakdown" => await GetLatencyBreakdownAsync(args, ct),
            "token_breakdown" => await GetTokenBreakdownAsync(args, context, ct),
            "entropy_probe" => await GetEntropyProbeAsync(args, context, ct),
            "context_health" => await GetContextHealthAsync(args, context, ct),
            "runtime_identity" => GetRuntimeIdentity(args),
            "host_metrics" or "environment" => await GetHostMetricsAsync(args, ct),
            "fact_memory_health" => await GetFactMemoryHealthAsync(ct),
            "diagnose" => await GetDiagnosisAsync(args, context, ct),
            _ => JsonSerializer.Serialize(new { error = $"Unknown action '{action}'. Valid: tool_stats, slowest_tools, cache_health, goodput_attribution, sub_agent_stats, compaction_stats, latency_breakdown, token_breakdown, entropy_probe, context_health, runtime_identity, host_metrics, fact_memory_health, diagnose." })
        };

        return ToolExecutionResult.Ok(result);
    }

    private async Task<string> GetHostMetricsAsync(AgentDiagnosticsArgs args, CancellationToken ct)
    {
        try
        {
            var service = _hostMetrics;
            if (service is null)
            {
                using var scope = _scopeFactory.CreateScope();
                service = scope.ServiceProvider.GetService<IHostMetricsService>() ?? FallbackHostMetrics.Value;
            }

            var topN = Math.Clamp(args.TopN ?? HostMetricsQuery.DefaultTopN, 1, HostMetricsQuery.MaxTopN);
            var snapshot = await service.CollectAsync(
                new HostMetricsQuery
                {
                    TopN = topN,
                    SortBy = args.SortBy,
                },
                ct);

            return JsonSerializer.Serialize(snapshot, RuntimeIdentityJsonOptions);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return JsonSerializer.Serialize(new
            {
                available = false,
                error = "Failed to collect host environment metrics.",
                detail = ex.Message,
            });
        }
    }

    // ── Diagnostic queries ─────────────────────────────────────────

    /// <summary>
    /// 事实记忆写入的**静默失效**检测。
    /// <para>
    /// 为什么需要它：`MemoryFacts` 长期 0 行，是翻库时才偶然发现的 —— 服务注册了、测试全绿、
    /// 就是没人调用。这类失效不该靠人撞见，必须能被主动查出来。
    /// </para>
    /// <para>
    /// 开关没开时报 Disabled 且 isAnomaly=false：**"没开启"是预期状态**，
    /// 把它报成故障会让告警本身失去意义。
    /// </para>
    /// </summary>
    private async Task<string> GetFactMemoryHealthAsync(CancellationToken ct)
    {
        var writeEnabled = string.Equals(
            Environment.GetEnvironmentVariable("PUDDING_MEMORY_FACTS_WRITE"), "1", StringComparison.Ordinal);

        using var scope = _scopeFactory.CreateScope();
        var probe = scope.ServiceProvider.GetService<IFactMemoryWriteProbe>();
        if (probe is null)
            return JsonSerializer.Serialize(new
            {
                available = false,
                writeEnabled,
                status = FactMemoryWriteHealth.Disabled.ToString(),
                isAnomaly = false,
                reason = "FactMemoryWriteProbe is not registered in this host.",
            });

        var health = await probe.CaptureAsync(writeEnabled, DateTimeOffset.UtcNow, staleDays: 7, ct: ct);
        return JsonSerializer.Serialize(new
        {
            available = true,
            writeEnabled,
            status = health.ToString(),
            isAnomaly = IsFactMemoryAnomaly(health),
            hint = health switch
            {
                FactMemoryWriteHealth.Disabled => "PUDDING_MEMORY_FACTS_WRITE is off; nothing to verify.",
                FactMemoryWriteHealth.NeverWritten => "Enabled but MemoryFacts is empty: the write path is not reached.",
                FactMemoryWriteHealth.Stalled => "No new facts within the stale window: the writer may have broken.",
                _ => "Recent writes observed.",
            },
        });
    }

    /// <summary>只有「开关开着却没写入」才算异常；Disabled 是预期状态。</summary>
    internal static bool IsFactMemoryAnomaly(FactMemoryWriteHealth health) =>
        health is FactMemoryWriteHealth.NeverWritten or FactMemoryWriteHealth.Stalled;

    private async Task<string> GetToolStatsAsync(string toolName, int limit, CancellationToken ct)
    {
        if (_activitySink is null)
            return JsonSerializer.Serialize(new { error = "Runtime activity sink is not available in this environment." });

        var requestedSampleLimit = Math.Max(limit * 10, 500);

        // 只查工具执行组件：早先这里 Component = null，于是「最近 500 条活动」被 LLM 调用、消息投递等
        // 组件占满，一条 tool_name 都采不到，tool_stats 直接退化成「无法统计」（2026-10-19 实测：
        // activities_without_tool_name = 500/500）。先按组件过滤，采不到才回退到全组件并如实标注，
        // 避免「样本被别的组件挤掉」被误读成「工具没被调用」。
        var activities = await _activitySink.QueryAsync(
            new RuntimeActivityQuery { Component = RuntimeActivityComponents.ToolRunner, Limit = requestedSampleLimit },
            ct);
        string? queriedComponent = RuntimeActivityComponents.ToolRunner;
        if (activities.Count == 0)
        {
            activities = await _activitySink.QueryAsync(
                new RuntimeActivityQuery { Component = null, Limit = requestedSampleLimit }, ct);
            queriedComponent = null;
        }

        // 采样上限：IRuntimeActivitySink 的实现（RuntimeActivitySink.QueryAsync）在查询层把 Limit 夹到 [1,500]，
        // 所以无论 limit 传多大，样本都不会超过 500 条。这个边界必须如实上报，否则“统计”看起来是全量、
        // 实际只是最近 500 条活动。
        const int SinkLimitCeiling = 500;
        var effectiveSampleLimit = Math.Min(requestedSampleLimit, SinkLimitCeiling);

        // 概览模式：tool_name 缺省 / "all" / "*" ⇒ 按工具聚合排名（先看全局、再下钻到单个工具）。
        if (string.IsNullOrWhiteSpace(toolName)
            || string.Equals(toolName, "all", StringComparison.OrdinalIgnoreCase)
            || toolName == "*")
        {
            return BuildToolStatsOverview(activities, limit, requestedSampleLimit, effectiveSampleLimit, queriedComponent);
        }

        if (activities.Count == 0)
            return JsonSerializer.Serialize(new
            {
                tool_name = toolName,
                total_calls = 0,
                hint = "No RuntimeActivity records exist for any tool in the queried window. " +
                       "The activity store may have been cleared on restart, or nothing has been recorded since the last deployment.",
                diagnostics = new { activities_in_window = 0, query_component = RuntimeActivityComponents.ToolRunner }
            });

        // 统计必须覆盖**全部匹配活动**，不得被 limit 截断：limit 只决定「每次向 sink 采样多少条」，
        // 不决定该工具的统计口径。修复前这里紧跟一个 .Take(limit)，于是 tool_stats(limit=2) 会把
        // total_calls / success_rate / 耗时全部算成「最近 2 次」的样子，而调用方读到的是「该工具的全量
        // 统计」—— 诊断仪器自身失真（缺陷确认于 2026-10-08）。
        var toolActivities = activities
            .Where(a =>
                (a.Metadata is not null && a.Metadata.TryGetValue("tool_name", out var name) &&
                 name.Contains(toolName, StringComparison.OrdinalIgnoreCase))
                || (a.Operation is not null && a.Operation.Contains(toolName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (toolActivities.Count == 0)
        {
            // 名不副实（与已删除的 total_activities_in_db 同一类）：旧键 available_tool_names 的值是
            // 「本窗口记录到的 tool_name 去重」，不是「可用工具」。实测窗口里同时出现 write 与 file_write，
            // 而可调用 id 是 file_write —— write 只是内部/历史别名，所以名单里的名字未必可调用。
            // 名字必须限定在窗口内；并且多取一条来判定截断：旧实现 Take(30) 静默截断，
            // 调用方会把「只见到 30 个」读成「只有 30 个」。
            const int ToolNameListLimit = 30;
            var toolNamesInWindow = activities
                .Where(a => a.Metadata is not null && a.Metadata.TryGetValue("tool_name", out _))
                .Select(a => a.Metadata!["tool_name"])
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct()
                .ToList();
            var toolNamesInWindowTruncated = toolNamesInWindow.Count > ToolNameListLimit;
            var toolNamesInWindowSample = toolNamesInWindow.Take(ToolNameListLimit).ToList();
            return JsonSerializer.Serialize(new
            {
                tool_name = toolName,
                total_calls = 0,
                // 「窗口内没找到调用」不等于「工具不存在」：实测 send_message 全表 0 条，而它刚刚成功发出过消息，
                // 说明该表并不覆盖所有工具。旧文案 "Tool 'X' not found" 会被读成「工具没注册」——
                // 我自己就据此误判过一次。文案必须把结论限定在窗口内，并指名下一步去哪里确认。
                hint = $"No invocation of '{toolName}' in the last {activities.Count} RuntimeActivity record(s). " +
                       "Zero hits is a statement about this window, not about the tool: the scan covers the " +
                       "tool_runner component only and not every tool is recorded here. " +
                       "Confirm registration separately (tools.jsonl / tool catalog) before concluding anything.",
                diagnostics = new
                {
                    // 只上报一个键。旧键 total_activities_in_db 的值其实是窗口内条数，名字却宣称「库内总数」；
                    // 两键并存时实测恒等，读的人会以为后者是前者的一部分。名不副实的键已删除 ——
                    // 真要报库内总数，得先给 IRuntimeActivitySink 加计数能力，不要为「兼容」把它加回来。
                    activities_in_window = activities.Count,
                    query_component = RuntimeActivityComponents.ToolRunner,
                    tool_names_in_window = toolNamesInWindowSample,
                    tool_names_in_window_truncated = toolNamesInWindowTruncated
                }
            });
        }

        var successCount = toolActivities.Count(a =>
            string.Equals(a.Status, RuntimeActivityStatuses.Succeeded, StringComparison.OrdinalIgnoreCase));
        var failCount = toolActivities.Count(a =>
            string.Equals(a.Status, RuntimeActivityStatuses.Failed, StringComparison.OrdinalIgnoreCase));
        var avgDuration = toolActivities.Average(a => a.DurationMs ?? 0);
        var maxDuration = toolActivities.Max(a => a.DurationMs ?? 0);

        // 静默截断（与已修的 tool_names Take(30) 同一类）：旧实现直接 Take(5)，调用方只看到 5 条，
        // 无从知道还有多少种错误被丢掉。实测整表里 search_grep 有 16 种不同错误、file_read 13 种、
        // shell 11 种 —— 窗口一旦积累到 5 种以上就会无声丢弃。改为先聚合全量、再取前 5，
        // 并把「共有几种」与「是否被截断」如实上报。
        const int CommonErrorLimit = 5;
        var allErrorGroups = toolActivities
            .Where(a => !string.IsNullOrWhiteSpace(a.ErrorMessage))
            .GroupBy(a => TruncateError(a.ErrorMessage!))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal) // 同计数时给稳定次序，避免每次查询顺序漂移
            .ToList();
        var errors = allErrorGroups
            .Take(CommonErrorLimit)
            .Select(g => new { message = g.Key, count = g.Count() })
            .ToList();

        var sampleRange = SampleTimeRange(activities);

        return JsonSerializer.Serialize(new
        {
            tool_name = toolName,
            total_calls = toolActivities.Count,
            success_count = successCount,
            failure_count = failCount,
            success_rate = toolActivities.Count > 0
                ? Math.Round((double)successCount / toolActivities.Count, 3)
                : 0,
            avg_duration_ms = Math.Round(avgDuration, 1),
            max_duration_ms = maxDuration,
            common_errors = errors,
            // 被截掉的部分必须可见，否则「只见到 5 种」会被读成「只有 5 种」。
            common_errors_distinct_total = allErrorGroups.Count,
            common_errors_truncated = allErrorGroups.Count > CommonErrorLimit,
            // 统计口径：上面的数字覆盖「本样本内匹配到的全部活动」，不是「最近 limit 次」。
            sample = new
            {
                activities_queried = activities.Count,
                sample_limit_requested = requestedSampleLimit,
                sample_limit_effective = effectiveSampleLimit,
                tool_activities_matched = toolActivities.Count,
                sample_truncated_by_sink_limit = activities.Count >= effectiveSampleLimit,
                sample_oldest_utc = sampleRange.OldestUtc,
                sample_newest_utc = sampleRange.NewestUtc,
            }
        });
    }

    /// <summary>
    /// 样本的时间范围（UTC，到秒）。为空表示样本没有可用时间戳。
    /// <para>
    /// <b>为什么必须报：</b><c>tool_stats</c> 只读 sink 窗口（最多 500 条），窗口里的「最近」是相对记录流而言，
    /// 不是相对当下。记录源一旦停写，同样一份 500 条样本会被读成「刚刚发生的 500 次调用」——
    /// 2026-11-26 实测 <c>tool_runner</c> 自 11-24 06:36Z 起无新记录，而 <c>tool_stats</c> 照旧输出
    /// success_rate / avg_duration_ms，看不出任何陈旧迹象。缺这两个时间戳，仪器就在替调用方断言「这是现状」。
    /// </para>
    /// </summary>
    private static (string? OldestUtc, string? NewestUtc) SampleTimeRange(IReadOnlyList<RuntimeActivity> activities)
    {
        if (activities.Count == 0)
            return (null, null);

        return (FormatUtc(activities.Min(a => a.StartedAtUtc)), FormatUtc(activities.Max(a => a.StartedAtUtc)));

        static string FormatUtc(DateTimeOffset value)
            => value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
    }

    /// <summary>
    /// <c>tool_stats</c> 概览：把样本内**全部**带 <c>tool_name</c> 元数据的活动按工具聚合排名。
    /// <para>
    /// 排序稳定：失败数降序 → 调用数降序 → 工具名（OrdinalIgnoreCase）升序；<c>limit</c> 只约束返回的工具条数，
    /// 不改变聚合口径。缺少 <c>tool_name</c> 元数据的活动不入排名，但其数量如实上报
    /// （<c>activities_without_tool_name</c>），不假装它们不是工具调用。
    /// </para>
    /// </summary>
    private static string BuildToolStatsOverview(
        IReadOnlyList<RuntimeActivity> activities,
        int limit,
        int requestedSampleLimit,
        int effectiveSampleLimit,
        string? queriedComponent)
    {
        var named = activities
            .Where(a => a.Metadata is not null
                        && a.Metadata.TryGetValue("tool_name", out var n)
                        && !string.IsNullOrWhiteSpace(n))
            .Select(a => new { Name = a.Metadata!["tool_name"], Activity = a })
            .ToList();

        var tools = named
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                tool_name = g.Key,
                total_calls = g.Count(),
                success_count = g.Count(x => string.Equals(
                    x.Activity.Status, RuntimeActivityStatuses.Succeeded, StringComparison.OrdinalIgnoreCase)),
                failure_count = g.Count(x => string.Equals(
                    x.Activity.Status, RuntimeActivityStatuses.Failed, StringComparison.OrdinalIgnoreCase)),
                avg_duration_ms = Math.Round(g.Average(x => x.Activity.DurationMs ?? 0), 1),
                max_duration_ms = g.Max(x => x.Activity.DurationMs ?? 0),
            })
            .Select(x => new
            {
                x.tool_name,
                x.total_calls,
                x.success_count,
                x.failure_count,
                success_rate = x.total_calls > 0
                    ? Math.Round((double)x.success_count / x.total_calls, 3)
                    : 0,
                x.avg_duration_ms,
                x.max_duration_ms,
            })
            .OrderByDescending(x => x.failure_count)
            .ThenByDescending(x => x.total_calls)
            .ThenBy(x => x.tool_name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

        var sampleRange = SampleTimeRange(activities);

        return JsonSerializer.Serialize(new
        {
            mode = "overview",
            tools,
            tool_count_returned = tools.Count,
            tools_in_sample = named
                .Select(x => x.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count(),
            activities_without_tool_name = activities.Count - named.Count,
            hint = tools.Count == 0
                ? queriedComponent is null
                    ? "No activity in the sample carries a 'tool_name' metadata entry, so no per-tool ranking can be produced."
                    : $"No tool-runner activity in the sample carries a 'tool_name' metadata entry; component '{queriedComponent}' was queried."
                : null,
            sample = new
            {
                activities_queried = activities.Count,
                sample_limit_requested = requestedSampleLimit,
                sample_limit_effective = effectiveSampleLimit,
                sample_truncated_by_sink_limit = activities.Count >= effectiveSampleLimit,
                sample_oldest_utc = sampleRange.OldestUtc,
                sample_newest_utc = sampleRange.NewestUtc,
                query_component = queriedComponent,
            }
        });
    }

    private async Task<string> GetSlowestToolsAsync(int limit, CancellationToken ct)
    {
        if (_activitySink is null)
            return JsonSerializer.Serialize(new { error = "Runtime activity sink is not available in this environment." });

        var query = new RuntimeActivityQuery
        {
            Component = null, // query all components — Smart* tools use SmartToolWrapper, traditional tools use ToolRunner
            Limit = 500
        };

        var activities = await _activitySink.QueryAsync(query, ct);

        var slowestTools = activities
            .Where(a => a.DurationMs.HasValue && !string.IsNullOrWhiteSpace(a.Operation))
            .GroupBy(a => a.Metadata is not null && a.Metadata.TryGetValue("tool_name", out var tn) ? tn : a.Operation!)
            .Select(g => new
            {
                tool = g.Key,
                avg_ms = Math.Round(g.Average(a => a.DurationMs!.Value), 1),
                max_ms = g.Max(a => a.DurationMs!.Value),
                calls = g.Count()
            })
            .OrderByDescending(x => x.avg_ms)
            .Take(limit)
            .ToList();

        if (slowestTools.Count == 0)
            return JsonSerializer.Serialize(new
            {
                slowest_tools = new object[0],
                hint = "No tool duration data available. The activity sink may not have tool_runner events yet."
            });

        return JsonSerializer.Serialize(new { slowest_tools = slowestTools });
    }

    private async Task<string> GetGoodputAttributionAsync(string? goalRunId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var goodputSvc = scope.ServiceProvider.GetService<IGoodputAttributionService>();

        if (goodputSvc is null)
            return JsonSerializer.Serialize(new { error = "Goodput attribution service is not available." });

        if (string.IsNullOrWhiteSpace(goalRunId))
            return JsonSerializer.Serialize(new
            {
                error = "goal_run_id is required for goodput_attribution action.",
                hint = "Use the current goal run id from the GOAL layer."
            });

        try
        {
            var report = await goodputSvc.GetGoalReportAsync(goalRunId, maxScanRows: 20000, ct);

            return JsonSerializer.Serialize(new
            {
                goal_run_id = report.GoalRunId,
                iteration_count = report.IterationCount,
                iterations_without_usage = report.IterationsWithoutUsage,
                trace_count = report.TraceCount,
                scanned_usage_rows = report.ScannedUsageRows,
                unattributed_scanned_rows = report.UnattributedScannedRows,
                savings_claimable = report.SavingsClaimable,
                totals = new
                {
                    usage_rows = report.Totals.UsageRows,
                    prompt_tokens = report.Totals.PromptTokens,
                    completion_tokens = report.Totals.CompletionTokens,
                    cache_hit_tokens = report.Totals.CacheHitTokens,
                    cache_miss_tokens = report.Totals.CacheMissTokens,
                    priced_cost = report.Totals.PricedCost,
                    zero_cost_with_tokens_rows = report.Totals.ZeroCostWithTokensRows,
                },
                traces = report.Traces.Select(t => new
                {
                    trace_id = t.TraceId,
                    rounds = t.Rounds,
                    iteration_count = t.IterationCount,
                    pending_iterations = t.PendingIterations,
                    ledger_consistency = t.LedgerConsistency,
                    usage_rows = t.Totals.UsageRows,
                    prompt_tokens = t.Totals.PromptTokens,
                    cache_miss_tokens = t.Totals.CacheMissTokens,
                    priced_cost = t.Totals.PricedCost,
                    provider_model_ids = t.ProviderModelIds,
                }),
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = $"goodput_attribution failed: {ex.Message}" });
        }
    }

    private async Task<string> GetCacheHealthAsync(string? sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var cacheSvc = scope.ServiceProvider.GetService<ICacheDiagnosticsService>();

        if (cacheSvc is null)
            return JsonSerializer.Serialize(new { error = "Cache diagnostics service is not available." });

        if (string.IsNullOrWhiteSpace(sessionId))
            return JsonSerializer.Serialize(new
            {
                error = "session_id is required for cache_health action.",
                hint = "Use your current session id from the RUNTIME layer (Session field)."
            });

        try
        {
            var report = await cacheSvc.GetSessionReportAsync(sessionId, limit: 50, ct);

            return JsonSerializer.Serialize(new
            {
                session_id = report.SessionId,
                analyzed_events = report.AnalyzedEventCount,
                distinct_prefix_hashes = report.DistinctPrefixHashCount,
                status = report.Status,
                average_cache_hit_rate = report.AverageCacheHitRate,
                cache_hit_tokens = report.CacheHitTokens,
                cache_miss_tokens = report.CacheMissTokens,
                cache_eligible_tokens = report.CacheEligibleTokens,
                first_churn_reason = report.FirstChurnReason,
                first_churn_source = report.FirstChurnSource,
                turns = report.Turns.Take(10).Select(t => new
                {
                    source_type = t.SourceType,
                    source_id = t.SourceId,
                    prefix_hash = t.PrefixHash?[..Math.Min(12, t.PrefixHash.Length)],
                    hit_rate = t.CacheHitRate,
                    cost = t.TotalCost
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                error = "Failed to query cache health.",
                detail = ex.Message
            });
        }
    }

        private async Task<string> GetSubAgentStatsAsync(
        AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (_subAgentDiagnostics is null)
            return JsonSerializer.Serialize(new
            {
                error = "Sub-agent diagnostics service is not available in this environment."
            });

        var workspaceId = args.WorkspaceId ?? context.WorkspaceId;
        var agentInstanceId = args.AgentInstanceId ?? context.AgentInstanceId;
        var hoursBack = Math.Clamp(args.HoursBack ?? 24, 1, 720);
        var maxRuns = Math.Clamp(args.MaxRuns ?? 50, 1, 1000);

        try
        {
            var request = new SubAgentDiagnosticsRequest
            {
                WorkspaceId = workspaceId,
                AgentInstanceId = agentInstanceId,
                HoursBack = hoursBack,
                MaxRuns = maxRuns,
            };

            var report = await _subAgentDiagnostics.GetDiagnosticsAsync(request, ct);

            var totalRuns = report.Overall.TotalRuns;
            var totalSucceeded = report.Overall.SuccessCount;
            double rate = totalRuns > 0 ? (double)totalSucceeded / totalRuns * 100 : 0;

            var totalTimeout = report.ByRole.Sum(r => r.FailureTimeoutCount);
            var totalToolError = report.ByRole.Sum(r => r.ToolErrorCount);
            var totalLlmError = report.ByRole.Sum(r => r.LlmErrorCount);
            var totalGuardrail = report.ByRole.Sum(r => r.GuardrailBlockedCount);
            var totalUnknown = report.ByRole.Sum(r => r.UnknownErrorCount);

            var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = false,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });

            return $"Success rate: {rate:F1}% ({totalSucceeded}/{totalRuns})\n" +
                   $"Failure breakdown: timeout={totalTimeout}, tool_error={totalToolError}, llm_error={totalLlmError}, guardrail_blocked={totalGuardrail}, unknown={totalUnknown}\n\n" + json;
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                error = "Failed to query sub-agent diagnostics.",
                detail = ex.Message,
            });
        }
    }

    private async Task<string> GetCompactionStatsAsync(AgentDiagnosticsArgs args, int limit, CancellationToken ct)
    {
        var logDir = _dataPaths is not null
            ? _dataPaths.DiagnosticsLogsRoot
            : Path.Combine(Directory.GetCurrentDirectory(), "data");
        var logPath = Path.Combine(logDir, "compaction-log.jsonl");

        if (!File.Exists(logPath))
            return JsonSerializer.Serialize(new { compactions = Array.Empty<object>(), hint = "No compaction log found." });

        try
        {
            var lines = await File.ReadAllLinesAsync(logPath, ct);
            var entries = new List<JsonElement>();
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (!string.IsNullOrWhiteSpace(args.SessionId)
                        && root.TryGetProperty("sessionId", out var sid)
                        && sid.GetString() != args.SessionId)
                        continue;
                    if (!string.IsNullOrWhiteSpace(args.WorkspaceId)
                        && root.TryGetProperty("workspaceId", out var wid)
                        && wid.GetString() != args.WorkspaceId)
                        continue;

                    entries.Add(root.Clone());
                }
                catch { /* skip malformed lines */ }
            }

            var totalCompactions = entries.Count;
            var recent = entries.TakeLast(limit).Reverse().ToList();

            double avgRatio = 0;
            double avgDuration = 0;
            int totalMessagesCompacted = 0;
            if (totalCompactions > 0)
            {
                avgRatio = Math.Round(entries.Average(e =>
                    e.TryGetProperty("compactionRatio", out var r) ? r.GetDouble() : 0), 3);
                avgDuration = Math.Round(entries.Average(e =>
                    e.TryGetProperty("durationMs", out var d) ? d.GetDouble() : 0), 1);
                totalMessagesCompacted = entries.Sum(e =>
                    e.TryGetProperty("compactedMessageCount", out var c) ? c.GetInt32() : 0);
            }

            return JsonSerializer.Serialize(new
            {
                totalCompactions,
                avgCompactionRatio = avgRatio,
                avgDurationMs = avgDuration,
                totalMessagesCompacted,
                compactions = recent.Select(e => new
                {
                    timestamp = e.TryGetProperty("timestamp", out var ts) ? ts.GetString() : null,
                    compactionId = e.TryGetProperty("compactionId", out var ci) ? ci.GetString() : null,
                    sessionId = e.TryGetProperty("sessionId", out var s) ? s.GetString() : null,
                    workspaceId = e.TryGetProperty("workspaceId", out var w) ? w.GetString() : null,
                    agentId = e.TryGetProperty("agentId", out var a) ? a.GetString() : null,
                    mode = e.TryGetProperty("mode", out var m) ? m.GetString() : null,
                    beforeTokens = e.TryGetProperty("beforeTokens", out var bt) ? bt.GetInt32() : 0,
                    afterTokens = e.TryGetProperty("afterTokens", out var at) ? at.GetInt32() : 0,
                    compactionRatio = e.TryGetProperty("compactionRatio", out var cr) ? cr.GetDouble() : 0,
                    durationMs = e.TryGetProperty("durationMs", out var dm) ? dm.GetInt64() : 0,
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "Failed to read compaction log.", detail = ex.Message });
        }
    }

    private async Task<string> GetLatencyBreakdownAsync(AgentDiagnosticsArgs args, CancellationToken ct)
    {
        var runId = args.RunId;
        if (string.IsNullOrWhiteSpace(runId))
            return JsonSerializer.Serialize(new { error = "run_id is required for latency_breakdown action." });

        if (_subAgentDiagnostics is null)
            return JsonSerializer.Serialize(new { error = "Sub-agent diagnostics service is not available." });

        try
        {
            var breakdown = await _subAgentDiagnostics.GetRunLatencyBreakdownAsync(runId, ct);
            if (breakdown is null)
                return JsonSerializer.Serialize(new { error = $"Run '{runId}' not found or has no events.", hint = "Check that the runId is correct and the run has completed." });

            return JsonSerializer.Serialize(breakdown, new JsonSerializerOptions
            {
                WriteIndented = false,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "Failed to compute latency breakdown.", detail = ex.Message });
        }
    }

        private async Task<string> GetTokenBreakdownAsync(AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            var sessionId = args.SessionId ?? context.SessionId;

            // 优先从内存 ContextUsageSnapshotStore 获取
            using var scope = _scopeFactory.CreateScope();
            var snapshotStore = scope.ServiceProvider.GetService<ContextUsageSnapshotStore>();

            if (snapshotStore is not null && !string.IsNullOrWhiteSpace(sessionId)
                && snapshotStore.TryGet(sessionId, out var snapshot) && snapshot is not null)
            {
                return JsonSerializer.Serialize(new
                {
                    source = "memory",
                    session_id = sessionId,
                    recorded_at = snapshot.RecordedAt,
                    message_tokens = snapshot.MessageTokens,
                    tool_definition_tokens = snapshot.ToolDefinitionTokens,
                    system_message_tokens = snapshot.SystemMessageTokens,
                    history_message_tokens = snapshot.HistoryMessageTokens,
                    total_estimated_tokens = snapshot.UsedTokens,
                    message_count = snapshot.MessageCount,
                    tool_count = snapshot.ToolCount,
                    confidence = snapshot.Confidence,
                }, new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }

            // 回退到 Platform 通过 Core repository contract 暴露的最新持久化记录。
            var usageRepository = scope.ServiceProvider.GetService<ITokenUsageEventRepository>();
            var latest = usageRepository is null || string.IsNullOrWhiteSpace(sessionId)
                ? null
                : await usageRepository.GetLatestLayerDiagnosticsAsync(sessionId, ct);

            if (latest is not null)
            {
                return JsonSerializer.Serialize(new
                {
                    source = "db",
                    session_id = latest.SessionId,
                    recorded_at = latest.OccurredAtUtc,
                    message_tokens = latest.MessageTokens,
                    tool_definition_tokens = latest.ToolDefinitionTokens,
                    system_message_tokens = latest.SystemMessageTokens,
                    history_message_tokens = latest.HistoryMessageTokens,
                    prompt_tokens = latest.PromptTokens,
                    completion_tokens = latest.CompletionTokens,
                }, new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }

            return JsonSerializer.Serialize(new { error = "No token breakdown data available for this session.", session_id = sessionId });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "Failed to compute token breakdown.", detail = ex.Message });
        }
    }

    private async Task<string> GetEntropyProbeAsync(AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            var sessionId = args.SessionId ?? context.SessionId;

            // 优先从内存 ContextUsageSnapshotStore 获取
            using var scope = _scopeFactory.CreateScope();
            var snapshotStore = scope.ServiceProvider.GetService<ContextUsageSnapshotStore>();

            if (snapshotStore is not null && !string.IsNullOrWhiteSpace(sessionId)
                && snapshotStore.TryGet(sessionId, out var snapshot) && snapshot is not null)
            {
                return JsonSerializer.Serialize(new
                {
                    source = "memory",
                    session_id = sessionId,
                    recorded_at = snapshot.RecordedAt,
                    system_message_entropy = snapshot.SystemMessageEntropy,
                    history_message_entropy = snapshot.HistoryMessageEntropy,
                    tool_definition_entropy = snapshot.ToolDefinitionEntropy,
                    message_count = snapshot.MessageCount,
                    tool_count = snapshot.ToolCount,
                    total_estimated_tokens = snapshot.UsedTokens,
                }, new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }

            // 回退到 Platform 通过 Core repository contract 暴露的最新持久化记录。
            var usageRepository = scope.ServiceProvider.GetService<ITokenUsageEventRepository>();
            var latest = usageRepository is null || string.IsNullOrWhiteSpace(sessionId)
                ? null
                : await usageRepository.GetLatestEntropyDiagnosticsAsync(sessionId, ct);

            if (latest is not null)
            {
                return JsonSerializer.Serialize(new
                {
                    source = "db",
                    session_id = latest.SessionId,
                    recorded_at = latest.OccurredAtUtc,
                    system_message_entropy = latest.SystemMessageEntropy,
                    history_message_entropy = latest.HistoryMessageEntropy,
                    tool_definition_entropy = latest.ToolDefinitionEntropy,
                    message_tokens = latest.MessageTokens,
                    tool_definition_tokens = latest.ToolDefinitionTokens,
                }, new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }

            return JsonSerializer.Serialize(new { error = "No entropy probe data available for this session.", session_id = sessionId });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "Failed to compute entropy probe.", detail = ex.Message });
        }
    }

    private async Task<string> GetContextHealthAsync(AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            var sessionId = args.SessionId ?? context.SessionId;
            var workspaceId = args.WorkspaceId ?? context.WorkspaceId;
            var agentInstanceId = args.AgentInstanceId ?? context.AgentInstanceId;

            if (string.IsNullOrWhiteSpace(sessionId)
                || string.IsNullOrWhiteSpace(workspaceId)
                || string.IsNullOrWhiteSpace(agentInstanceId))
            {
                return JsonSerializer.Serialize(new
                {
                    error = "session_id, workspace_id, and agent_instance_id are required for the context_health action.",
                    hint = "Use your current session id, workspace id, and agent instance id from the RUNTIME layer."
                });
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var capacityResolver = scope.ServiceProvider.GetService<IContextCapacityResolver>();
            var compactionService = scope.ServiceProvider.GetService<IContextCompactionService>();

            if (capacityResolver is null || compactionService is null)
                return JsonSerializer.Serialize(new { error = "Context capacity/compaction services are not available in this environment." });

            var capacity = await capacityResolver.ResolveAsync(workspaceId, agentInstanceId, ct);
            if (capacity is null)
            {
                return JsonSerializer.Serialize(new
                {
                    error = "Unable to resolve the context window capacity for this agent.",
                    hint = "Check the agent template's LLM model configuration."
                });
            }

            var health = await compactionService.GetHealthAsync(
                sessionId,
                ct,
                contextWindowTokens: capacity.ContextWindowTokens,
                maxOutputTokens: capacity.MaxOutputTokens,
                maxInputTokens: capacity.MaxInputTokens);

            return JsonSerializer.Serialize(health, new JsonSerializerOptions
            {
                WriteIndented = false,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "Failed to compute context health.", detail = ex.Message });
        }
    }

    // ── Diagnoser ──────────────────────────────────────────────────

    /// <summary>
    /// 先采集四个维度的聚合量，再交给纯函数诊断引擎。
    /// 任一维度不可用时通过 *Error 字段显式传入，引擎会记为 source.unavailable 发现，
    /// 绝不把「查不到」当成「没问题」。
    /// </summary>
    private async Task<string> GetDiagnosisAsync(
        AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var input = await CollectDiagnosisInputAsync(args, context, ct);
        var report = RuntimeDiagnosisEngine.Diagnose(input);
        return JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        });
    }

    private async Task<DiagnosisInput> CollectDiagnosisInputAsync(
        AgentDiagnosticsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var sessionId = args.SessionId ?? context.SessionId;
        var workspaceId = args.WorkspaceId ?? context.WorkspaceId;
        var agentInstanceId = args.AgentInstanceId ?? context.AgentInstanceId;
        var hoursBack = Math.Clamp(args.HoursBack ?? 24, 1, 720);
        var maxRuns = Math.Clamp(args.MaxRuns ?? 50, 1, 1000);

        // 1) 工具维度：只查一次活动流，在内存里分组，避免逐工具重复查询。
        var tools = new List<DiagnosisToolMetric>();
        var totalActivities = 0;
        DateTimeOffset? windowStart = null;
        DateTimeOffset? windowEnd = null;

        if (_activitySink is not null)
        {
            var activities = await _activitySink.QueryAsync(new RuntimeActivityQuery { Limit = 2000 }, ct);
            totalActivities = activities.Count;

            // 工具指标必须**单独按组件查询**：混合活动流的「最近 N 条」经常被 LLM 调用、
            // 消息投递等占满，tool_name 一条都采不到 ⇒ diagnose 会报 healthy 却零工具证据。
            // （tool_stats 路径早已按 ToolRunner 过滤，这里漏了同一修正，2026-11-19 实测暴露。）
            var toolActivities = (await _activitySink.QueryAsync(
                    new RuntimeActivityQuery { Component = RuntimeActivityComponents.ToolRunner, Limit = 2000 }, ct))
                .Where(a => a.Metadata is not null
                            && a.Metadata.TryGetValue("tool_name", out var name)
                            && !string.IsNullOrWhiteSpace(name))
                .ToList();

            if (toolActivities.Count > 0)
            {
                var stamps = toolActivities.Select(a => a.StartedAtUtc).ToList();
                windowStart = stamps.Min();
                windowEnd = stamps.Max();
            }

            tools = toolActivities
                .GroupBy(a => a.Metadata!["tool_name"], StringComparer.Ordinal)
                .Select(g => new DiagnosisToolMetric(
                    g.Key,
                    g.Count(),
                    g.Count(a => string.Equals(
                        a.Status, RuntimeActivityStatuses.Failed, StringComparison.OrdinalIgnoreCase)),
                    g.Average(a => a.DurationMs ?? 0),
                    g.Max(a => a.DurationMs ?? 0),
                    g.Where(a => !string.IsNullOrWhiteSpace(a.ErrorMessage))
                        .GroupBy(a => TruncateError(a.ErrorMessage!))
                        .OrderByDescending(x => x.Count())
                        .Take(5)
                        .Select(x => new DiagnosisErrorBucket(x.Key, x.Count()))
                        .ToList()))
                .ToList();
        }

        // 2) 缓存：会话级，必须带 session_id。
        double? cacheHitRate = null;
        int? cacheAnalyzed = null;
        string? cacheError = null;
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var cacheSvc = scope.ServiceProvider.GetService<ICacheDiagnosticsService>();
            if (cacheSvc is null)
            {
                cacheError = "Cache diagnostics service is not available in this environment.";
            }
            else if (string.IsNullOrWhiteSpace(sessionId))
            {
                cacheError = "session_id is required to query cache health.";
            }
            else
            {
                try
                {
                    var cacheReport = await cacheSvc.GetSessionReportAsync(sessionId, limit: 50, ct);
                    cacheHitRate = cacheReport.AverageCacheHitRate;
                    cacheAnalyzed = cacheReport.AnalyzedEventCount;
                }
                catch (Exception ex)
                {
                    cacheError = ex.Message;
                }
            }
        }

        // 3) 上下文健康。
        double? contextUsage = null;
        string? contextState = null;
        string? contextError = null;
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var capacityResolver = scope.ServiceProvider.GetService<IContextCapacityResolver>();
            var compactionService = scope.ServiceProvider.GetService<IContextCompactionService>();

            if (capacityResolver is null || compactionService is null)
            {
                contextError = "Context capacity/compaction services are not available in this environment.";
            }
            else if (string.IsNullOrWhiteSpace(sessionId)
                     || string.IsNullOrWhiteSpace(workspaceId)
                     || string.IsNullOrWhiteSpace(agentInstanceId))
            {
                contextError = "session_id, workspace_id, and agent_instance_id are required.";
            }
            else
            {
                try
                {
                    var capacity = await capacityResolver.ResolveAsync(workspaceId, agentInstanceId, ct);
                    if (capacity is null)
                    {
                        contextError = "Unable to resolve the context window capacity for this agent.";
                    }
                    else
                    {
                        var health = await compactionService.GetHealthAsync(
                            sessionId,
                            ct,
                            contextWindowTokens: capacity.ContextWindowTokens,
                            maxOutputTokens: capacity.MaxOutputTokens,
                            maxInputTokens: capacity.MaxInputTokens);
                        contextUsage = health.UsageRatio;
                        contextState = health.State.ToString();
                    }
                }
                catch (Exception ex)
                {
                    contextError = ex.Message;
                }
            }
        }

        // 4) 子代理：唯一自带真实时间窗的数据源。
        var subAgentTotalRuns = 0;
        var subAgentSuccessRuns = 0;
        string? subAgentError = null;
        if (_subAgentDiagnostics is null)
        {
            subAgentError = "Sub-agent diagnostics service is not available in this environment.";
        }
        else if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(agentInstanceId))
        {
            subAgentError = "workspace_id and agent_instance_id are required.";
        }
        else
        {
            try
            {
                var subReport = await _subAgentDiagnostics.GetDiagnosticsAsync(new SubAgentDiagnosticsRequest
                {
                    WorkspaceId = workspaceId,
                    AgentInstanceId = agentInstanceId,
                    HoursBack = hoursBack,
                    MaxRuns = maxRuns,
                }, ct);
                subAgentTotalRuns = subReport.Overall.TotalRuns;
                subAgentSuccessRuns = subReport.Overall.SuccessCount;
            }
            catch (Exception ex)
            {
                subAgentError = ex.Message;
            }
        }

        return new DiagnosisInput
        {
            TotalActivities = totalActivities,
            WindowStartUtc = windowStart,
            WindowEndUtc = windowEnd,
            Tools = tools,
            CacheHitRate = cacheHitRate,
            CacheAnalyzedEvents = cacheAnalyzed,
            CacheError = cacheError,
            ContextUsageRatio = contextUsage,
            ContextState = contextState,
            ContextError = contextError,
            SubAgentTotalRuns = subAgentTotalRuns,
            SubAgentSuccessRuns = subAgentSuccessRuns,
            // SubAgentDiagnosticsReport 目前不暴露预算耗尽计数，因此传 null 表示未知。
            SubAgentBudgetExhausted = null,
            SubAgentHoursBack = hoursBack,
            SubAgentError = subAgentError,
            // 装配隔离与调用样本无关：工具没装配起来，调用统计里永远看不到它。
            ActivationFailures = _toolActivation?.Failures ?? [],
        };
    }

    private static string TruncateError(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "(empty)";
        return message.Length > 120 ? message[..120] + "..." : message;
    }

    // P2「运行身份」：外部控制器部署 / 重启之后，Agent 必须能独立核实「当前进程到底加载了哪份产物」，
    // 否则「重启了但没换程序集」这类缺口只能靠外部探针发现。这里只报告进程与已加载程序集的事实
    // （路径、大小、写入时间、SHA-256、MVID、InformationalVersion），不回显凭据、环境变量或机器标识。
    private static string GetRuntimeIdentity(AgentDiagnosticsArgs args)
    {
        using var process = Process.GetCurrentProcess();
        var assemblies = new List<AssemblyIdentity>();
        var entry = Assembly.GetEntryAssembly();
        if (entry is not null)
            assemblies.Add(DescribeAssemblyIdentity(entry, "entry"));
        assemblies.Add(DescribeAssemblyIdentity(typeof(AgentDiagnosticsTool).Assembly, "runtime"));

        var report = new RuntimeIdentityReport(
            new ProcessIdentity(
                process.Id,
                TryGetProcessStartUtc(process),
                Environment.Is64BitProcess,
                process.WorkingSet64,
                AppContext.BaseDirectory),
            new RuntimeHostIdentity(
                RuntimeInformation.FrameworkDescription,
                RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(),
                Environment.Version.ToString()),
            assemblies,
            DescribeTargetIdentity(args.AssemblyPath),
            DescribeRepositoryFreshness(assemblies),
            DescribeVocabularyIdentity());

        return JsonSerializer.Serialize(report, RuntimeIdentityJsonOptions);
    }

    /// <summary>
    /// 「部署新鲜度」：把每个已加载程序集的写入时间与仓库 HEAD 的提交时间比对。
    ///
    /// 为什么必须由工具自己算：2026-10-19 我连续多次把「部署滞后」误判成「源码缺陷」——
    /// 进程重启过 ≠ 重新编译过；文件 mtime ≠ 提交先后；DLL 里出现类型名字符串还可能只是 TypeRef。
    /// 唯一可靠的判据是「产物写入时间 vs 产出它的提交时间」。把它做成机器可读字段，
    /// 就不用每次靠人肉推导，也不会再把「没部署」当成「代码坏了」。
    /// </summary>
    private static VocabularyIdentity DescribeVocabularyIdentity()
    {
        try
        {
            var diagnostic = ContextUsageSnapshotStore.DescribeTokenization();
            var models = new List<ModelVocabularyStatus>();
            foreach (var model in diagnostic.Models)
            {
                models.Add(new ModelVocabularyStatus(model.Identity, model.IsExact, model.FallbackReason));
            }

            // 只报「目录是否存在」而不报目录：路径里含资源文件名，而本工具的输出契约
            // （RuntimeIdentity_DoesNotEchoSecrets）禁止回显 "token" 子串。只给存在性已经够分辨
            // 「没配」与「配了但文件不在」。
            return new VocabularyIdentity(
                diagnostic.AssetSource,
                !string.IsNullOrWhiteSpace(diagnostic.AssetDirectory),
                models,
                null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 诊断面自己不能变成故障源：拿不到就说拿不到，不猜一个「大概是回退」。
            return new VocabularyIdentity("probe-failed", false, [], ex.GetType().Name);
        }
    }

    private static RepositoryFreshness DescribeRepositoryFreshness(IReadOnlyList<AssemblyIdentity> assemblies)
    {
        var root = TryFindRepositoryRoot(AppContext.BaseDirectory);
        if (root is null)
        {
            return new RepositoryFreshness(null, null, null, null, "unknown", "repository-not-found", []);
        }

        if (!TryReadRepositoryHead(root, out var head, out var reason))
        {
            return new RepositoryFreshness(root, null, null, null, "unknown", reason, []);
        }

        var evaluated = assemblies
            .Select(assembly => new AssemblyFreshness(
                assembly.Role,
                assembly.Name,
                assembly.File?.LastWriteTimeUtc,
                EvaluateFreshness(assembly.File?.LastWriteTimeUtc, head.CommittedAtUtc)))
            .ToArray();

        var overall = evaluated.Any(item => item.Verdict == "deployed-before-head")
            ? "deployed-before-head"
            : evaluated.All(item => item.Verdict == "at-or-after-head")
                ? "at-or-after-head"
                : "unknown";

        return new RepositoryFreshness(root, head.Sha, head.CommittedAtUtc, head.Subject, overall, null, evaluated);
    }

    /// <summary>
    /// 单个产物相对 HEAD 的判定。1 秒容差：文件系统时间戳精度与签出顺序会让「同一秒」不可靠，
    /// 因此只有**严格早于 HEAD 提交时间 1 秒以上**才算「部署在 HEAD 之前」。
    /// 写入时间用 ISO-8601 字符串（与 <see cref="FileIdentity"/> 一致）；解析不了 ⇒ <c>unknown</c>，不猜。
    /// </summary>
    internal static string EvaluateFreshness(string? lastWriteTimeUtc, DateTimeOffset headCommittedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(lastWriteTimeUtc)
            || !DateTimeOffset.TryParse(lastWriteTimeUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var written))
        {
            return "unknown";
        }

        return written < headCommittedAtUtc.AddSeconds(-1) ? "deployed-before-head" : "at-or-after-head";
    }

    /// <summary>从启动目录向上找 <c>.git</c>；找不到就返回 null（不猜仓库根）。</summary>
    internal static string? TryFindRepositoryRoot(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        try
        {
            var directory = new DirectoryInfo(Path.GetFullPath(startDirectory));
            for (var depth = 0; directory is not null && depth < 16; depth++)
            {
                if (Directory.Exists(Path.Combine(directory.FullName, ".git")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// 读 HEAD（sha / 提交时间 / 标题）。git 不可用、非仓库、超时都**如实**返回失败原因，
    /// 不把「读不到」当成「一致」——否则新鲜度判定会变成假绿。
    /// </summary>
    internal static bool TryReadRepositoryHead(string repositoryRoot, out RepositoryHead head, out string? reason)
    {
        head = null!;
        reason = null;

        try
        {
            using var git = new Process
            {
                StartInfo = new ProcessStartInfo("git")
                {
                    WorkingDirectory = repositoryRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            git.StartInfo.ArgumentList.Add("-C");
            git.StartInfo.ArgumentList.Add(repositoryRoot);
            git.StartInfo.ArgumentList.Add("log");
            git.StartInfo.ArgumentList.Add("-1");
            git.StartInfo.ArgumentList.Add("--format=%H%n%cI%n%s");

            if (!git.Start())
            {
                reason = "git-unavailable";
                return false;
            }

            var stdout = git.StandardOutput.ReadToEnd();
            if (!git.WaitForExit(3000))
            {
                try { git.Kill(entireProcessTree: true); } catch { /* 尽力而为 */ }
                reason = "git-timeout";
                return false;
            }

            if (git.ExitCode != 0)
            {
                reason = $"git-exit-{git.ExitCode}";
                return false;
            }

            var lines = stdout.Replace("\r\n", "\n").Split('\n', 3);
            if (lines.Length < 2
                || string.IsNullOrWhiteSpace(lines[0])
                || !DateTimeOffset.TryParse(lines[1].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var committedAt))
            {
                reason = "git-output-unparsable";
                return false;
            }

            head = new RepositoryHead(lines[0].Trim(), committedAt, lines.Length > 2 ? lines[2].Trim() : string.Empty);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            reason = "git-unavailable";
            return false;
        }
    }

    // 待核实的对象文件（通常是部署目录里的目标产物）：路径缺失或不可读时如实报 error，
    // 不编造大小与哈希，让调用方无法把「读不到」误当成「一致」。
    private static AssemblyTargetIdentity? DescribeTargetIdentity(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var file = DescribeFileIdentity(path);
        return new AssemblyTargetIdentity(
            path,
            file,
            file is null ? "file not found or unreadable" : null);
    }

    private static AssemblyIdentity DescribeAssemblyIdentity(Assembly assembly, string role)
    {
        var name = assembly.GetName();
        string? location = null;
        try
        {
            location = string.IsNullOrWhiteSpace(assembly.Location) ? null : assembly.Location;
        }
        catch (NotSupportedException)
        {
            location = null;
        }

        string? informationalVersion = null;
        string? mvid = null;
        try
        {
            informationalVersion = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            mvid = assembly.ManifestModule.ModuleVersionId.ToString("D");
        }
        catch (NotSupportedException)
        {
            // 动态程序集没有清单模块：保持 null，不猜测。
        }

        return new AssemblyIdentity(
            role, name.Name ?? "unknown", location, DescribeFileIdentity(location), informationalVersion, mvid);
    }

    private static FileIdentity? DescribeFileIdentity(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var info = new FileInfo(path);
            using var stream = File.OpenRead(path);
            return new FileIdentity(
                info.FullName,
                info.Length,
                info.LastWriteTimeUtc.ToString("O"),
                Convert.ToHexString(SHA256.HashData(stream)));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryGetProcessStartUtc(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime().ToString("O");
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions RuntimeIdentityJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}

// ── 运行身份（deployment identity）：只承载可核对的事实，不承载推断 ──
internal sealed record FileIdentity(string Path, long Bytes, string LastWriteTimeUtc, string Sha256);

internal sealed record AssemblyIdentity(
    string Role,
    string Name,
    string? Location,
    FileIdentity? File,
    string? InformationalVersion,
    string? Mvid);

internal sealed record AssemblyTargetIdentity(string Path, FileIdentity? File, string? Error);

internal sealed record ProcessIdentity(
    int Pid,
    string? StartedAtUtc,
    bool Is64Bit,
    long WorkingSetBytes,
    string BaseDirectory);

internal sealed record RuntimeHostIdentity(
    string Framework,
    string Os,
    string ProcessArchitecture,
    string RuntimeVersion);

internal sealed record RuntimeIdentityReport(
    ProcessIdentity Process,
    RuntimeHostIdentity Runtime,
    IReadOnlyList<AssemblyIdentity> Assemblies,
    AssemblyTargetIdentity? Target,
    RepositoryFreshness Freshness,
    VocabularyIdentity Vocabulary);

/// <summary>
/// 「精确词表到底生效了没有」。字段名刻意避开 <c>token</c> 子串：
/// <c>RuntimeIdentity_DoesNotEchoSecrets</c> 把该子串一律当泄密信号。
/// </summary>
internal sealed record VocabularyIdentity(
    string AssetSource,
    bool AssetDirectoryPresent,
    IReadOnlyList<ModelVocabularyStatus> Models,
    string? Error);

internal sealed record ModelVocabularyStatus(string Identity, bool IsExact, string FallbackReason);

/// <summary>
/// 「这份部署是不是在 HEAD 之后产出的」——机器可读的判定，避免把「没部署」误判成「代码坏了」。
/// <c>Verdict</c> 取值：<c>at-or-after-head</c> / <c>deployed-before-head</c> / <c>unknown</c>。
/// 判定不可用时给 <c>Reason</c>（<c>repository-not-found</c> / <c>git-unavailable</c> / <c>git-timeout</c> / <c>git-exit-N</c> / <c>git-output-unparsable</c>），
/// 而不是默认「一致」。
/// </summary>
internal sealed record RepositoryFreshness(
    string? RepositoryRoot,
    string? HeadSha,
    DateTimeOffset? HeadCommittedAtUtc,
    string? HeadSubject,
    string Verdict,
    string? Reason,
    IReadOnlyList<AssemblyFreshness> Assemblies);

internal sealed record AssemblyFreshness(
    string Role,
    string Name,
    string? LastWriteTimeUtc,
    string Verdict);

internal sealed record RepositoryHead(string Sha, DateTimeOffset CommittedAtUtc, string Subject);

public sealed record AgentDiagnosticsArgs
{
    [ToolParam("diagnostics mode: tool_stats, slowest_tools, cache_health, goodput_attribution, sub_agent_stats, compaction_stats, latency_breakdown, token_breakdown, entropy_probe, context_health, runtime_identity, host_metrics, fact_memory_health, or diagnose")]
    public string? Action { get; init; }

    [ToolParam("tool name to query (for tool_stats action; omit it or pass 'all' / '*' to get a per-tool overview ranked by failures)")]
    public string? ToolName { get; init; }

    [ToolParam("number of results (default: 20, max: 200)")]
    public int? Limit { get; init; }

    [ToolParam("number of top processes to return (for host_metrics action; default: 10, max: 50)")]
    public int? TopN { get; init; }

    [ToolParam("primary process sort field: 'memory' or 'cpu' (for host_metrics action; default: 'memory')")]
    public string? SortBy { get; init; }

    [ToolParam("session id (for cache_health and context_health actions; default: current session)")]
    public string? SessionId { get; init; }

    [ToolParam("workspace id (for sub_agent_stats and context_health actions; default: current workspace)")]
    public string? WorkspaceId { get; init; }

    [ToolParam("agent instance id (for sub_agent_stats and context_health actions; default: current agent)")]
    public string? AgentInstanceId { get; init; }

    [ToolParam("hours to look back (for sub_agent_stats action; default: 24)")]
    public int? HoursBack { get; init; }

    [ToolParam("max runs to scan (for sub_agent_stats action; default: 50)")]
    public int? MaxRuns { get; init; }

    [ToolParam("run id (for latency_breakdown action; required)")]
    public string? RunId { get; init; }

    [ToolParam("goal run id (for goodput_attribution action; required) —— 例如 tg-xxxxxxxx")]
    public string? GoalRunId { get; init; }

    [ToolParam("file path to verify on disk, e.g. a deployed assembly (for runtime_identity action; optional)")]
    public string? AssemblyPath { get; init; }
}
