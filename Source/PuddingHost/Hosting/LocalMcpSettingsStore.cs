using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Configuration;
using PuddingMcpServer.Contracts;

namespace PuddingHost.Hosting;

/// <summary>
/// Persists the MCP bind address and port together under <c>Pudding:LocalMcp</c>.
/// <para>
/// Other keys in <c>system.json</c> are parsed into
/// <see cref="JsonNode"/> and written back untouched, so unrelated sections (vault references,
/// taskAutoDispatch, …) survive a round-trip. The write is temp-file + atomic replace because
/// the file is watched by the configuration provider (<c>reloadOnChange: true</c>); a half
/// written JSON would fail the reload and silently keep the previous snapshot.
/// </para>
/// </summary>
public static class LocalMcpSettingsStore
{
    /// <summary>Configuration key read by <see cref="LocalMcpService"/> at startup.</summary>
    public const string PortKey = "Pudding:LocalMcp:Port";

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    public static async Task WriteEndpointAsync(PuddingDataPaths paths, int port, string bindAddress, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        if (!McpServerOptions.IsSupportedBindAddress(bindAddress))
            throw new ArgumentOutOfRangeException(nameof(bindAddress));

        var path = paths.SystemConfigFile("system.json");
        await SystemJsonWriteGate.UpdateAsync(path, async token =>
        {
            var root = File.Exists(path)
                ? Parse(await File.ReadAllTextAsync(path, token).ConfigureAwait(false))
                : new JsonObject();
            var localMcp = Section(Section(root, "Pudding"), "LocalMcp");
            localMcp["Port"] = port;
            localMcp["BindAddress"] = bindAddress;
            return root.ToJsonString(Format) + Environment.NewLine;
        }, ct).ConfigureAwait(false);
    }

    private static JsonObject Parse(string json)
    {
        var node = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                AllowDuplicateProperties = false
            });
        return node as JsonObject ?? throw new InvalidOperationException("本机配置的顶层必须是 JSON 对象。");
    }

    private static JsonObject Section(JsonObject parent, string name)
    {
        if (!parent.TryGetPropertyValue(name, out var value))
            parent[name] = value = new JsonObject();
        return value as JsonObject ?? throw new JsonException("本机配置中的服务设置必须是 JSON 对象。");
    }
}
