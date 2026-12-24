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

    /// <summary>
    /// Write <paramref name="port"/> to the <c>Pudding.LocalMcp.Port</c> leaf of <c>system.json</c>.
    /// Throws <see cref="InvalidOperationException"/> when the existing file is not a JSON object;
    /// callers treat that as a failed update and leave the listener on its previous port.
    /// </summary>
    public static async Task WritePortAsync(PuddingDataPaths paths, int port, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        var path = paths.SystemConfigFile("system.json");
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var existing = File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null;
        var root = string.IsNullOrWhiteSpace(existing)
            ? new JsonObject()
            : JsonNode.Parse(existing) as JsonObject
              ?? throw new InvalidOperationException($"{path} 的顶层不是 JSON 对象，拒绝改写。");

        if (root["Pudding"] is not JsonObject pudding)
        {
            pudding = new JsonObject();
            root["Pudding"] = pudding;
        }

        if (pudding["LocalMcp"] is not JsonObject localMcp)
        {
            localMcp = new JsonObject();
            pudding["LocalMcp"] = localMcp;
        }

        localMcp["Port"] = port;

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, IndentSize = 2 })
                   + Environment.NewLine;
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json, ct).ConfigureAwait(false);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }
}
