namespace PuddingCode.Pipelines;

public enum TaskPipelineRunStatus
{
    Active = 0,
    Paused = 1,
    AwaitingApproval = 2,
    AwaitingHumanInput = 3,
    Completed = 4,
    Failed = 5,
    Cancelled = 6
}
