using System.Collections.Frozen;
using System.Text.Json;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Broker;

internal sealed class NodeToolSet
{
    private static readonly FrozenSet<string> Allowed = NodeTools.Baseline.Concat(NodeTools.Cli)
        .Append("file.grep").ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string> AllowedProbes = NodeTools.Shells.Select(name => "shell." + name)
        .Append("tool.rg").ToFrozenSet(StringComparer.Ordinal);

    public uint Version { get; }
    public FrozenSet<string> Names { get; }
    public FrozenSet<string> Probes { get; }

    public NodeToolSet(uint version, ICollection<string> names, ICollection<string> probes)
    {
        if (version > NodeTools.Version || version == 0 && names.Count != 0 ||
            names.Count > 128 || probes.Count > 16 ||
            names.Concat(probes).Any(s => s.Length is 0 or > 64 ||
                s.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('.' or '_' or '-'))))
            throw new InvalidDataException("节点工具声明无效。");

        Version = version;
        Names = (version == 0 ? NodeTools.Baseline : names.Where(Allowed.Contains)).ToFrozenSet(StringComparer.Ordinal);
        Probes = probes.Where(AllowedProbes.Contains).ToFrozenSet(StringComparer.Ordinal);
    }

    public bool Supports(ToolCall call)
    {
        // Resolve aliases for comparison only. Never rewrite the sealed payload or its digest.
        var name = call.Tool switch
        {
            "read_file" => "file.read",
            "write_file" => "file.write",
            "edit_file" when Version == 0 => "file.write", // v1 patch port
            "list_directory" => "file.list",
            "find_files" => "file.search",
            "git" => GitTool(call),
            _ => call.Tool
        };
        return Names.Contains(name) || Version == 0 && NodeTools.Cli.Contains(name);
    }

    private static string GitTool(ToolCall call)
    {
        try
        {
            using var args = JsonDocument.Parse(call.Arguments.Memory);
            if (args.RootElement.ValueKind == JsonValueKind.Object &&
                args.RootElement.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String)
                return "git." + action.GetString();
        }
        catch (JsonException) { }
        return "";
    }
}
