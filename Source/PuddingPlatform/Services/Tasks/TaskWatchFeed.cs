using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// Coalesce reads at the same workspace cursor. Only event metadata is shared.
/// Each connection keeps its own cursor, cancellation token and task projection.
/// </summary>
public sealed class TaskWatchFeed(IDbContextFactory<PlatformDbContext> factory, TimeProvider? clock = null)
{
    internal const int PageSize = 500;
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly Meter Meter = new("PuddingPlatform.TaskWatch");
    private static readonly UpDownCounter<long> Connections = Meter.CreateUpDownCounter<long>("task.watch.connections");
    private static readonly Histogram<double> Reads = Meter.CreateHistogram<double>("task.watch.query.duration", "ms");
    private static readonly Counter<long> Hits = Meter.CreateCounter<long>("task.watch.shared_reads");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, WorkspaceFeed> _workspaces = new(StringComparer.Ordinal);

    internal sealed class WorkspaceFeed
    {
        internal int Subscribers;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal long Cursor;
        internal long ReadAt;
        internal IReadOnlyList<TaskEventEntity>? Page;
    }

    internal WatchSubscription Subscribe(string workspaceId)
    {
        WorkspaceFeed workspace;
        lock (_workspaces)
        {
            if (!_workspaces.TryGetValue(workspaceId, out workspace!))
                _workspaces.Add(workspaceId, workspace = new());
            workspace.Subscribers++;
        }
        Connections.Add(1);
        return new(this, workspaceId, workspace);
    }

    internal sealed class WatchSubscription(TaskWatchFeed feed, string id, WorkspaceFeed workspace) : IDisposable
    {
        private int _disposed;

        public async Task<IReadOnlyList<TaskEventEntity>> ReadAsync(long cursor, CancellationToken ct)
        {
            await workspace.Gate.WaitAsync(ct);
            try
            {
                if (workspace.Page != null && workspace.Cursor == cursor &&
                    feed._clock.GetElapsedTime(workspace.ReadAt) < PollInterval)
                {
                    Hits.Add(1);
                    return workspace.Page;
                }

                var start = feed._clock.GetTimestamp();
                var page = await feed.LoadAsync(id, cursor, ct);
                Reads.Record(feed._clock.GetElapsedTime(start).TotalMilliseconds);
                workspace.Cursor = cursor;
                workspace.ReadAt = start;
                workspace.Page = page;
                return page;
            }
            finally
            {
                workspace.Gate.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (feed._workspaces)
            {
                if (--workspace.Subscribers == 0) feed._workspaces.Remove(id);
            }
            Connections.Add(-1);
        }
    }

    private async Task<List<TaskEventEntity>> LoadAsync(string workspaceId, long cursor, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await ReadEventsAsync(db, workspaceId, db.TaskEvents
            .Where(e => e.Id > cursor && e.WorkspaceId == workspaceId)
            .OrderBy(e => e.Id).Take(PageSize), ct);
    }

    // Resolve names once per page, in the event workspace. The persisted ID remains independent of the directory.
    internal static Task<List<TaskEventEntity>> ReadEventsAsync(PlatformDbContext db, string workspaceId,
        IQueryable<TaskEventEntity> query, CancellationToken ct)
    {
        var users = WorkspaceAccessQuery.Users(db, workspaceId, WorkspaceAccessPolicy.ReadOnly);
        var agents = db.WorkspaceAgents.Where(a => a.Workspace.WorkspaceId == workspaceId);
        return query.AsNoTracking().Select(e => new TaskEventEntity
        {
            Id = e.Id, EventId = e.EventId, TaskId = e.TaskId, WorkspaceId = e.WorkspaceId,
            Sequence = e.Sequence, EventType = e.EventType, CreatedAtUtc = e.CreatedAtUtc,
            NotifyUserId = e.NotifyUserId, DecisionCode = e.DecisionCode, AgentId = e.AgentId, ActorId = e.ActorId, DetailJson = e.DetailJson,
            ActorName = e.ActorId == null ? null :
                users.Where(u => u.UserId == e.ActorId).Select(u => u.Username).FirstOrDefault() ??
                agents.Where(a => a.AgentId == e.ActorId)
                    .Select(a => string.IsNullOrWhiteSpace(a.DisplayName) ? a.Name : a.DisplayName).FirstOrDefault()
        }).ToListAsync(ct);
    }
}
