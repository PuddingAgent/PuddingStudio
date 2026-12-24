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
    private static readonly HashSet<string> ArgumentIdentityFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "from", "workspaceId", "workspace_id", "actorId", "actor_id", "agentId", "agent_id",
        "principal", "subject", "senderId", "sender_id", "token"
    };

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

    // Only the exact filter path is exempt. Arrays, nested objects and metadata get no exemption.
    public static bool TryFindIdentityField(JsonElement element, ReadOnlySpan<string> allowedFromPath, out string field)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var onPath = !allowedFromPath.IsEmpty && property.NameEquals(allowedFromPath[0]);
                if (ArgumentIdentityFields.Contains(property.Name) && !(onPath && allowedFromPath.Length == 1))
                {
                    field = property.Name;
                    return true;
                }

                if (TryFindIdentityField(property.Value, onPath ? allowedFromPath[1..] : [], out field))
                    return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (TryFindIdentityField(item, [], out field)) return true;
        }

        field = string.Empty;
        return false;
    }

    public static JsonElement ParseSchema(string schemaJson)
    {
        using var document = JsonDocument.Parse(schemaJson);
        return document.RootElement.Clone();
    }
}
