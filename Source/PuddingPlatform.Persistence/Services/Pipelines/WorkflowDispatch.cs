namespace PuddingPlatform.Services.Pipelines;

internal sealed record WorkflowDispatch(string Operation, string Workspace, string Task, string Run, string Node,
    int Generation, string Mode, string Receiver, string Session, long Due, string State, string Policy,
    long Version, string? Request, string? Command, string? Result, long? Accepted, string? Error, long Created);
