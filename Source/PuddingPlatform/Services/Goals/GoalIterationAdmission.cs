using PuddingCode.Goals;
using PuddingGoalPolicy;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Goals;

/// <summary>把当前 Goal 映射为纯策略事实。派发与受理分别调用，事务内不能复用预检快照。</summary>
internal static class GoalIterationAdmission
{
    internal static (string Code, string Message)? Check(
        GoalRunEntity goal, int epoch, int version, int? requestedIteration = null)
    {
        var admission = GoalContinuationPolicy.CheckAdmission(
            active: goal.Status == GoalPhase.Active,
            epochMatches: goal.ActivationEpoch == epoch,
            versionMatches: goal.AggregateVersion == version,
            canAcceptIteration: GoalStateMachine.CanAcceptNewIteration(
                goal.Status, goal.MaxIterations, goal.IterationsStarted),
            iterationMatches: goal.IterationsSettled == goal.IterationsStarted
                && (requestedIteration is null || requestedIteration == goal.IterationsStarted + 1));

        return admission switch
        {
            ContinuationAdmission.Allowed => null,
            ContinuationAdmission.Inactive => (GoalContinuationAcceptanceErrorCodes.GoalInactive,
                $"Goal is {goal.Status}, not active."),
            ContinuationAdmission.StaleEpoch => (GoalContinuationAcceptanceErrorCodes.StaleEpoch,
                $"Goal epoch changed from {epoch} to {goal.ActivationEpoch}."),
            ContinuationAdmission.StaleVersion => (GoalContinuationAcceptanceErrorCodes.StaleVersion,
                $"Goal version changed from {version} to {goal.AggregateVersion}."),
            ContinuationAdmission.BudgetExhausted => (GoalContinuationAcceptanceErrorCodes.BudgetExhausted,
                "Goal has no remaining accepted Iteration budget."),
            ContinuationAdmission.IterationConflict => (GoalContinuationAcceptanceErrorCodes.IterationConflict,
                "Another Goal Iteration is already accepted or the requested number is stale."),
            _ => throw new ArgumentOutOfRangeException(nameof(admission)),
        };
    }
}
