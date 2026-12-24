using System.Collections.Immutable;

namespace PuddingMcpServer.Contracts;

/// <summary>
/// Server-bound identity resolved from an access token. Callers never supply identity fields in the request body.
/// </summary>
public sealed record ExternalAgentPrincipal
{
    public required string AgentId { get; init; }
    public required string WorkspaceId { get; init; }
    public string? ActorId { get; init; }
    public string? TokenSubject { get; init; }
    public ImmutableHashSet<string> AllowedPermissions { get; init; } = ImmutableHashSet<string>.Empty;
    public ImmutableHashSet<string> AllowedToolPacks { get; init; } = ImmutableHashSet<string>.Empty;
    public bool Enabled { get; init; } = true;

    /// <summary>Cancelled when this credential generation loses access, including on rotation.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationToken Revoked { get; init; }

    public bool IsValid => !string.IsNullOrWhiteSpace(AgentId) && !string.IsNullOrWhiteSpace(WorkspaceId);
}

public sealed record McpAuthResult
{
    public ExternalAgentPrincipal? Principal { get; init; }
    public string? FailureReason { get; init; }

    public bool Succeeded => Principal is not null && Principal.IsValid && Principal.Enabled && FailureReason is null;

    public static McpAuthResult Success(ExternalAgentPrincipal principal) => new() { Principal = principal };

    public static McpAuthResult Failure(string reason) => new() { FailureReason = reason };
}

/// <summary>Resolves a bearer token to its bound principal. Implementations must never log the raw token.</summary>
public interface IMcpTokenAuthenticator
{
    ValueTask<McpAuthResult> AuthenticateAsync(string accessToken, CancellationToken cancellationToken = default);
}
