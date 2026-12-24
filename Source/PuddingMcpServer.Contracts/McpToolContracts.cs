using System.Collections.Immutable;
using System.Text.Json;

namespace PuddingMcpServer.Contracts;

/// <summary>A tool exposed through MCP tools/list and the local HTTP JSON fallback.</summary>
public sealed record McpToolDescriptor
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string InputSchemaJson { get; init; } = """{"type":"object","properties":{}}""";
    public string? RequiredPermission { get; init; }
    public string? RequiredToolPack { get; init; }
    /// <summary>Allows only the top-level "from" argument as an inbox filter.</summary>
    public bool AllowsFromFilter { get; init; }

    public bool IsValid => !string.IsNullOrWhiteSpace(Name);
}

public sealed record McpToolInvocationContext
{
    public required string AgentId { get; init; }
    public required string WorkspaceId { get; init; }
    public string? ActorId { get; init; }
    public required ExternalAgentPrincipal Principal { get; init; }
    public string? ToolName { get; init; }
}

public sealed record McpToolContent
{
    public string Type { get; init; } = "text";
    public string Text { get; init; } = string.Empty;

    public static McpToolContent FromText(string text) => new() { Type = "text", Text = text };
}

public sealed record McpToolResult
{
    public bool IsError { get; init; }
    public ImmutableArray<McpToolContent> Content { get; init; } = [];

    public static McpToolResult Text(string text, bool isError = false) =>
        new() { Content = [McpToolContent.FromText(text)], IsError = isError };

    public static McpToolResult Error(string message) => Text(message, isError: true);
}

public interface IMcpServerToolHandler
{
    McpToolDescriptor Descriptor { get; }

    Task<McpToolResult> InvokeAsync(
        McpToolInvocationContext context,
        JsonElement arguments,
        IMcpProgressReporter progress,
        CancellationToken cancellationToken);
}

/// <summary>Thrown by a tool handler when the supplied arguments are invalid.</summary>
public sealed class McpToolInputException : Exception
{
    public McpToolInputException(string message) : base(message) { }
}

public static class McpToolAuthorization
{
    public static bool IsAllowed(ExternalAgentPrincipal principal, McpToolDescriptor descriptor)
    {
        if (descriptor.RequiredPermission is { Length: > 0 } permission &&
            !principal.AllowedPermissions.Contains(permission))
        {
            return false;
        }

        if (descriptor.RequiredToolPack is { Length: > 0 } pack &&
            !principal.AllowedToolPacks.Contains(pack))
        {
            return false;
        }

        return true;
    }
}
