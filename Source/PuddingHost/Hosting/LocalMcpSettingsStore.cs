using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Configuration;

namespace PuddingHost.Hosting;

/// <summary>
/// Persists the fixed loopback port for the local MCP listener into
/// <c>&lt;DataRoot&gt;/config/system.json</c> under <c>Pudding:LocalMcp:Port</c>.
/// <para>
/// Only that single leaf is touched: every other key in <c>system.json</c> is parsed into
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

    private static readonly SemaphoreSlim WriteGate = new(1, 1);
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    public static async Task WritePortAsync(PuddingDataPaths paths, int port, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        var path = paths.SystemConfigFile("system.json");
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = File.Exists(path)
                ? Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))
                : new JsonObject();
            var localMcp = Section(Section(root, "Pudding"), "LocalMcp");
            localMcp["Port"] = port;
            // AtomicFileWriter flushes a unique sibling and retries Windows sharing violations.
            await AtomicFileWriter.WriteAsync(path, root.ToJsonString(Format) + Environment.NewLine, ct)
                .ConfigureAwait(false);
        }
        finally { WriteGate.Release(); }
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
