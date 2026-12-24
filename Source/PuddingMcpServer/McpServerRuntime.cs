using System.Text.Json;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer;

/// <summary>
/// Protocol core: tool registry, token authentication delegation and session store.
/// Transport (HTTP endpoints) lives in <see cref="McpServerMiddleware"/>.
/// </summary>
public sealed class McpServerRuntime
{
    private readonly Dictionary<string, IMcpServerToolHandler> _tools = new(StringComparer.Ordinal);
    private readonly IMcpTokenAuthenticator _authenticator;
    private readonly McpSessionStore _sessions;
    private readonly McpServerOptions _options;

    public McpServerRuntime(
        McpServerOptions options,
        IMcpTokenAuthenticator authenticator,
        IEnumerable<IMcpServerToolHandler> tools)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(tools);
        options.Validate();
        _options = options;
        _authenticator = authenticator;
        _sessions = new McpSessionStore(options);

        foreach (var tool in tools)
        {
            if (tool is null)
            {
                throw new ArgumentException("Tool handlers must not be null.", nameof(tools));
            }

            var descriptor = tool.Descriptor;
            if (descriptor is null || !descriptor.IsValid)
            {
                throw new ArgumentException("Tool handlers must declare a descriptor with a non-empty name.", nameof(tools));
            }

            ValidateSchema(descriptor);
            if (!_tools.TryAdd(descriptor.Name, tool))
            {
                throw new ArgumentException($"Duplicate MCP tool name '{descriptor.Name}'.", nameof(tools));
            }
        }
    }

    public McpServerOptions Options => _options;

    public McpSessionStore Sessions => _sessions;

    public IReadOnlyList<McpToolDescriptor> ListTools(ExternalAgentPrincipal principal) =>
        _tools.Values
            .Select(handler => handler.Descriptor)
            .Where(descriptor => McpToolAuthorization.IsAllowed(principal, descriptor))
            .ToArray();

    public bool TryGetHandler(string name, out IMcpServerToolHandler handler)
    {
        if (_tools.TryGetValue(name, out var found))
        {
            handler = found;
            return true;
        }

        handler = null!;
        return false;
    }

    public async Task<McpAuthResult> AuthenticateAsync(string accessToken, CancellationToken cancellationToken) =>
        await _authenticator.AuthenticateAsync(accessToken, cancellationToken);

    internal static Task<McpToolResult> InvokeAsync(IMcpServerToolHandler handler,
        ExternalAgentPrincipal principal, JsonElement arguments, IMcpProgressReporter progress,
        CancellationToken cancellationToken) =>
        handler.InvokeAsync(new McpToolInvocationContext
        {
            AgentId = principal.AgentId,
            WorkspaceId = principal.WorkspaceId,
            ActorId = principal.ActorId,
            Principal = principal,
            ToolName = handler.Descriptor.Name
        }, arguments, progress, cancellationToken);

    private static void ValidateSchema(McpToolDescriptor descriptor)
    {
        try
        {
            using var document = JsonDocument.Parse(descriptor.InputSchemaJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"Tool '{descriptor.Name}' input schema must be a JSON object.");
            }
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"Tool '{descriptor.Name}' input schema is not valid JSON.", nameof(descriptor), exception);
        }
    }
}
