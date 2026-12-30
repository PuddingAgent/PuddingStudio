using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Observability;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public sealed class RuntimeActivitySink : IRuntimeActivitySink
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ObservationBatchWriter _writer;

    public RuntimeActivitySink(IServiceScopeFactory scopeFactory, ObservationBatchWriter writer)
    {
        _scopeFactory = scopeFactory;
        _writer = writer;
    }

    public Task RecordAsync(RuntimeActivity activity, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _writer.Enqueue(ToEntity(activity));
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<RuntimeActivity>> QueryAsync(
        RuntimeActivityQuery query,
        CancellationToken ct = default)
    {
        await _writer.FlushAsync(ct);
        var limit = Math.Clamp(query.Limit, 1, 500);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();

        var activities = db.RuntimeActivities.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(query.TraceId))
            activities = activities.Where(a => a.TraceId == query.TraceId);
        if (!string.IsNullOrWhiteSpace(query.SessionId))
            activities = activities.Where(a => a.SessionId == query.SessionId);
        if (!string.IsNullOrWhiteSpace(query.ExecutionId))
            activities = activities.Where(a => a.ExecutionId == query.ExecutionId);
        if (!string.IsNullOrWhiteSpace(query.Component))
            activities = activities.Where(a => a.Component == query.Component);

        var rows = await activities
            .OrderByDescending(a => a.StartedAtUtc)
            .Take(limit)
            .ToListAsync(ct);

        return rows.Select(ToDto).ToList();
    }

    private static RuntimeActivityEntity ToEntity(RuntimeActivity activity)
    {
        var stage = RuntimePipelineStages.ResolveForActivity(
            activity.Component,
            activity.Operation,
            activity.Status);
        var metadata = RuntimePipelineStages.Enrich(activity.Metadata, stage);
        var metadataJson = metadata.Count == 0
            ? null
            : JsonSerializer.Serialize(metadata, JsonOptions);

        return new RuntimeActivityEntity
        {
            ActivityId = activity.ActivityId,
            TraceId = activity.Trace.TraceId,
            CorrelationId = activity.Trace.CorrelationId,
            SessionId = activity.Trace.SessionId,
            WorkspaceId = activity.Trace.WorkspaceId,
            ExecutionId = activity.Trace.ExecutionId,
            ParentExecutionId = activity.Trace.ParentExecutionId,
            SubAgentId = activity.Trace.SubAgentId,
            EventId = activity.Trace.EventId,
            ConnectorId = activity.Trace.ConnectorId,
            UserId = activity.Trace.UserId,
            Component = activity.Component,
            Operation = activity.Operation,
            Status = activity.Status,
            StartedAtUtc = activity.StartedAtUtc.ToString("O"),
            EndedAtUtc = activity.EndedAtUtc?.ToString("O"),
            DurationMs = activity.DurationMs,
            Severity = activity.Severity,
            Summary = Truncate(activity.Summary, 512),
            MetadataJson = metadataJson,
            ErrorCode = Truncate(activity.ErrorCode, 128),
            ErrorMessage = Truncate(activity.ErrorMessage, 512),
        };
    }

    private static RuntimeActivity ToDto(RuntimeActivityEntity entity)
    {
        IReadOnlyDictionary<string, string>? metadata = null;
        if (!string.IsNullOrWhiteSpace(entity.MetadataJson))
        {
            try
            {
                metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    entity.MetadataJson,
                    JsonOptions);
            }
            catch
            {
                metadata = new Dictionary<string, string>
                {
                    ["metadata_parse_error"] = "true",
                };
            }
        }

        return new RuntimeActivity
        {
            ActivityId = entity.ActivityId,
            Trace = new RuntimeTraceContext
            {
                TraceId = entity.TraceId,
                CorrelationId = entity.CorrelationId,
                SessionId = entity.SessionId,
                WorkspaceId = entity.WorkspaceId,
                ExecutionId = entity.ExecutionId,
                ParentExecutionId = entity.ParentExecutionId,
                SubAgentId = entity.SubAgentId,
                EventId = entity.EventId,
                ConnectorId = entity.ConnectorId,
                UserId = entity.UserId,
            },
            Component = entity.Component,
            Operation = entity.Operation,
            Status = entity.Status,
            StartedAtUtc = DateTimeOffset.Parse(entity.StartedAtUtc),
            EndedAtUtc = string.IsNullOrWhiteSpace(entity.EndedAtUtc)
                ? null
                : DateTimeOffset.Parse(entity.EndedAtUtc),
            DurationMs = entity.DurationMs,
            Severity = entity.Severity,
            Summary = entity.Summary,
            Metadata = metadata,
            ErrorCode = entity.ErrorCode,
            ErrorMessage = entity.ErrorMessage,
        };
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;
        return value[..maxLength];
    }
}
