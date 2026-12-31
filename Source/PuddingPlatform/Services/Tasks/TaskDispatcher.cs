using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingCode.Configuration;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// TB-05: 手工派发 Dispatcher（Hosted Service + 恢复扫描 + 幂等绑定）。
/// <para>
/// 流程（ADR-072 §8.1）：pending Outbox → Fence(dispatch) stub → Message Fabric SendAsync
/// （幂等，通过稳定 MessageId 去重）→ bind Delivery → Task Reserved→Assigned。外部发送绝不
/// 在 DB 事务内（不变量 #7）；「发送成功但未绑定」崩溃后按 idempotency key 找回同一 Delivery
/// （不变量 #8）；过期租约不重复发送（不变量 #9）。
/// </para>
/// </summary>
public sealed class TaskDispatcher(TaskDispatchProcessor processor, IOptions<TaskDispatcherOptions> options,
    ILogger<TaskDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[TaskDispatcher] dispatch scan failed.");
            }

            try
            {
                await Task.Delay(options.Value.ScanInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>单轮扫描：恢复过期租约 → 领取并派发 pending outbox。返回处理的条数。</summary>
    public Task<int> ProcessOnceAsync(CancellationToken ct) => processor.ProcessAsync(null, ct);
}

/// <summary>后台恢复与单据直启共用同一套准入、领取租约、幂等发送和失败重试。</summary>
public sealed class TaskDispatchProcessor(IServiceScopeFactory scopeFactory, IWorkAdmissionFence fence,
    TimeProvider timeProvider, IOptions<TaskDispatcherOptions> options, ILogger<TaskDispatcher> logger)
{
    private readonly TaskDispatcherOptions _options = options.Value;

    internal async Task<int> ProcessAsync(string? assignmentId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TaskDispatchOutboxStore>();
        var messages = scope.ServiceProvider.GetRequiredService<IMessageSystem>();
        var taskStore = scope.ServiceProvider.GetRequiredService<ITaskStore>();
        var agents = scope.ServiceProvider.GetService<WorkspaceAgentFileService>();

        var now = timeProvider.GetUtcNow();
        if (assignmentId == null) await store.RecoverPendingOutboxAsync(now, ct);

        var pending = await store.PeekPendingOutboxAsync(now, ct, assignmentId);
        var processed = 0;
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PlatformDbContext>>()
            .CreateDbContextAsync(ct);
        var guard = scope.ServiceProvider.GetService<TaskCostGuard>();
        async Task<bool> PauseAsync(PuddingPlatform.Data.Entities.WorkspaceTaskEntity task)
        {
            if (guard == null || !guard.Enabled(task.WorkspaceId)) return false;
            try
            {
                var result = await guard.CheckAsync(db, task, now, ct);
                if (result == null) return false;
                if (!result.Pause)
                {
                    await guard.WarnAsync(db, task, result, now, ct);
                    return false;
                }
                await scope.ServiceProvider.GetRequiredService<TaskCommandService>().PauseForCostAsync(task, result.Message, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                logger.LogWarning(ex, "Task budget check deferred for {TaskId}", task.TaskId);
            }
            return true;
        }

        if (assignmentId == null && guard?.Workspaces is { Length: > 0 } enabled)
        {
            var active = await db.WorkspaceTasks.AsNoTracking().Where(t => enabled.Contains(t.WorkspaceId) &&
                t.ActiveAssignmentId != null && (t.Status == WorkspaceTaskStatus.InProgress ||
                t.Status == WorkspaceTaskStatus.Assigned)).ToListAsync(ct);
            foreach (var task in active) await PauseAsync(task);
        }
        foreach (var entry in pending)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            // Defer before claiming. Waiting for capacity or a writer must never consume a retry.
            var task = await db.WorkspaceTasks.AsNoTracking().SingleOrDefaultAsync(t =>
                t.WorkspaceId == entry.WorkspaceId && t.TaskId == entry.TaskId, ct);
            if (task is { Status: WorkspaceTaskStatus.Reserved } && task.ActiveAssignmentId == entry.AssignmentId &&
                ((TaskDispatchAdmission.IsCoding(task.TaskType) && await TaskDispatchAdmission.AtCapacityAsync(
                    db, entry.WorkspaceId, _options.MaxPendingVerificationAndBlockedWip, ct)) ||
                 await TaskDispatchAdmission.OverlapsAsync(db, task, entry.Id, ct))) continue;

            if (task is { Status: WorkspaceTaskStatus.Reserved } && task.ActiveAssignmentId == entry.AssignmentId &&
                await PauseAsync(task)) continue;

            var claimUntil = timeProvider.GetUtcNow().Add(_options.LeaseDuration);
            var claimed = await store.ClaimOutboxAsync(entry.Id, now, claimUntil, ct);
            if (claimed is null)
            {
                continue;
            }

            processed++;
            try
            {
                await DispatchOneAsync(store, messages, taskStore, agents, claimed, db,
                    scope.ServiceProvider.GetService<PuddingDataPaths>(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Keep the durable lease intact. Recovery will make the item reclaimable after
                // the lease expires; shutdown cancellation must not be misclassified as a failure.
                throw;
            }
            catch (TaskStoreException ex) when (
                ex.ErrorCode is TaskErrorCode.TaskStateConflict
                    or TaskErrorCode.AssignmentStale
                    or TaskErrorCode.TaskNotFound)
            {
                // The durable outbox can outlive the assignment it was created for. Retrying that
                // entry can never make the Task Reserved for the old assignment again, and would
                // only re-send an already de-duplicated message forever.
                await store.MarkOutboxDeadAsync(
                    claimed.Id,
                    $"terminal_dispatch_conflict:{ex.ErrorCode}:{ex.Message}",
                    ct);
                logger.LogWarning(
                    "[TaskDispatcher] terminal dispatch conflict; outbox dead-lettered outbox_id={OutboxId} task_id={TaskId} assignment_id={AssignmentId} code={Code}",
                    claimed.Id,
                    claimed.TaskId,
                    claimed.AssignmentId,
                    ex.ErrorCode);
            }
            catch (Exception ex)
            {
                // A failure outside SendAsync (for example persistence/binding) must also consume
                // the bounded retry budget. Previously those failures retained the claimed lease
                // and then retried forever after recovery.
                if (claimed.AttemptCount >= _options.MaxAttempts)
                {
                    await store.MarkOutboxDeadAsync(claimed.Id, ex.Message, ct);
                }
                else
                {
                    await store.MarkOutboxFailedAsync(claimed.Id, ex.Message, ct);
                }

                logger.LogError(
                    ex,
                    "[TaskDispatcher] dispatch failed outbox_id={OutboxId} task_id={TaskId}",
                    claimed.Id,
                    claimed.TaskId);
            }
        }

        return processed;
    }

    private async Task DispatchOneAsync(
        TaskDispatchOutboxStore store,
        IMessageSystem messages,
        ITaskStore taskStore,
        WorkspaceAgentFileService? agents,
        TaskDispatchOutboxItem entry, PlatformDbContext db, PuddingDataPaths? paths,
        CancellationToken ct)
    {
        // ── Fence(dispatch)（本阶段 ManualAlwaysAllowFence 恒 allow）──
        var task = await taskStore.GetTaskAsync(entry.WorkspaceId, entry.TaskId, ct)
            ?? throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{entry.TaskId}' not found while dispatching.",
                entry.TaskId);

        if (task.Status != WorkspaceTaskStatus.Reserved
            || !string.Equals(task.ActiveAssignmentId, entry.AssignmentId, StringComparison.Ordinal))
        {
            await store.MarkOutboxDeadAsync(
                entry.Id,
                $"stale_assignment:status={task.Status}:active_assignment={task.ActiveAssignmentId ?? "none"}",
                ct);
            logger.LogInformation(
                "[TaskDispatcher] stale outbox skipped before send outbox_id={OutboxId} task_id={TaskId} assignment_id={AssignmentId} task_status={TaskStatus} active_assignment_id={ActiveAssignmentId}",
                entry.Id,
                entry.TaskId,
                entry.AssignmentId,
                task.Status,
                task.ActiveAssignmentId);
            return;
        }

        var decision = await fence.EvaluateAsync(new WorkAdmissionFenceInput
        {
            WorkspaceId = entry.WorkspaceId,
            TaskId = entry.TaskId,
            AssignmentId = entry.AssignmentId,
            AgentId = entry.AgentId,
            TaskStatus = task.Status,
            Priority = task.Priority,
            ExecutionWindow = task.ExecutionWindow,
            EvaluatedAtUtc = timeProvider.GetUtcNow(),
        }, ct);

        if (decision.Verdict != FenceVerdict.Allow)
        {
            // 完整 Fence 语义（defer 保留、deny 终态）留待 AU-01；stub 阶段非 allow 一律按可重试失败记录。
            await store.MarkOutboxFailedAsync(
                entry.Id,
                $"fence:{decision.Verdict.ToString().ToLowerInvariant()}:{decision.Code}",
                ct);
            return;
        }

        // ── 快照 expected_version（派发时刻 Task 即将被 CompleteDispatchAsync 推进 Reserved→Assigned，Assigned 版本 = Reserved + 1）──
        var envelope = entry.Envelope with { ExpectedVersion = task.Version + 1 };
        // The CLI reconstructs and authenticates the entire body from this same outbox row.
        if (paths != null && envelope.ProjectContext == null)
        {
            var hub = await ProjectContextHub.OpenAsync(db, paths, entry.WorkspaceId, ct);
            envelope = envelope with { ProjectContext = await hub.AssembleAsync(db, entry.TaskId, ct) };
            if (!await store.FreezeInstructionAsync(entry, envelope, ct)) return;
        }

        // ── 惰性确保常驻智能体已绑定主会话（兼容修复前创建的存量常驻智能体，避免投递死信滞留）──
        if (agents is not null)
        {
            await agents.EnsureResidentMainSessionAsync(entry.WorkspaceId, entry.AgentId, actorId: null, ct);
        }

        // ── Message Fabric SendAsync（幂等，外部发送不在 DB 事务内，不变量 #7）──
        // Let the common failure path settle both send and post-send persistence failures with
        // the same bounded retry policy and structured error log.
        var result = await messages.SendAsync(envelope.ToMessageEnvelope(), ct);

        // ── 幂等找回 Delivery（不变量 #8）：首次发送返回 deliveryId；去重后按 message_id 找回 ──
        string deliveryId;
        if (result.DeliveryIds.Count > 0)
        {
            deliveryId = result.DeliveryIds[0];
        }
        else
        {
            deliveryId = await store.FindDeliveryIdByMessageIdAsync(envelope.MessageId, ct)
                ?? throw new InvalidOperationException(
                    $"Delivery not found for message '{envelope.MessageId}' after idempotent re-send.");
        }

        // ── 原子推进：outbox sent + binding + Task Reserved→Assigned + task.assigned 事件 ──
        await store.CompleteDispatchAsync(entry.Id, deliveryId, ct);
    }
}
