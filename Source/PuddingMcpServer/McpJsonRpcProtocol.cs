using System.Text.Json;

namespace PuddingMcpServer;

internal static class McpJsonRpcErrors
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int Unauthorized = -32001;
    public const int ToolNotPermitted = -32003;
    public const int SessionNotFound = -32004;
}

internal readonly record struct McpJsonRpcRequest(string Method, JsonElement? Id, JsonElement? Params, bool IsNotification);

internal static class McpJsonRpcProtocol
{
    private static readonly string[] EnvelopeIdentityFields =
    [
        "from", "workspaceId", "workspace_id", "actorId", "actor_id", "agentId", "agent_id",
        "principal", "subject", "senderId", "sender_id", "token"
    ];

    // Tool arguments may legitimately use "from" as a filter (hub_wait_inbox), so only
    // unambiguous identity claims are rejected inside the arguments object.
    private static readonly string[] ArgumentIdentityFields =
    [
        "workspaceId", "workspace_id", "actorId", "actor_id", "agentId", "agent_id",
        "principal", "subject", "token"
    ];

    public static bool TryParseRequest(JsonElement root, out McpJsonRpcRequest request, out string error)
    {
        request = default;
        error = string.Empty;

        if (!root.TryGetProperty("jsonrpc", out var jsonrpc) ||
            jsonrpc.ValueKind != JsonValueKind.String ||
            !string.Equals(jsonrpc.GetString(), "2.0", StringComparison.Ordinal))
        {
            error = "jsonrpc must be \"2.0\".";
            return false;
        }

        if (!root.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(methodElement.GetString()) ||
            methodElement.GetString()!.Length > 200)
        {
            error = "method must be a non-empty string.";
            return false;
        }

        JsonElement? id = null;
        var isNotification = true;
        if (root.TryGetProperty("id", out var idElement))
        {
            switch (idElement.ValueKind)
            {
                case JsonValueKind.String:
                case JsonValueKind.Number:
                    id = idElement.Clone();
                    isNotification = false;
                    break;
                case JsonValueKind.Null:
                    break;
                default:
                    error = "id must be a string or a number.";
                    return false;
            }
        }

        JsonElement? parameters = null;
        if (root.TryGetProperty("params", out var paramsElement) && paramsElement.ValueKind != JsonValueKind.Null)
        {
            if (paramsElement.ValueKind != JsonValueKind.Object)
            {
                error = "params must be a JSON object.";
                return false;
            }

            parameters = paramsElement.Clone();
        }

        request = new McpJsonRpcRequest(methodElement.GetString()!, id, parameters, isNotification);
        return true;
    }

    public static bool TryFindIdentityField(JsonElement element, bool includeFrom, out string field)
    {
        field = string.Empty;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var forbidden = includeFrom ? EnvelopeIdentityFields : ArgumentIdentityFields;
        foreach (var property in element.EnumerateObject())
        {
            foreach (var candidate in forbidden)
            {
                if (string.Equals(property.Name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    field = property.Name;
                    return true;
                }
            }
        }

        return false;
    }

    public static JsonElement ParseSchema(string schemaJson)
    {
        using var document = JsonDocument.Parse(schemaJson);
        return document.RootElement.Clone();
    }
}
