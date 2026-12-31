using System.Text.Json;
using PuddingCode.Observability;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

/// <summary>
/// 将结构化遥测事实写入平台 SQLite。写入失败只记录 warning，不阻断业务链路。
/// </summary>
public sealed class TelemetryMetricSink : ITelemetryMetricSink
{
    private const int MaxDebugJsonLength = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ObservationBatchWriter _writer;

    public TelemetryMetricSink(ObservationBatchWriter writer)
    {
        _writer = writer;
    }

    public Task RecordAsync(TelemetryMetric metric, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _writer.Enqueue(ToEntity(metric));
        return Task.CompletedTask;
    }

    private static TelemetryMetricEventEntity ToEntity(TelemetryMetric metric)
    {
        var stage = RuntimePipelineStages.ResolveForMetric(
            metric.Category,
            metric.Name,
            metric.Status);
        var dimensions = RuntimePipelineStages.Enrich(metric.Dimensions, stage);
        var dimensionsJson = dimensions.Count == 0
            ? null
            : JsonSerializer.Serialize(dimensions, JsonOptions);

        return new TelemetryMetricEventEntity
        {
            MetricId = metric.MetricId,
            TraceId = metric.Trace.TraceId,
            CorrelationId = metric.Trace.CorrelationId,
            SessionId = metric.Trace.SessionId,
            WorkspaceId = metric.Trace.WorkspaceId,
            ExecutionId = metric.Trace.ExecutionId,
            ParentExecutionId = metric.Trace.ParentExecutionId,
            SubAgentId = metric.Trace.SubAgentId,
            EventId = metric.Trace.EventId,
            ConnectorId = metric.Trace.ConnectorId,
            UserId = metric.Trace.UserId,
            Source = Truncate(metric.Source, 64) ?? "backend",
            Category = Truncate(metric.Category, 64) ?? "unknown",
            Name = Truncate(metric.Name, 128) ?? "unknown",
            Status = Truncate(metric.Status, 32),
            OccurredAtUtc = metric.OccurredAtUtc.ToString("O"),
            DurationMs = metric.DurationMs,
            CountValue = metric.CountValue,
            NumericValue = metric.NumericValue,
            Unit = Truncate(metric.Unit, 32),
            Severity = Truncate(metric.Severity, 16) ?? "info",
            Summary = Truncate(metric.Summary, 512),
            DimensionsJson = dimensionsJson,
            DebugJson = Truncate(metric.DebugJson, MaxDebugJsonLength),
            ErrorCode = Truncate(metric.ErrorCode, 128),
            ErrorMessage = Truncate(metric.ErrorMessage, 512),
        };
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;
        return value[..maxLength];
    }
}
