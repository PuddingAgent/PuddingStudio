using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntime.Services;

internal static class BufferedCompletion
{
    internal static async Task<TurnRoundAction> RunAsync(AgentTurnOrchestrator services, BufferedTurnState turn)
    {
        turn.History.Add(new ChatMessage(ChatRole.Assistant, turn.RawText,
            ReasoningContent: turn.LlmResp.ReasoningContent,
            ContinuationState: turn.LlmResp.ContinuationState) { SourceTurnId = turn.Request.ExecutionIdentity?.TurnId });

        // Steering may arrive while the model is producing what would otherwise be
        // the final response. Consume it at this safe boundary and keep the same Turn
        // alive for one more model request instead of leaking it into a later Turn.
        if (turn.Round < turn.MaxRounds - 1)
        {
            var lateSteeringCount = await services.Steering.TryInjectSteeringMessageAsync(
                turn.Request,
                turn.Instance.AgentInstanceId,
                turn.History,
                turn.Round,
                turn.ExecTrace,
                turn.Ct);
            turn.LoopCtx.Audit?.Steering(lateSteeringCount);
            if (lateSteeringCount > 0)
            {
                services._journal.Record(turn.Request.SessionId, new TurnRecord
                {
                    Round = turn.Round,
                    StartedAt = turn.TurnStart,
                    CompletedAt = DateTimeOffset.UtcNow,
                    Status = "CONTINUE",
                    MessageSummary = $"Applied {lateSteeringCount} late steering message(s).",
                });
                services._logger.LogInformation(
                    "[AgentExec:Steering] Continuing after {Count} late steering message(s) session={Session} round={Round}",
                    lateSteeringCount,
                    turn.Request.SessionId,
                    turn.Round + 1);
                return TurnRoundAction.Retry;
            }
        }

        turn.LoopResp = AgentLoopResponse.Parse(turn.RawText);
        turn.FinalMessage = turn.LoopResp.Message ?? turn.RawText;
        if (turn.ExpectedOutputTracker.ShouldAutoComplete(turn.LoopResp, turn.FinalMessage))
        {
            turn.LoopResp = new AgentLoopResponse
            {
                Status = "DONE",
                Message = turn.FinalMessage,
                Meta = new AgentLoopMeta
                {
                    Reason = "Runtime accepted an unstructured response that satisfied the expected output contract.",
                    Confidence = 1,
                },
            };
            services._logger.LogInformation(
                "[AgentExec] Promoted contract-complete plain output to DONE session={Session} round={Round}",
                turn.Request.SessionId,
                turn.Round + 1);
            await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.output_contract.completed", new
            {
                sub_agent_id = turn.Request.SessionId,
                round = turn.Round + 1,
                completion_source = "canonical_plain_text",
            });
        }
        else
        {
            turn.ExpectedOutputTracker.Observe(turn.FinalMessage);
        }

        await services.FireHooksAsync(h => h.OnRoundCompleteAsync(turn.LoopCtx, turn.Round, turn.LoopResp, turn.Ct));
        await services.SubAgentRuns.TryAppendSubAgentEventAsync(turn.SubAgentRunId, "subagent.round.completed", new
        {
            sub_agent_id = turn.Request.SessionId,
            round = turn.Round + 1,
            status = turn.LoopResp.Status,
            tool_calls = turn.TotalToolCalls,
        });
        turn.ProgressReportState = await services.ProgressReports.TryPlanSubAgentProgressReportAsync(
            turn.SubAgentRunId, turn.Request.SessionId, turn.Round + 1, turn.TotalToolCalls, turn.ProgressReportState);

        // ── CompletionPolicy 裁决 ─────────────────────────────
        var verdict = services._completionPolicy.Evaluate(
            turn.LoopCtx, turn.LoopResp, services._journal.GetTurns(turn.Request.SessionId),
            turn.Ct.IsCancellationRequested,
            services._controlRegistry.IsFrozen(turn.Request.SessionId));

        if (verdict == CompletionVerdict.Completed)
        {
            if (turn.ExpectedOutputTracker.RestoreIfFinalIsIncomplete(ref turn.FinalMessage))
            {
                services._logger.LogWarning(
                    "[AgentExec] Restored prior contract-complete output session={Session} round={Round}",
                    turn.Request.SessionId,
                    turn.Round + 1);
            }

            services._journal.Record(turn.Request.SessionId, new TurnRecord
            {
                Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                Status = "DONE", MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
            });
            turn.StopReason = AgentLoopStopReason.Done;
            turn.ExecState  = AgentExecutionState.Completed;
            services._logger.LogInformation(
                "[AgentExec] DONE round={Round} session={Session}", turn.Round + 1, turn.Request.SessionId);
            await services.FireHooksAsync(h => h.OnCompletedAsync(turn.LoopCtx, turn.FinalMessage, turn.Ct));

            // goal 续跑（默认关）：模型说完成，但目标仍 active/armed 且账本还有余量 → 再来一轮。
            // 判定与轮次记账都在 GoalContinuationGate 里；关闭时本分支不成立，行为与改动前等价。
            if (GoalContinuationGate.TryContinue(turn.Request.SessionId, turn.Round, out var goalRound))
            {
                services._logger.LogInformation(
                    "[AgentExec:GoalContinue] round={Round} goalRound={GoalRound} session={Session}",
                    turn.Round + 1, goalRound, turn.Request.SessionId);
                services._journal.Record(turn.Request.SessionId, new TurnRecord
                {
                    Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                    Status = "GOAL_CONTINUE", MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
                });
                turn.StopReason = AgentLoopStopReason.Done;
                turn.ExecState = AgentExecutionState.Running;
                return TurnRoundAction.Retry;
            }

            return TurnRoundAction.Stop;
        }

        if (verdict == CompletionVerdict.Waiting)
        {
            services._journal.Record(turn.Request.SessionId, new TurnRecord
            {
                Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                Status = "WAIT", MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
            });
            turn.StopReason = AgentLoopStopReason.Waiting;
            turn.ExecState  = AgentExecutionState.WaitingEvent;

            // 生成 ResumeAnchor，供 Controller 在条件命中后唤醒
            turn.ResumeAnchorId = Guid.NewGuid().ToString("N");
            services._journal.SetAnchor(turn.Request.SessionId, new ResumeAnchor
            {
                AnchorId  = turn.ResumeAnchorId,
                SessionId = turn.Request.SessionId,
                CreatedAt = DateTimeOffset.UtcNow,
                WaitType  = nameof(AgentExecutionState.WaitingEvent),
                WaitReason = turn.LoopResp.Meta?.Reason,
                LastRound = turn.Round,
                TaskPlanId = turn.Request.TaskPlanId,
                TaskNodeId = turn.Request.TaskNodeId,
                ParentTaskNodeId = turn.Request.ParentTaskNodeId,
                DelegationDepth = turn.Request.DelegationDepth,
                MaxDelegationDepth = turn.Request.MaxDelegationDepth,
                RoleInPlan = turn.Request.RoleInPlan,
                AllowSubDelegation = turn.Request.AllowSubDelegation,
                AllowAgentCreation = turn.Request.AllowAgentCreation,
                AssignedObjective = turn.Request.AssignedObjective,
                ExpectedOutputContract = turn.Request.ExpectedOutputContract,
                ActiveTask = turn.Request.ActiveTask,
            });
            services._logger.LogInformation(
                "[AgentExec] WAIT round={Round} session={Session} reason={Reason} anchorId={AnchorId}",
                turn.Round + 1, turn.Request.SessionId, turn.LoopResp.Meta?.Reason, turn.ResumeAnchorId);
            services._sessionManager.MarkWaitingEvent(turn.Request.SessionId);
            await services.FireHooksAsync(h => h.OnWaitingAsync(turn.LoopCtx, turn.LoopResp, turn.Ct));
            return TurnRoundAction.Stop;
        }

        if (verdict == CompletionVerdict.Failed)
        {
            var failedReason = !string.IsNullOrWhiteSpace(turn.LoopResp.Meta?.Reason)
                ? turn.LoopResp.Meta!.Reason!.Trim()
                : (!string.IsNullOrWhiteSpace(turn.FinalMessage) && !string.Equals(turn.FinalMessage, "(no response)", StringComparison.Ordinal)
                    ? AgentTurnOrchestrator.Truncate(turn.FinalMessage.Trim(), 500)
                    : "Agent signaled FAILED");
            services._journal.Record(turn.Request.SessionId, new TurnRecord
            {
                Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                Status = "FAILED", MessageSummary = AgentTurnOrchestrator.Truncate(turn.FinalMessage, 512),
            });
            turn.ExecutionError = failedReason;
            turn.StopReason = AgentLoopStopReason.Failed;
            turn.ExecState  = AgentExecutionState.Failed;
            services._logger.LogWarning(
                "[AgentExec] FAILED round={Round} session={Session} reason={Reason}",
                turn.Round + 1, turn.Request.SessionId, failedReason);
            await services.FireHooksAsync(h => h.OnFailedAsync(
                turn.LoopCtx, failedReason, null, turn.Ct));
            return TurnRoundAction.Stop;
        }

        if (verdict == CompletionVerdict.Cancelled)
        {
            services._journal.Record(turn.Request.SessionId, new TurnRecord
            {
                Round = turn.Round, StartedAt = turn.TurnStart, CompletedAt = DateTimeOffset.UtcNow,
                Status = "CANCELLED",
            });
            turn.StopReason = AgentLoopStopReason.Cancelled;
            turn.ExecState  = AgentExecutionState.Cancelled;
            await services.FireHooksAsync(h => h.OnCancelledAsync(turn.LoopCtx, turn.Ct));
            return TurnRoundAction.Stop;
        }

        return TurnRoundAction.Next;
    }
}
