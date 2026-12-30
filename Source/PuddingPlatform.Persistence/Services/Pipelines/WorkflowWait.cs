namespace PuddingPlatform.Services.Pipelines;

internal sealed record WorkflowWait(string RunId, string NodeId, int Attempt, string Head, string Worktree, bool Active);
