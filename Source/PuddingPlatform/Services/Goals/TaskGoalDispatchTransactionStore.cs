using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Goals;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatform.Services.Goals;

/// <summary>
/// The only authoritative Task -> Goal startup writer. Task, Assignment,
/// Reservation, Binding, Goal and first continuation intent commit together;
/// no network, model, tool or message send occurs inside the transaction.
/// </summary>
public sealed class TaskGoalDispatchTransactionStore(
    IDbContextFactory<PlatformDbContext> dbFactory,
    ICommittedEventSignal committedSignal,
    GoalOutboxSignal outboxSignal,
    TimeProvider timeProvider,
    IWorkspaceAgentCatalog agentCatalog,
    IOptions<TaskAutoDispatchOptions> dispatchOptions,
    ILogger<TaskGoalDispatchTransactionStore> logger,
    IOptionsMonitor<TaskGateOptions>? gates = null,
    IOptions<TaskDispatcherOptions>? dispatcher = null)
    : ITaskGoalDispatchTransactionStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<TaskBoundGoalStartResult> StartAsync(
        StartGoalFromTaskCommand command,
        CancellationToken ct = default)
    {
        ValidateCommand(command);
        var now = timeProvider.GetUtcNow();
        var agentSnapshot = (await agentCatalog.ListAgentsAsync(command.WorkspaceId, ct))
            .SingleOrDefault(agent => string.Equals(agent.AgentId, command.AgentId, StringComparison.Ordinal));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var start = TaskStartCommand.Automatic(command);
            var pipelines = await TaskStartCommand.HasPipelinesAsync(db, ct);
            if (!pipelines) await db.Database.ExecuteSqlRawAsync(TaskWorkflowSchema.Requests, ct);
            var accepted = await start.ReplayAsync(db, ct);
            if (accepted != null && accepted.Digest != start.Digest)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.PlanChanged, ct);
            if (accepted is { Kind: "pipeline" })
                return new() { Started = true, Code = TaskBoundGoalStartCodes.IdempotentReplay, WorkflowRunId = accepted.Id };
            if (accepted is { Kind: "assignment" })
                return Result(true, TaskBoundGoalStartCodes.IdempotentReplay, assignmentId: accepted.Id);
            var replay = await db.TaskGoalBindings.AsNoTracking().SingleOrDefaultAsync(
                item => item.IdempotencyKey == command.IdempotencyKey, ct);
            if (replay is not null)
            {
                if (replay.WorkspaceId != command.WorkspaceId || replay.TaskId != command.TaskId || !string.Equals(
                        replay.PlanFingerprint,
                        command.ExpectedExecutionPlanFingerprint,
                        StringComparison.Ordinal))
                {
                    return await RejectAsync(tx, TaskBoundGoalStartCodes.PlanChanged, ct,
                        replay.ExpectedTaskVersion);
                }
                var replayReservation = replay.ReservationId is null
                    ? null
                    : await db.AgentExecutionReservations.AsNoTracking().SingleOrDefaultAsync(
                        item => item.ReservationId == replay.ReservationId, ct);
                await tx.CommitAsync(ct);
                return Result(true, TaskBoundGoalStartCodes.IdempotentReplay, replay.GoalRunId,
                    replay.AssignmentId, replay.ReservationId, replayReservation?.FencingToken,
                    replay.ExpectedTaskVersion, replay.TaskPlanId, replay.PlanFingerprint);
            }

            var task = await db.WorkspaceTasks.SingleOrDefaultAsync(
                item => item.WorkspaceId == command.WorkspaceId && item.TaskId == command.TaskId, ct);
            if (task is null)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskMissing, ct);
            if (!TaskTriage.CanDispatch(task))
                return await RejectAsync(tx, TaskTriage.Code, ct, task.Version);
            if (pipelines && await TaskStartCommand.OwnerAsync(db, task, ct) is { } owner)
                return new() { Started = false, Code = TaskBoundGoalStartCodes.LostRace,
                    GoalRunId = owner.Kind == "goal" ? owner.Id : null,
                    AssignmentId = owner.Kind == "assignment" ? owner.Id : null,
                    WorkflowRunId = owner.Kind == "pipeline" ? owner.Id : null };
            if (pipelines && await db.Database.SqlQuery<string>($"""
                SELECT run_id AS Value FROM task_workflow_links WHERE workspace_id={task.WorkspaceId} AND task_id={task.TaskId}
                ORDER BY delivery_revision DESC,slot_id LIMIT 1
                """).FirstOrDefaultAsync(ct) is { } existing)
                return new() { Started = false, Code = TaskBoundGoalStartCodes.LostRace, WorkflowRunId = existing };
            if (task.Version != command.ExpectedTaskVersion)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskChanged, ct, task.Version);
            if (task.CurrentGateRunId != null || task.Status is not (WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.Deferred)
                || task.ActiveAssignmentId is not null
                || !task.AutoDispatchEnabled
                || task.DispatchPolicyTemplateId != null
                || await db.WorkspaceTasks.AnyAsync(child => child.WorkspaceId == task.WorkspaceId
                    && child.ParentTaskId == task.TaskId, ct))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskNotEligible, ct, task.Version);
            if ((TaskDispatchAdmission.IsCoding(task.TaskType) && await TaskDispatchAdmission.AtCapacityAsync(
                    db, task.WorkspaceId, dispatcher?.Value.MaxPendingVerificationAndBlockedWip ?? 0, ct)) ||
                await TaskDispatchAdmission.OverlapsAsync(db, task, null, ct))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskNotEligible, ct, task.Version);
            if (!task.AllowAgentFallback
                && !string.IsNullOrWhiteSpace(task.PreferredAgentId)
                && !string.Equals(task.PreferredAgentId, command.AgentId, StringComparison.Ordinal))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentChanged, ct, task.Version);
            if (!IsSha256(command.ExpectedAgentRoutingFingerprint))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentChanged, ct, task.Version);
            var typeRoute = dispatchOptions.Value.RouteFor(task.TaskType);
            if (agentSnapshot is null)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentChanged, ct, task.Version);
            var route = TaskAgentRouteMatcher.Evaluate(task, agentSnapshot, typeRoute);
            if (!route.Compatible
                || !string.Equals(route.Fingerprint, command.ExpectedAgentRoutingFingerprint, StringComparison.Ordinal))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentChanged, ct, task.Version);
            if (!TaskExecutionPlanCompiler.TryCompile(task, typeRoute, out var executionPlan, out _)
                || !string.Equals(
                    executionPlan!.Fingerprint,
                    command.ExpectedExecutionPlanFingerprint,
                    StringComparison.Ordinal))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.PlanChanged, ct, task.Version);
            if (task.ExecutionWindow != command.ExecutionWindow)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.WindowChanged, ct, task.Version);
            if (Later(task.NotBeforeUtc, task.NextEligibleAtUtc) > now)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskNotEligible, ct, task.Version);

            if (!await DependenciesStillSatisfiedAsync(db, command.WorkspaceId, command.TaskId, ct))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.DependencyChanged, ct, task.Version);

            var availability = await db.AgentAvailabilityProjections.SingleOrDefaultAsync(
                item => item.WorkspaceId == command.WorkspaceId && item.AgentId == command.AgentId, ct);
            if (availability is null || availability.Version != command.ExpectedAvailabilityVersion)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentChanged, ct, task.Version);
            if (availability.State != AgentAvailabilityState.Idle
                || availability.ActivityReason != AgentActivityReason.None
                || availability.ValidUntilUtc <= now
                || availability.IdleSinceUtc is null
                || availability.IdleSinceUtc.Value.Add(command.MinimumIdle) > now
                || availability.ActiveTurnId is not null
                || availability.ActiveExecutionId is not null
                || availability.ActiveTaskId is not null
                || availability.ActiveGoalRunId is not null
                || availability.ActiveSubAgentRunId is not null
                || availability.ReservationId is not null)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentNotIdle, ct, task.Version);
            if (string.IsNullOrWhiteSpace(availability.MainConversationId)
                || !string.Equals(availability.MainConversationId, command.ConversationId, StringComparison.Ordinal))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.ConversationMissing, ct, task.Version);

            if (command.WindowDecision.Verdict != ExecutionWindowVerdict.Allow)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.WindowChanged, ct, task.Version);
            if (command.WindowDecision.ValidUntilUtc <= now
                || command.WindowDecision.EvaluatedAtUtc > now)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.WindowExpired, ct, task.Version);

            var conversationBusy = await db.ChatExecutionCommands.AnyAsync(
                item => (item.SessionId == command.ConversationId ||
                         item.WorkspaceId == command.WorkspaceId && item.AgentInstanceId == command.AgentId)
                    && (item.Status == "pending" || item.Status == "leased"
                        || item.Status == "running" || item.Status == "cancel_requested"), ct);
            var activeBinding = await db.TaskGoalBindings.AnyAsync(
                item => item.WorkspaceId == command.WorkspaceId
                    && item.AgentInstanceId == command.AgentId && item.Status == "active", ct);
            var activeAssignment = await (
                    from attempt in db.TaskAssignmentAttempts
                    join ownedTask in db.WorkspaceTasks
                        on new { attempt.WorkspaceId, attempt.TaskId }
                        equals new { ownedTask.WorkspaceId, ownedTask.TaskId }
                    where attempt.WorkspaceId == command.WorkspaceId
                        && attempt.AgentId == command.AgentId
                        && attempt.ReleasedAtUtc == null
                        && ownedTask.ActiveAssignmentId == attempt.AttemptId
                        && ownedTask.Status != WorkspaceTaskStatus.Completed
                        && ownedTask.Status != WorkspaceTaskStatus.Failed
                        && ownedTask.Status != WorkspaceTaskStatus.Closed
                        && ownedTask.Status != WorkspaceTaskStatus.Cancelled
                        && ownedTask.Status != WorkspaceTaskStatus.Archived
                    select attempt)
                .AnyAsync(ct);
            if (conversationBusy || activeBinding || activeAssignment)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentNotIdle, ct, task.Version);

            TaskGatePolicy? policy = null;
            if (gates?.CurrentValue.TryResolveCard(task.WorkspaceId, task.TaskId, out policy) == false ||
                policy != null && policy.AuthorId != command.AgentId)
                return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskNotEligible, ct, task.Version);
            var reservations = await db.AgentExecutionReservations
                .Where(item => item.Status == "active" && item.WorkspaceId == command.WorkspaceId
                    && (item.AgentId == command.AgentId || item.TaskId == command.TaskId))
                .ToListAsync(ct);
            if (reservations.Any(item => item.LeaseUntilUtc > now))
                return await RejectAsync(tx, TaskBoundGoalStartCodes.LostRace, ct, task.Version);

            if (policy?.Workflow != null)
            {
                if (!pipelines || task.Status != WorkspaceTaskStatus.Ready)
                    return await RejectAsync(tx, TaskBoundGoalStartCodes.TaskNotEligible, ct);
                var run = await SqliteTaskPipelineService.StartTemplateAsync(db, task, policy, start.Caller, ct);
                await start.RecordAsync(db, "pipeline", run, ct);
                await tx.CommitAsync(ct);
                return new() { Started = true, Code = "task_workflow_started", WorkflowRunId = run };
            }

            // 常驻 CLI 需要经正式派单获得绑定本卡的认领和送验权限。固定工作流优先，
            // 其余 CLI 在同一启动事务中预留指派，交由现有 Dispatcher 发送和绑定。
            if (!string.IsNullOrWhiteSpace(agentSnapshot.CliInstallationId))
            {
                if (agentSnapshot.Lifecycle != "Resident" || agentSnapshot.BoundTaskId != null ||
                    agentSnapshot.ReclaimedAtUtc != null ||
                    !TaskStateMachine.TryApplyCommand(task.Status, TaskCommand.RunNow, out var reserved))
                    return await RejectAsync(tx, TaskBoundGoalStartCodes.AgentChanged, ct, task.Version);
                var id = Guid.NewGuid().ToString("N");
                task.Status = reserved;
                task.Version++;
                task.UpdatedAtUtc = now;
                task.UpdatedBy = "task-auto-dispatch";
                await TaskCommandService.ReserveDispatchAsync(db, task, id, command.AgentId, now,
                    JsonSerializer.Serialize(command.WindowDecision, JsonOpts), ct);
                await AppendTaskEventsAsync(db, task, id, command.AgentId, command.ConversationId, command, now, ct);
                await db.SaveTaskChangesAsync("task-auto-dispatch", ct, "system");
                await start.RecordAsync(db, "assignment", id, ct);
                await tx.CommitAsync(ct);
                return Result(true, "task_assignment_queued", assignmentId: id, taskVersion: task.Version);
            }

            // Compatibility repair for Task-bound Goals settled by older builds:
            // those builds released the terminal binding/reservation/assignment but
            // left the Goal in Blocked. Blocked participates in UX_goal_runs_active,
            // so a resumed Task could never create its fresh fenced Goal and the
            // resulting constraint was misleadingly reported as task_goal_lost_race.
            // Retire only the detached Task-bound blocked Goal for this exact
            // workspace/agent/conversation. It may belong to a prior Task: once its
            // binding is terminal it owns no execution lease and must not prevent the
            // Agent from accepting a different Task. Standalone blocked Goals and
            // active bindings are untouched.
            await RetireDetachedBlockedGoalAsync(db, task, command, now, ct);

            foreach (var expired in reservations)
            {
                expired.Status = "expired";
                expired.ReleaseReason = "lease_expired_before_task_goal_start";
                expired.ReleasedAtUtc = now;
                expired.UpdatedAtUtc = now;
            }

            var assignmentId = Guid.NewGuid().ToString("N");
            var reservationId = Guid.NewGuid().ToString("N");
            var bindingId = Guid.NewGuid().ToString("N");
            var goalRunId = BuildGoalRunId(command.IdempotencyKey);
            var taskPlanId = BuildTaskPlanId(task, executionPlan!);
            var attemptNo = (await db.TaskAssignmentAttempts
                .Where(item => item.TaskId == task.TaskId)
                .MaxAsync(item => (int?)item.AttemptNumber, ct) ?? 0) + 1;

            var assignment = new TaskAssignmentAttemptEntity
            {
                AttemptId = assignmentId,
                TaskId = task.TaskId,
                WorkspaceId = task.WorkspaceId,
                AgentId = command.AgentId,
                AttemptNumber = attemptNo,
                Status = AssignmentAttemptStatus.Assigned,
                WindowDecision = JsonSerializer.Serialize(command.WindowDecision, JsonOpts),
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ActiveAtUtc = now,
            };
            var reservation = new AgentExecutionReservationEntity
            {
                ReservationId = reservationId,
                WorkspaceId = task.WorkspaceId,
                AgentId = command.AgentId,
                TaskId = task.TaskId,
                GoalRunId = goalRunId,
                OwnerId = command.OwnerId,
                Status = "active",
                LeaseUntilUtc = now.Add(command.ReservationLease),
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };

            task.Status = WorkspaceTaskStatus.Assigned;
            task.ActiveAssignmentId = assignmentId;
            // The atomic command embodies Ready/Deferred -> Reserved -> Assigned.
            task.Version += 2;
            task.UpdatedAtUtc = now;
            task.UpdatedBy = "task-auto-dispatch";
            db.TaskAssignmentAttempts.Add(assignment);
            db.AgentExecutionReservations.Add(reservation);
            AddExecutionPlan(db, task, executionPlan!, taskPlanId, command, now);
            await db.SaveChangesAsync(ct); // obtains the SQLite identity fencing token; still inside this transaction.

            var windowSnapshot = JsonSerializer.Serialize(new
            {
                command.ExecutionWindow,
                decision = command.WindowDecision,
                agentRoutingFingerprint = command.ExpectedAgentRoutingFingerprint,
                executionPlanFingerprint = executionPlan!.Fingerprint,
                executionPlanSchemaVersion = executionPlan.SchemaVersion,
                executionPlanVersion = executionPlan.PlanVersion,
                taskPlanId,
                task.TaskType,
                task.RequiredCapabilitiesJson,
                task.RequiredProviderId,
                task.RequiredModelId,
                task.AllowAgentFallback,
                task.AutoDispatchEnabled,
                availabilityVersion = command.ExpectedAvailabilityVersion,
                reservationLeaseSeconds = (long)command.ReservationLease.TotalSeconds,
            }, JsonOpts);
            db.TaskGoalBindings.Add(new TaskGoalBindingEntity
            {
                BindingId = bindingId,
                WorkspaceId = task.WorkspaceId,
                TaskId = task.TaskId,
                AssignmentId = assignmentId,
                ExpectedTaskVersion = task.Version,
                GoalRunId = goalRunId,
                AgentInstanceId = command.AgentId,
                ReservationId = reservationId,
                ReservationFencingToken = reservation.FencingToken,
                TaskPlanId = taskPlanId,
                PlanFingerprint = executionPlan.Fingerprint,
                ExecutionWindowSnapshotJson = windowSnapshot,
                Status = "active",
                IdempotencyKey = command.IdempotencyKey,
                CreatedAtUtc = now,
            });

            var goal = new GoalRunEntity
            {
                GoalRunId = goalRunId,
                WorkspaceId = task.WorkspaceId,
                CurrentConversationId = command.ConversationId,
                AgentInstanceId = command.AgentId,
                Objective = BuildObjective(task),
                ObjectiveVersion = 1,
                Status = GoalPhase.Active,
                MaxIterations = command.GoalIterationBudget,
                ActivationEpoch = 1,
                AggregateVersion = 1,
                SourceChannel = "workspace_task",
                SourceCommandId = BuildSourceCommandId(command.IdempotencyKey),
                RouteSnapshotJson = windowSnapshot,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            db.GoalRuns.Add(goal);
            var outboxId = $"gc-{goalRunId}-1-1";
            db.GoalOutbox.Add(new GoalOutboxEntity
            {
                OutboxId = outboxId,
                GoalRunId = goalRunId,
                ActivationEpoch = 1,
                AggregateVersion = 1,
                Kind = GoalOutboxValues.Continuation,
                IdempotencyKey = outboxId,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    goalRunId,
                    objectiveVersion = 1,
                    iterationNo = 1,
                    taskId = task.TaskId,
                    assignmentId,
                    reservationFencingToken = reservation.FencingToken,
                    taskPlanId,
                    executionPlanFingerprint = executionPlan.Fingerprint,
                }, JsonOpts),
                Status = GoalOutboxValues.Pending,
                DueAtUtc = now,
                CreatedAtUtc = now,
            });

            availability.State = AgentAvailabilityState.Reserved;
            availability.ActivityReason = AgentActivityReason.ActiveReservation;
            availability.Version++;
            availability.ObservedAtUtc = now;
            availability.ValidUntilUtc = reservation.LeaseUntilUtc;
            availability.IdleSinceUtc = null;
            availability.ActiveTaskId = task.TaskId;
            availability.ActiveGoalRunId = goalRunId;
            availability.ReservationId = reservationId;
            availability.ReasonCode = "active_auto_reservation";

            await AppendTaskEventsAsync(db, task, assignmentId, command.AgentId,
                command.ConversationId, command, now, ct);
            await AppendGoalEventsAsync(db, goal, task, assignmentId, reservation, bindingId,
                taskPlanId, command, now, ct);
            await db.SaveTaskChangesAsync("task-auto-dispatch", ct, "system");
            await start.RecordAsync(db, "goal", goalRunId, ct);
            await tx.CommitAsync(ct);

            committedSignal.Signal(command.ConversationId, -1);
            outboxSignal.Signal();
            logger.LogInformation(
                "[TaskGoalDispatch] started workspace={WorkspaceId} task={TaskId} taskVersion={TaskVersion} agent={AgentId} goal={GoalRunId} assignment={AssignmentId} reservation={ReservationId} fence={Fence} plan={TaskPlanId} planFingerprint={PlanFingerprint}",
                command.WorkspaceId, command.TaskId, task.Version, command.AgentId, goalRunId,
                assignmentId, reservationId, reservation.FencingToken, taskPlanId, executionPlan.Fingerprint);
            return Result(true, TaskBoundGoalStartCodes.Started, goalRunId, assignmentId,
                reservationId, reservation.FencingToken, task.Version, taskPlanId,
                executionPlan.Fingerprint);
        }
        catch (DbUpdateException ex)
        {
            await tx.RollbackAsync(ct);
            var sqlite = ex.InnerException as SqliteException;
            logger.LogWarning(ex,
                "[TaskGoalDispatch] persistence conflict workspace={WorkspaceId} task={TaskId} agent={AgentId} sqliteCode={SqliteCode} sqliteExtendedCode={SqliteExtendedCode} sqliteMessage={SqliteMessage}",
                command.WorkspaceId, command.TaskId, command.AgentId,
                sqlite?.SqliteErrorCode, sqlite?.SqliteExtendedErrorCode, sqlite?.Message);
            return Result(false, TaskBoundGoalStartCodes.LostRace);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            await tx.RollbackAsync(ct);
            logger.LogDebug(ex,
                "[TaskGoalDispatch] SQLite writer race workspace={WorkspaceId} task={TaskId} agent={AgentId}",
                command.WorkspaceId, command.TaskId, command.AgentId);
            return Result(false, TaskBoundGoalStartCodes.LostRace);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private async Task RetireDetachedBlockedGoalAsync(
        PlatformDbContext db,
        WorkspaceTaskEntity task,
        StartGoalFromTaskCommand command,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var detached = await (
                from binding in db.TaskGoalBindings
                join blockedGoal in db.GoalRuns on binding.GoalRunId equals blockedGoal.GoalRunId
                where binding.WorkspaceId == task.WorkspaceId
                    && binding.Status == "terminal"
                    && binding.ReleasedAtUtc != null
                    && blockedGoal.Status == GoalPhase.Blocked
                    && blockedGoal.CurrentConversationId == command.ConversationId
                    && blockedGoal.AgentInstanceId == command.AgentId
                select new { Binding = binding, Goal = blockedGoal })
            .FirstOrDefaultAsync(ct);
        if (detached is null)
            return;

        var goal = detached.Goal;
        goal.Status = GoalPhase.Failed;
        goal.StatusReason = "superseded_by_task_retry";
        goal.TerminalAtUtc = now;
        goal.ActivationEpoch++;
        goal.AggregateVersion++;
        goal.UpdatedAtUtc = now;

        var head = await db.ConversationHeads.SingleOrDefaultAsync(
            item => item.ConversationId == goal.CurrentConversationId, ct);
        var previous = head?.HeadSequence ?? 0;
        if (head is null)
        {
            head = new ConversationHeadEntity { ConversationId = goal.CurrentConversationId };
            db.ConversationHeads.Add(head);
        }

        head.HeadSequence = previous + 1;
        await db.AddLedgerEventAsync(new ConversationEventEntity
        {
            ConversationId = goal.CurrentConversationId,
            Sequence = previous + 1,
            EventId = $"tgr-{goal.GoalRunId}-{goal.AggregateVersion}",
            WorkspaceId = goal.WorkspaceId,
            TurnId = string.Empty,
            CommandId = goal.SourceCommandId,
            Type = GoalEventTypes.Failed,
            SchemaVersion = 1,
            Payload = JsonSerializer.Serialize(new
            {
                goalRunId = goal.GoalRunId,
                previousTaskId = detached.Binding.TaskId,
                replacementTaskId = task.TaskId,
                reason = goal.StatusReason,
                previousBlockedCode = goal.BlockedCode,
                previousBlockedMessage = goal.BlockedMessage,
                aggregateVersion = goal.AggregateVersion,
            }, JsonOpts),
            OccurredAt = now.ToString("O"),
            CommittedAt = now.ToString("O"),
            CorrelationId = command.CorrelationId,
            CausationId = command.CausationId,
            AgentId = goal.AgentInstanceId,
            SourceKind = "goal",
            TraceId = command.CorrelationId,
            ProducerComponent = GoalProducerComponents.Coordinator,
        }, ct);

        logger.LogInformation(
            "[TaskGoalDispatch] retired detached blocked Goal before dispatch workspace={WorkspaceId} previousTask={PreviousTaskId} replacementTask={ReplacementTaskId} goal={GoalRunId} agent={AgentId}",
            task.WorkspaceId, detached.Binding.TaskId, task.TaskId, goal.GoalRunId, command.AgentId);
    }

    private static void AddExecutionPlan(
        PlatformDbContext db,
        WorkspaceTaskEntity task,
        TaskExecutionPlanSnapshot plan,
        string taskPlanId,
        StartGoalFromTaskCommand command,
        DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        var rootNodeId = $"tn-{Hash($"{taskPlanId}:root")[..32]}";
        db.TaskPlanRuns.Add(new TaskPlanRunEntity
        {
            PlanId = taskPlanId,
            WorkspaceId = task.WorkspaceId,
            WorkspaceTaskId = task.TaskId,
            WorkspaceTaskVersion = plan.TaskVersion,
            PlanVersion = plan.PlanVersion,
            PlanRevision = 1,
            SchemaVersion = plan.SchemaVersion,
            PlanKind = plan.PlanKind,
            PlanFingerprint = plan.Fingerprint,
            RootSessionId = command.ConversationId,
            LeaderAgentId = command.AgentId,
            Objective = task.Title.Length <= 1024 ? task.Title : task.Title[..1024],
            Status = TaskPlanStatuses.Active.ToString(),
            MaxDelegationDepth = 1,
            DefaultAllowSubDelegation = false,
            AllowAgentCreationByLeader = false,
            MaxActiveTaskNodesPerPlan = plan.WorkUnits.Count + 1,
            CreatedAt = nowMs,
            UpdatedAt = nowMs,
            TraceId = command.CorrelationId,
            CorrelationId = command.CorrelationId,
        });
        db.TaskNodes.Add(new TaskNodeEntity
        {
            TaskNodeId = rootNodeId,
            PlanId = taskPlanId,
            Depth = 0,
            SequenceNo = 0,
            Title = task.Title.Length <= 256 ? task.Title : task.Title[..256],
            Objective = "Execute the frozen WorkspaceTask plan and produce completion proof.",
            AssignedToKind = TaskAssignmentKinds.Leader.ToString(),
            AssignedToId = command.AgentId,
            CreatedByAgentId = command.AgentId,
            Status = TaskNodeStatuses.Running.ToString(),
            AllowSubDelegation = false,
            AllowAgentCreation = false,
            CreatedAt = nowMs,
            UpdatedAt = nowMs,
        });

        foreach (var unit in plan.WorkUnits)
        {
            db.TaskNodes.Add(new TaskNodeEntity
            {
                TaskNodeId = $"tn-{Hash($"{taskPlanId}:{unit.WorkUnitId}")[..32]}",
                PlanId = taskPlanId,
                ParentTaskNodeId = rootNodeId,
                Depth = 1,
                SequenceNo = unit.Sequence,
                WorkUnitKind = unit.Kind.ToString(),
                DependsOnJson = JsonSerializer.Serialize(unit.DependsOn, JsonOpts),
                ScopeJson = JsonSerializer.Serialize(unit.ConflictScopes, JsonOpts),
                RequiredCapabilityIdsJson = JsonSerializer.Serialize(unit.RequiredCapabilityIds, JsonOpts),
                MaxRounds = unit.Budget.MaxRounds,
                MaxToolCalls = unit.Budget.MaxToolCalls,
                MaxDurationSeconds = unit.Budget.MaxDurationSeconds,
                MaxInputTokens = unit.Budget.MaxInputTokens,
                MaxOutputTokens = unit.Budget.MaxOutputTokens,
                MaxCost = unit.Budget.MaxCost,
                RetryPolicyJson = JsonSerializer.Serialize(new { policy = unit.RetryPolicy }, JsonOpts),
                Title = unit.Kind.ToString(),
                Objective = unit.Objective,
                ExpectedOutputContract = "checkpoint-v1 with evidence refs, progress fingerprint and terminal verdict",
                AssignedToKind = TaskAssignmentKinds.Leader.ToString(),
                AssignedToId = command.AgentId,
                CreatedByAgentId = command.AgentId,
                Status = unit.Sequence == 1
                    ? TaskNodeStatuses.Planned.ToString()
                    : TaskNodeStatuses.Draft.ToString(),
                AllowSubDelegation = false,
                AllowAgentCreation = false,
                CreatedAt = nowMs,
                UpdatedAt = nowMs,
            });
        }
    }

    private static async Task<bool> DependenciesStillSatisfiedAsync(
        PlatformDbContext db, string workspaceId, string taskId, CancellationToken ct)
    {
        var evaluation = await TaskDependencyStore.EvaluateInContextAsync(db, workspaceId, taskId, ct);
        return evaluation?.State == TaskDependencyEvaluationState.Satisfied;
    }

    private static async Task AppendTaskEventsAsync(
        PlatformDbContext db,
        WorkspaceTaskEntity task,
        string assignmentId,
        string agentId,
        string conversationId,
        StartGoalFromTaskCommand command,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var sequence = (await db.TaskEvents.Where(item => item.TaskId == task.TaskId)
            .MaxAsync(item => (long?)item.Sequence, ct) ?? 0) + 1;
        db.TaskEvents.Add(BuildTaskEvent($"tgr-{assignmentId}", TaskEventType.TaskReserved, sequence));
        if (task.Status == WorkspaceTaskStatus.Assigned)
            db.TaskEvents.Add(BuildTaskEvent($"tga-{assignmentId}", TaskEventType.TaskAssigned, sequence + 1));

        TaskEventEntity BuildTaskEvent(string eventId, TaskEventType type, long seq) => new()
        {
            EventId = eventId,
            TaskId = task.TaskId,
            WorkspaceId = task.WorkspaceId,
            Sequence = seq,
            EventType = type,
            AssignmentId = assignmentId,
            AgentId = agentId,
            SessionId = conversationId,
            Origin = task.Origin,
            Priority = task.Priority,
            DecisionCode = command.WindowDecision.Code,
            CorrelationId = command.CorrelationId,
            CausationId = command.CausationId,
            CreatedAtUtc = now,
        };
    }

    private static async Task AppendGoalEventsAsync(
        PlatformDbContext db,
        GoalRunEntity goal,
        WorkspaceTaskEntity task,
        string assignmentId,
        AgentExecutionReservationEntity reservation,
        string bindingId,
        string taskPlanId,
        StartGoalFromTaskCommand command,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var head = await db.ConversationHeads.SingleOrDefaultAsync(
            item => item.ConversationId == goal.CurrentConversationId, ct);
        var previous = head?.HeadSequence ?? 0;
        if (head is null)
        {
            head = new ConversationHeadEntity { ConversationId = goal.CurrentConversationId };
            db.ConversationHeads.Add(head);
        }

        var drafts = new (string Type, object Payload)[]
        {
            (GoalEventTypes.Created, GoalPayload()),
            (GoalEventTypes.Activated, GoalPayload()),
            (GoalEventTypes.TaskGoalBound, new
            {
                goalRunId = goal.GoalRunId,
                taskId = task.TaskId,
                taskVersion = task.Version,
                assignmentId,
                bindingId,
                reservationId = reservation.ReservationId,
                reservationFencingToken = reservation.FencingToken,
                taskPlanId,
                executionPlanFingerprint = command.ExpectedExecutionPlanFingerprint,
            }),
            (GoalEventTypes.ContinuationRequested, new
            {
                goalRunId = goal.GoalRunId,
                activationEpoch = 1,
                aggregateVersion = 1,
                iterationNumber = 1,
                remainingIterations = goal.MaxIterations,
            }),
        };
        head.HeadSequence = previous + drafts.Length;
        for (var index = 0; index < drafts.Length; index++)
        {
            await db.AddLedgerEventAsync(new ConversationEventEntity
            {
                ConversationId = goal.CurrentConversationId,
                Sequence = previous + index + 1,
                EventId = $"tgs{index}-{goal.GoalRunId}",
                WorkspaceId = goal.WorkspaceId,
                TurnId = string.Empty,
                CommandId = goal.SourceCommandId,
                Type = drafts[index].Type,
                SchemaVersion = 1,
                Payload = JsonSerializer.Serialize(drafts[index].Payload, JsonOpts),
                OccurredAt = now.ToString("O"),
                CommittedAt = now.ToString("O"),
                CorrelationId = command.CorrelationId,
                CausationId = command.CausationId,
                AgentId = goal.AgentInstanceId,
                SourceKind = "goal",
                TraceId = command.CorrelationId,
                ProducerComponent = GoalProducerComponents.Coordinator,
            }, ct);
        }

        object GoalPayload() => new
        {
            goalRunId = goal.GoalRunId,
            workspaceId = goal.WorkspaceId,
            conversationId = goal.CurrentConversationId,
            agentInstanceId = goal.AgentInstanceId,
            status = "active",
            objectiveVersion = goal.ObjectiveVersion,
            maxIterations = goal.MaxIterations,
            activationEpoch = goal.ActivationEpoch,
            aggregateVersion = goal.AggregateVersion,
            sourceChannel = goal.SourceChannel,
            taskId = task.TaskId,
            assignmentId,
            taskPlanId,
            executionPlanFingerprint = command.ExpectedExecutionPlanFingerprint,
        };
    }

    private static string BuildObjective(WorkspaceTaskEntity task)
    {
        var value = $"Workspace Task: {task.Title.Trim()}\n\n" +
                    $"Description:\n{task.Description?.Trim() ?? "(none)"}\n\n" +
                    $"Acceptance criteria:\n{task.AcceptanceCriteria?.Trim() ?? "(none)"}";
        return value.Length <= GoalLimits.ObjectiveMaxLength
            ? value
            : value[..GoalLimits.ObjectiveMaxLength];
    }

    private static string BuildGoalRunId(string key) => $"tg-{Hash(key)[..32]}";
    private static string BuildTaskPlanId(WorkspaceTaskEntity task, TaskExecutionPlanSnapshot plan)
        => $"tp-{Hash($"{task.WorkspaceId}:{task.TaskId}:{task.Version}:{plan.Fingerprint}")[..32]}";
    private static string BuildSourceCommandId(string key) => $"task-goal-{Hash(key)[..48]}";
    private static string Hash(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second)
        => first is null ? second : second is null ? first : first > second ? first : second;

    private static async Task<TaskBoundGoalStartResult> RejectAsync(
        IDbContextTransaction tx, string code, CancellationToken ct, int? taskVersion = null)
    {
        await tx.RollbackAsync(ct);
        return Result(false, code, taskVersion: taskVersion);
    }

    private static TaskBoundGoalStartResult Result(
        bool started, string code, string? goalRunId = null, string? assignmentId = null,
        string? reservationId = null, long? fence = null, int? taskVersion = null,
        string? taskPlanId = null, string? executionPlanFingerprint = null) => new()
    {
        Started = started,
        Code = code,
        GoalRunId = goalRunId,
        AssignmentId = assignmentId,
        ReservationId = reservationId,
        ReservationFencingToken = fence,
        TaskVersion = taskVersion,
        TaskPlanId = taskPlanId,
        ExecutionPlanFingerprint = executionPlanFingerprint,
    };

    private static void ValidateCommand(StartGoalFromTaskCommand command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.TaskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.AgentId);
        if (!IsSha256(command.ExpectedAgentRoutingFingerprint))
            throw new ArgumentException("ExpectedAgentRoutingFingerprint must be a lowercase SHA-256 hex value.", nameof(command));
        if (!IsSha256(command.ExpectedExecutionPlanFingerprint))
            throw new ArgumentException("ExpectedExecutionPlanFingerprint must be a lowercase SHA-256 hex value.", nameof(command));
        ArgumentException.ThrowIfNullOrWhiteSpace(command.ConversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OwnerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.IdempotencyKey);
        if (command.ExpectedTaskVersion < 1 || command.ExpectedAvailabilityVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(command));
        if (!GoalLimits.IsValidIterationBudget(command.GoalIterationBudget))
            throw new ArgumentOutOfRangeException(nameof(command.GoalIterationBudget));
        if (command.MinimumIdle < TimeSpan.Zero || command.ReservationLease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(command));
    }

    private static bool IsSha256(string? value)
        => value is { Length: 64 }
            && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
