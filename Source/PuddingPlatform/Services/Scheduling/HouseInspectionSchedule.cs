using System.Text.Json;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingScheduling;

namespace PuddingPlatform.Services.Scheduling;

public sealed class HouseInspectionScheduleOptions
{
    public const string SectionName = "AutomationSchedules:HouseInspection";
    public bool Enabled { get; set; }
    public string WorkspaceId { get; set; } = "";
    public string? PreferredAgentId { get; set; }
    public string Cron { get; set; } = "0 8 * * *";
    public string TimeZoneId { get; set; } = "Asia/Shanghai";
}

/// <summary>The system pilot is configured by the host. User payloads cannot supply a script or data path.</summary>
internal sealed class HouseInspectionSchedule(HouseInspectionScheduleOptions settings, PuddingDataPaths paths)
{
    internal static readonly Guid Id = new("d73dbe48-a2e2-4c82-bdab-25745db152f2");
    internal const string Handler = "inspect_house";
    private const string Title = "每日只读巡检";

    public async Task SyncAsync(SqliteScheduleStore store, DateTimeOffset now, CancellationToken ct)
    {
        if (!settings.Enabled)
        {
            if (await store.OwnerAsync(Id, ct) is { } owner)
            {
                var pilot = (await store.ListAsync(owner, Id, ct)).SingleOrDefault().Schedule;
                if (pilot is { IsEnabled: true, Handler: Handler })
                    await store.SyncDefinitionAsync(pilot with { IsEnabled = false, NextRunAtUtc = null }, ct);
            }
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(settings.WorkspaceId);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZoneId);
        var cron = CronExpression.Parse(settings.Cron);
        var next = cron.NextOccurrence(zone, now)
            ?? throw new InvalidOperationException("The inspection schedule has no upcoming occurrence.");
        await store.SyncDefinitionAsync(new AutomationScheduleRecord(
            Id, Title, cron.Source, zone.Id, Handler, TaskBinding(), CatchUpPolicy.Skip, true, next, null, null,
            WorkspaceId: settings.WorkspaceId, Concurrency: ConcurrencyPolicy.Allow), ct);
    }

    public CreateTaskRequest? CreateRequest(AutomationScheduleRecord schedule, ScheduleFireKey fire)
    {
        if (!settings.Enabled || schedule.Id != Id || schedule.WorkspaceId != settings.WorkspaceId ||
            schedule.PayloadJson != TaskBinding()) return null;

        var script = Path.Combine(AppContext.BaseDirectory, "maintenance", "inspect-house.ps1");
        var command = $"pwsh -NoProfile -File {QuoteArgument(script)} -DataRoot {QuoteArgument(paths.DataRoot)} -SummaryOnly";
        return new CreateTaskRequest
        {
            WorkspaceId = settings.WorkspaceId,
            Title = Title,
            Description = $"""
                执行本实例的只读运行巡检（计划时间 {fire.FireTimeUtc:O}）。
                ```powershell
                {command}
                ```
                """,
            AcceptanceCriteria = "在任务结果中简述数据库体量、队列滞留、用量聚合延迟和重复错误数量，标出异常或无法读取的指标。避免引用日志原文和凭据。",
            Origin = TaskOrigin.AutomationSchedule,
            PreferredAgentId = settings.PreferredAgentId,
            AutoDispatchEnabled = !string.IsNullOrWhiteSpace(settings.PreferredAgentId),
        };
    }

    private string TaskBinding() => JsonSerializer.Serialize(new { settings.WorkspaceId, settings.PreferredAgentId });

    private static string QuoteArgument(string argument) => $"'{argument.Replace("'", "''")}'";
}
