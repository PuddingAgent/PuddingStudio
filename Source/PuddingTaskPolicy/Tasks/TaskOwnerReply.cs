namespace PuddingPlatform.Services.Tasks;

public sealed record TaskOwnerReply(string AssignmentId, string AgentId, DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc);
