using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Goals;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Goals;

/// <summary>
/// ADR-074 §4: Goal 命令应用服务 —— slash 文本入口与结构化 Control Plane API 共用。
/// G1 语义：命令不创建任何 Agent Turn / ChatExecutionCommand；状态可重启重放；
/// 同一会话同时最多一个非终态 Goal；resume 不重置已消费轮数。
/// </summary>
public sealed class GoalCommandService(
    GoalRunStore store,
    IOptions<GoalRunOptions> options,
    TimeProvider timeProvider,
    ILogger<GoalCommandService> logger) : IGoalCommandService
{
    public async Task<GoalCommandResult> ExecuteAsync(
        GoalCommandRequest request,
        CancellationToken ct = default)
    {
        // G6 回滚语义：feature flag 停止新 Goal 与（未来的）continuation，
        // 但保留读取、pause/cancel 和既有事实。
        var readOnlyOrContainment = request.Command.Kind
            is GoalCommandKind.Status
            or GoalCommandKind.Pause
            or GoalCommandKind.Cancel
            or GoalCommandKind.Clear;
        if (!options.Value.Enabled && !readOnlyOrContainment)
        {
            return GoalCommandResult.Fail(
                GoalErrorCodes.GoalDisabled,
                "Goal 功能当前未启用（GoalRuns:Enabled=false）。只读 status 与 pause/cancel 仍可用；" +
                "创建、编辑或恢复 Goal 需要在 system.json 的 GoalRuns 节打开开关。");
        }

        try
        {
            return request.Command.Kind switch
            {
                GoalCommandKind.Status => await HandleStatusAsync(request, ct),
                GoalCommandKind.Set => await HandleSetAsync(request, ct),
                GoalCommandKind.Edit => await HandleEditAsync(request, ct),
                GoalCommandKind.Replace => await HandleReplaceAsync(request, ct),
                GoalCommandKind.Pause => await HandlePauseAsync(request, ct),
                GoalCommandKind.Resume => await HandleResumeAsync(request, ct),
                GoalCommandKind.Cancel => await HandleCancelAsync(request, ct),
                GoalCommandKind.Clear => await HandleClearAsync(request, ct),
                GoalCommandKind.Policy => await HandlePolicyAsync(request, ct),
                GoalCommandKind.Extend => await HandleExtendAsync(request, ct),
                _ => GoalCommandResult.Fail(
                    GoalErrorCodes.InvalidCommand,
                    $"未知的 Goal 命令 '{request.Command.Kind}'。"),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "[GoalCommand] failed kind={Kind} conv={ConversationId} workspace={WorkspaceId} user={UserId}",
                request.Command.Kind, request.ConversationId, request.WorkspaceId, request.UserId);
            return GoalCommandResult.Fail(
                "goal_internal_error",
                "Goal 命令执行失败，请查看后端诊断日志。");
        }
    }

    private async Task<GoalCommandResult> HandleStatusAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var goal = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (goal is null)
        {
            var latest = await store.FindLatestAsync(request.WorkspaceId, request.ConversationId, ct);
            if (latest is null)
            {
                return GoalCommandResult.Ok(
                    "当前会话没有 Goal。使用 `/goal <objective> [--rounds N]` 创建（N ∈ 1..256，默认 256）。",
                    EmptySnapshot(request));
            }

            return GoalCommandResult.Ok(BuildStatusMessage(latest), latest.ToSnapshot());
        }

        return GoalCommandResult.Ok(BuildStatusMessage(goal), goal.ToSnapshot());
    }

    private async Task<GoalCommandResult> HandleSetAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var objective = request.Command.Objective!;
        if (!TryResolveRounds(request, out var rounds, out var roundsError))
            return roundsError;

        // 幂等重放：同一 clientRequestId 重投返回首次结果，不创建第二个 Goal。
        var replayed = await store.FindBySourceCommandAsync(request.ClientRequestId, ct);
        if (replayed is not null)
        {
            logger.LogInformation(
                "[GoalCommand] Idempotent replay goal={GoalRunId} command={CommandId}",
                replayed.GoalRunId, request.ClientRequestId);
            return GoalCommandResult.Ok(BuildStatusMessage(replayed), replayed.ToSnapshot());
        }

        var active = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (active is not null)
        {
            return GoalCommandResult.Fail(
                GoalErrorCodes.GoalConflict,
                "当前会话已有一个非终态 Goal；改变目标必须显式 /goal edit 或 /goal replace。",
                active.ToSnapshot());
        }

        var now = DateTimeOffset.UtcNow;
        var goal = new GoalRunEntity
        {
            GoalRunId = Guid.NewGuid().ToString("N"),
            WorkspaceId = request.WorkspaceId,
            CurrentConversationId = request.ConversationId,
            AgentInstanceId = request.AgentInstanceId,
            Objective = objective,
            ObjectiveVersion = 1,
            Status = GoalPhase.Active,
            MaxIterations = rounds,
            IterationsStarted = 0,
            IterationsSettled = 0,
            ActivationEpoch = 1,
            AggregateVersion = 1,
            CreatedByUserId = request.UserId,
            SourceChannel = request.SourceChannel ?? "web",
            SourceCommandId = request.ClientRequestId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        await store.CreateAsync(
            goal,
            request.ClientRequestId,
            ct,
            enqueueContinuation: options.Value.ContinuationEnabled);

        logger.LogInformation(
            "[GoalCommand] Created goal={GoalRunId} conv={ConversationId} rounds={Rounds} channel={Channel} user={UserId}",
            goal.GoalRunId, request.ConversationId, rounds, goal.SourceChannel, request.UserId);

        return GoalCommandResult.Ok(
            $"Goal 已创建并处于 active。Iteration 0/{rounds}。使用 /goal 查看状态，/goal pause 暂停。",
            goal.ToSnapshot());
    }

    private async Task<GoalCommandResult> HandleEditAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var goal = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (goal is null)
            return GoalCommandResult.Fail(GoalErrorCodes.GoalNotFound, "当前会话没有可编辑的 Goal。");

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != goal.AggregateVersion)
            return VersionConflict(goal);

        if (!GoalStateMachine.CanEdit(goal.Status))
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                $"终态 Goal（{goal.Status}）不能编辑；请新建 Goal。",
                goal.ToSnapshot());

        var (mutated, _) = await store.TryMutateAsync(
            goal.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.Objective = request.Command.Objective!;
                g.ObjectiveVersion++;
                // ADR-074 §5.2：edit 递增 activation epoch，使旧续行意图失效。
                g.ActivationEpoch++;
                return true;
            },
            new GoalRunStore.GoalEventAppend(GoalEventTypes.Edited, new { reason = "user_edit" }),
            request.ClientRequestId,
            ct,
            enqueueContinuation: options.Value.ContinuationEnabled && goal.Status == GoalPhase.Active);

        return mutated is null
            ? VersionConflict(goal)
            : GoalCommandResult.Ok(
                $"Goal objective 已更新（revision {mutated.ObjectiveVersion}）；已消费 Iteration {mutated.IterationsStarted}/{mutated.MaxIterations} 保持不变。",
                mutated.ToSnapshot());
    }

    private async Task<GoalCommandResult> HandleReplaceAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var active = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (active is null)
            return await HandleSetAsync(request, ct);

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != active.AggregateVersion)
            return VersionConflict(active);

        if (!GoalStateMachine.CanTransition(active.Status, GoalPhase.Cancelled))
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                $"Goal 处于 {active.Status}，无法 replace。",
                active.ToSnapshot());

        // 两步提交：先终态旧 Goal，再创建新 Goal。两步之间崩溃时旧 Goal 已终态、
        // 新 Goal 未建 —— 客户端重试同一 clientRequestId 幂等补建（source_command_id 唯一）。
        var (cancelled, _) = await store.TryMutateAsync(
            active.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.Status = GoalPhase.Cancelled;
                g.StatusReason = request.Command.Reason ?? "replaced";
                g.ActivationEpoch++;
                g.TerminalAtUtc = timeProvider.GetUtcNow().UtcDateTime;
                return true;
            },
            new GoalRunStore.GoalEventAppend(
                GoalEventTypes.Cancelled,
                new { reason = request.Command.Reason ?? "replaced" }),
            request.ClientRequestId,
            ct);

        if (cancelled is null)
            return VersionConflict(active);

        return await HandleSetAsync(request, ct);
    }

    private async Task<GoalCommandResult> HandlePauseAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var goal = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (goal is null)
            return GoalCommandResult.Fail(GoalErrorCodes.GoalNotFound, "当前会话没有 Goal。");

        if (goal.Status == GoalPhase.Paused)
            return GoalCommandResult.Ok("Goal 已经处于 paused。", goal.ToSnapshot());

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != goal.AggregateVersion)
            return VersionConflict(goal);

        if (!GoalStateMachine.CanTransition(goal.Status, GoalPhase.Paused))
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                $"Goal 处于 {goal.Status}，不能 pause。",
                goal.ToSnapshot());

        var (mutated, _) = await store.TryMutateAsync(
            goal.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.Status = GoalPhase.Paused;
                g.StatusReason = request.Command.Reason;
                g.ActivationEpoch++;
                return true;
            },
            new GoalRunStore.GoalEventAppend(
                GoalEventTypes.Paused,
                new { reason = request.Command.Reason }),
            request.ClientRequestId,
            ct);

        return mutated is null
            ? VersionConflict(goal)
            : GoalCommandResult.Ok(
                $"Goal 已暂停（已消费 Iteration {mutated.IterationsStarted}/{mutated.MaxIterations} 保留）。/goal resume 恢复。",
                mutated.ToSnapshot());
    }

    private async Task<GoalCommandResult> HandleResumeAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var goal = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);

        // 终态 Goal（含 budget_exhausted）不在 FindActive 集合内；
        // resume 的拒绝必须给出准确原因，而不是误导性的"没有 Goal"。
        if (goal is null)
        {
            var latest = await store.FindLatestAsync(request.WorkspaceId, request.ConversationId, ct);
            if (latest is not null && GoalStateMachine.IsTerminal(latest.Status))
            {
                return GoalCommandResult.Fail(
                    GoalErrorCodes.InvalidState,
                    latest.Status == GoalPhase.BudgetExhausted
                        ? "Goal 已达到 accepted Iteration 硬上限，resume 不会重置额度；请新建 Goal。"
                        : $"Goal 已处于终态 {latest.Status}，不能 resume；请新建 Goal。",
                    latest.ToSnapshot());
            }

            return GoalCommandResult.Fail(GoalErrorCodes.GoalNotFound, "当前会话没有 Goal。");
        }

        if (goal.Status == GoalPhase.Active)
            return GoalCommandResult.Ok("Goal 已经处于 active。", goal.ToSnapshot());

        // ADR-074 §5.1：budget_exhausted 不可 resume —— 需要新预算必须显式新建 Goal。
        if (!GoalStateMachine.CanResume(goal.Status))
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                $"终态 Goal（{goal.Status}）不能 resume。",
                goal.ToSnapshot());

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != goal.AggregateVersion)
            return VersionConflict(goal);

        var (mutated, _) = await store.TryMutateAsync(
            goal.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.Status = GoalPhase.Active;
                g.StatusReason = null;
                g.BlockedCode = null;
                g.BlockedMessage = null;
                g.ActivationEpoch++;
                return true;
            },
            new GoalRunStore.GoalEventAppend(GoalEventTypes.Resumed, new { }),
            request.ClientRequestId,
            ct,
            enqueueContinuation: options.Value.ContinuationEnabled);

        return mutated is null
            ? VersionConflict(goal)
            : GoalCommandResult.Ok(
                $"Goal 已恢复 active（Iteration {mutated.IterationsStarted}/{mutated.MaxIterations}，resume 不重置已消费额度）。",
                mutated.ToSnapshot());
    }

    /// <summary>
    /// W3：/goal extend &lt;rounds&gt; —— 额度耗尽的人工出口。仅对 phase=BudgetExhausted 生效：
    /// max_iterations = 已结算迭代数 + rounds（不超过 GoalLimits.MaxIterationsHardLimit），
    /// phase → Active，同事务落 goal.budget_extended 审计事件（payload 含 field/from/to 与
    /// 触发者），并触发下一轮 continuation。Task 绑定已释放/任务已回退时 fail-closed
    /// 返回 goal_binding_released，保持原状态不变。用户权能入口（slash / HTTP），
    /// 不暴露为 agent 侧工具。
    /// </summary>
    private async Task<GoalCommandResult> HandleExtendAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        // 结构化入口可能绕过文本解析器：rounds 缺失一律 fail-closed，绝不默认取值。
        if (request.Command.Rounds is not int rounds)
        {
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidRounds,
                $"/goal extend 需要追加轮数：{GoalLimits.MinIterations}..{GoalLimits.MaxIterationsHardLimit} 的整数（例如 /goal extend 8）。" );
        }

        // budget_exhausted 是终态，不在 FindActive 集合内 —— 必须 FindLatest。
        var goal = await store.FindLatestAsync(request.WorkspaceId, request.ConversationId, ct);
        if (goal is null)
            return GoalCommandResult.Fail(GoalErrorCodes.GoalNotFound, "当前会话没有 Goal。");

        if (!GoalStateMachine.CanExtend(goal.Status))
        {
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                $"Goal 当前处于 {goal.Status}，只有 budget_exhausted 才能 extend。",
                goal.ToSnapshot());
        }

        // fail-closed：结算在预算耗尽时会把 binding 置 terminal 并释放 assignment/reservation
        // （GoalSettlementStore），绑定的任务也已回退为终态 —— 续行链路无法推进，
        // 必须拒绝且保持原状态，绝不静默成功。
        var binding = await store.FindTaskBindingAsync(goal.GoalRunId, ct);
        if (binding is not null)
        {
            var bindingActive = string.Equals(binding.Status, "active", StringComparison.Ordinal)
                && binding.ReleasedAtUtc is null;
            var taskUsable = false;
            if (bindingActive)
            {
                var boundTask = await store.FindTaskAsync(binding.WorkspaceId, binding.TaskId, ct);
                taskUsable = boundTask is not null
                    && boundTask.Status
                        is not (PuddingCode.Tasks.WorkspaceTaskStatus.Completed
                            or PuddingCode.Tasks.WorkspaceTaskStatus.Failed
                            or PuddingCode.Tasks.WorkspaceTaskStatus.Closed
                            or PuddingCode.Tasks.WorkspaceTaskStatus.Cancelled
                            or PuddingCode.Tasks.WorkspaceTaskStatus.Archived);
            }

            if (!bindingActive || !taskUsable)
            {
                return GoalCommandResult.Fail(
                    GoalErrorCodes.GoalBindingReleased,
                    "该 Goal 绑定的 Task 已被释放或已回退（binding 状态："
                    + $"{binding.Status}），extend 无法恢复推进；"
                    + "请先处理任务本身（如 re-open）再考虑新建 Goal。",
                    goal.ToSnapshot());
            }
        }

        // settled + rounds 必须严格落在硬上限内，且确实能开出新迭代；越界/无效一律
        // fail-closed 并给出当前状态下的合法区间，绝不静默钳制。
        var settled = goal.IterationsSettled;
        var headroom = GoalLimits.MaxIterationsHardLimit - settled;
        var newMax = settled + rounds;
        if (rounds > headroom || newMax <= goal.IterationsStarted)
        {
            var allowedHint = headroom <= 0
                ? $"已结算 {settled} 轮已达硬上限 {GoalLimits.MaxIterationsHardLimit}，无法追加。"
                : $"当前已结算 {settled} 轮，合法追加范围 {GoalLimits.MinIterations}..{headroom}。";
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidRounds,
                $"追加 {rounds} 轮会得到无效预算（max_iterations={newMax}，已开始 "
                + $"{goal.IterationsStarted} 轮）。{allowedHint}",
                goal.ToSnapshot());
        }

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != goal.AggregateVersion)
            return VersionConflict(goal);

        var from = goal.MaxIterations;
        var (mutated, _) = await store.TryMutateAsync(
            goal.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.MaxIterations = newMax;
                g.Status = GoalPhase.Active;
                g.StatusReason = null;
                g.BlockedCode = null;
                g.BlockedMessage = null;
                g.TerminalAtUtc = null;
                g.ActivationEpoch++;
                return true;
            },
            new GoalRunStore.GoalEventAppend(
                GoalEventTypes.BudgetExtended,
                new { field = "max_iterations", from, to = newMax, rounds, by = request.UserId }),
            request.ClientRequestId,
            ct,
            enqueueContinuation: options.Value.ContinuationEnabled);

        return mutated is null
            ? VersionConflict(goal)
            : GoalCommandResult.Ok(
                $"Goal 额度已追加 {rounds} 轮（max_iterations {from} → {newMax}），已恢复 active。",
                mutated.ToSnapshot());
    }

    /// <summary>
    /// ADR-092：/goal policy <paused|auto_resume_on_restart>。用户权能入口（slash 文本），
    /// 不暴露为 agent 侧工具。仅对非终态 Goal 生效；写入 goal_runs.resume_policy 并落
    /// goal.policy_changed 审计事件（payload 含 field/from/to）。非法值 fail-closed。
    /// </summary>
    private async Task<GoalCommandResult> HandlePolicyAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        // 结构化入口（Control Plane API/测试）可能绕过文本解析器，服务端仍只接受
        // 规范常量，绝不静默归一化未知值。
        var policy = request.Command.ResumePolicy;
        if (policy is not (GoalResumePolicies.Paused or GoalResumePolicies.AutoResumeOnRestart))
        {
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidResumePolicy,
                $"未知的重启恢复策略 '{policy}'。合法取值：{GoalResumePolicies.Paused}、"
                + $"{GoalResumePolicies.AutoResumeOnRestart}。");
        }

        var goal = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (goal is null)
        {
            // 与 resume 同样的准确拒绝：终态 Goal 给出真实原因，而不是误导性的"没有 Goal"。
            var latest = await store.FindLatestAsync(request.WorkspaceId, request.ConversationId, ct);
            if (latest is not null && GoalStateMachine.IsTerminal(latest.Status))
            {
                return GoalCommandResult.Fail(
                    GoalErrorCodes.InvalidState,
                    $"Goal 已处于终态 {latest.Status}，不能修改重启恢复策略"
                    + "（resume_policy 只对非终态 Goal 有意义）。",
                    latest.ToSnapshot());
            }

            return GoalCommandResult.Fail(GoalErrorCodes.GoalNotFound, "当前会话没有 Goal。");
        }

        if (string.Equals(goal.ResumePolicy, policy, StringComparison.Ordinal))
        {
            return GoalCommandResult.Ok(
                $"Goal 重启恢复策略已经是 {policy}。",
                goal.ToSnapshot());
        }

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != goal.AggregateVersion)
            return VersionConflict(goal);

        var from = goal.ResumePolicy;
        var (mutated, _) = await store.TryMutateAsync(
            goal.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.ResumePolicy = policy;
                return true;
            },
            new GoalRunStore.GoalEventAppend(
                GoalEventTypes.PolicyChanged,
                new { field = "resume_policy", from, to = policy }),
            request.ClientRequestId,
            ct);

        return mutated is null
            ? VersionConflict(goal)
            : GoalCommandResult.Ok(
                policy == GoalResumePolicies.AutoResumeOnRestart
                    ? "Goal 重启恢复策略已设置为 auto_resume_on_restart：宿主重启后将保持 active 并换发激活 fence。"
                    : "Goal 重启恢复策略已设置为 paused：宿主重启后 Goal 将转为 paused（默认行为）。",
                mutated.ToSnapshot());
    }

    private async Task<GoalCommandResult> HandleCancelAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var goal = await store.FindActiveAsync(request.ConversationId, request.AgentInstanceId, ct);
        if (goal is null)
            return GoalCommandResult.Fail(GoalErrorCodes.GoalNotFound, "当前会话没有 Goal。");

        if (request.ExpectedVersion is > 0 && request.ExpectedVersion != goal.AggregateVersion)
            return VersionConflict(goal);

        if (GoalStateMachine.IsTerminal(goal.Status))
            return GoalCommandResult.Ok($"Goal 已处于终态 {goal.Status}。", goal.ToSnapshot());

        if (!GoalStateMachine.CanTransition(goal.Status, GoalPhase.Cancelled))
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                $"Goal 处于 {goal.Status}，不能 cancel。",
                goal.ToSnapshot());

        var (mutated, _) = await store.TryMutateAsync(
            goal.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.Status = GoalPhase.Cancelled;
                g.StatusReason = request.Command.Reason;
                g.ActivationEpoch++;
                g.TerminalAtUtc = timeProvider.GetUtcNow().UtcDateTime;
                return true;
            },
            new GoalRunStore.GoalEventAppend(
                GoalEventTypes.Cancelled,
                new { reason = request.Command.Reason }),
            request.ClientRequestId,
            ct);

        return mutated is null
            ? VersionConflict(goal)
            : GoalCommandResult.Ok(
                "Goal 已取消（可审计终态）。事件、Iteration 与证据不删除。",
                mutated.ToSnapshot());
    }

    private async Task<GoalCommandResult> HandleClearAsync(
        GoalCommandRequest request, CancellationToken ct)
    {
        var latest = await store.FindLatestAsync(request.WorkspaceId, request.ConversationId, ct);
        if (latest is null)
            return GoalCommandResult.Ok("当前会话没有 Goal，无需清除。", EmptySnapshot(request));

        // ADR-074 §11：active Goal 不允许被"藏起来"静默运行 —— 必须先 pause/cancel。
        if (!GoalStateMachine.IsTerminal(latest.Status))
        {
            return GoalCommandResult.Fail(
                GoalErrorCodes.InvalidState,
                "存在非终态 Goal；clear 只清除已结束 Goal 的展示。请先 /goal pause 或 /goal cancel。",
                latest.ToSnapshot());
        }

        var (mutated, _) = await store.TryMutateAsync(
            latest.GoalRunId,
            request.ExpectedVersion ?? 0,
            g =>
            {
                g.ClearedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
                return true;
            },
            new GoalRunStore.GoalEventAppend(GoalEventTypes.Cleared, new { }),
            request.ClientRequestId,
            ct);

        return mutated is null
            ? VersionConflict(latest)
            : GoalCommandResult.Ok(
                "Goal 展示已清除（clear 不删除事件、Iteration、Verification 或 Artifact）。",
                mutated.ToSnapshot());
    }

    /// <summary>
    /// 解析 --rounds：命令显式值或配置默认值；配置越界（如 DefaultMaxIterations>256）
    /// fail closed 返回确定性错误，绝不静默使用越界预算。
    /// </summary>
    private bool TryResolveRounds(
        GoalCommandRequest request, out int rounds, out GoalCommandResult error)
    {
        rounds = request.Command.Rounds ?? options.Value.DefaultMaxIterations;
        if (GoalLimits.IsValidIterationBudget(rounds))
        {
            error = null!;
            return true;
        }

        error = GoalCommandResult.Fail(
            GoalErrorCodes.InvalidRounds,
            $"解析后的 Iteration 预算 {rounds} 越界（允许 {GoalLimits.MinIterations}..{GoalLimits.MaxIterationsHardLimit}）；" +
            "请检查 --rounds 或 GoalRuns:DefaultMaxIterations 配置。");
        return false;
    }

    private GoalCommandResult VersionConflict(GoalRunEntity goal)
        => GoalCommandResult.Fail(
            GoalErrorCodes.VersionConflict,
            $"Goal 已被并发修改（当前 aggregate version {goal.AggregateVersion}）；请刷新后重试。",
            goal.ToSnapshot());

    /// <summary>设计方案 §15.3 风格的 presentation；客户端不得解析它驱动按钮。</summary>
    internal static string BuildStatusMessage(GoalRunEntity goal)
    {
        var phase = goal.Status switch
        {
            GoalPhase.Active => "active",
            GoalPhase.Paused => "paused",
            GoalPhase.Blocked => "blocked",
            GoalPhase.BudgetExhausted => "budget exhausted",
            GoalPhase.Completed => "completed",
            GoalPhase.Cancelled => "cancelled",
            GoalPhase.Failed => "failed",
            _ => goal.Status.ToString().ToLowerInvariant(),
        };

        var lines = new List<string>
        {
            $"Goal {phase} · iteration {goal.IterationsStarted}/{goal.MaxIterations}",
            $"Objective: {goal.Objective}",
            $"Resume policy: {goal.ResumePolicy}",
        };

        if (!string.IsNullOrWhiteSpace(goal.BlockedCode))
            lines.Add($"Blocked: {goal.BlockedCode} - {goal.BlockedMessage}");
        if (!string.IsNullOrWhiteSpace(goal.StatusReason))
            lines.Add($"Reason: {goal.StatusReason}");
        if (!string.IsNullOrWhiteSpace(goal.LastNextAction))
            lines.Add($"Next: {goal.LastNextAction}");

        var commands = goal.Status == GoalPhase.BudgetExhausted
            ? "Commands: /goal extend <rounds> 追加额度 · /goal <objective> 创建新 Goal"
            : GoalStateMachine.IsTerminal(goal.Status)
                ? "Commands: /goal <objective> 创建新 Goal"
                : goal.Status == GoalPhase.Active
                    ? "Commands: /goal pause · /goal cancel · /goal edit · /goal policy"
                    : "Commands: /goal resume · /goal cancel · /goal edit · /goal policy";
        lines.Add(commands);

        return string.Join('\n', lines);
    }

    private static GoalSnapshot EmptySnapshot(GoalCommandRequest request) => new()
    {
        GoalRunId = string.Empty,
        WorkspaceId = request.WorkspaceId,
        ConversationId = request.ConversationId,
        AgentInstanceId = request.AgentInstanceId,
        Objective = string.Empty,
        ObjectiveVersion = 0,
        Phase = GoalPhase.Cancelled,
        MaxIterations = GoalLimits.DefaultMaxIterations,
        IterationsStarted = 0,
        IterationsSettled = 0,
        ActivationEpoch = 0,
        AggregateVersion = 0,
        CreatedAtUtc = DateTimeOffset.MinValue,
        UpdatedAtUtc = DateTimeOffset.MinValue,
    };
}
