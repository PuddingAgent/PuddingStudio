using PuddingCode.Platform;
using PuddingCode.Models;

namespace PuddingRuntime.Services.Messaging;

/// <summary>Account and main conversation independently verified by the host for a CLI recipient.</summary>
public sealed record CliInboxRoute(string ActorId, string SessionId, string DisplayName)
{
    // Only the host can supply this text, reconstructed from a verified user invitation.
    public string? DiscussionPrompt { get; init; }
    public string? AssignmentId { get; init; }
}

public interface ICliInboxRouteResolver
{
    Task<CliInboxRoute?> ResolveAsync(MessageInboxItem item, CancellationToken ct);
}
