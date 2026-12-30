using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PuddingCode.Models;

/// <summary>Responses 发送与预算估算共用的工具结构及 JSON 编码。</summary>
public static class ResponsesPayload
{
    // This JSON is sent as application/json, never embedded in HTML. Keep Unicode
    // and nested tool JSON compact instead of expanding them into \uXXXX escapes.
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(JsonNode node) => node.ToJsonString(RequestJsonOptions);

    public static JsonObject BuildTool(string name, string description, ToolParameterSchema schema) => new()
    {
        ["type"] = "function",
        ["name"] = name,
        ["description"] = description,
        ["parameters"] = BuildParametersNode(name, schema),
    };

    private static JsonNode BuildParametersNode(string name, ToolParameterSchema schema)
    {
        if (schema.RawJsonSchema is { ValueKind: JsonValueKind.Object } rawSchema)
        {
            return JsonNode.Parse(rawSchema.GetRawText())
                ?? throw new InvalidOperationException($"Tool '{name}' has an invalid raw JSON schema.");
        }

        var properties = new JsonObject();
        foreach (var parameter in schema.Properties)
        {
            properties[parameter.Name] = new JsonObject
            {
                ["type"] = parameter.Type,
                ["description"] = parameter.Description,
            };
        }

        var required = new JsonArray();
        foreach (var requiredName in schema.Required)
            required.Add(requiredName);

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
        };
    }
}
