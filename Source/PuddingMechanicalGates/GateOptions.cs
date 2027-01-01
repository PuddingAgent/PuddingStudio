using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PuddingMechanicalGates;

internal sealed record GateExtension(string Id, string FileName, string[] Arguments, string[]? Prefixes = null,
    bool Required = true, bool Enabled = true);

internal sealed record GateOptions
{
    internal const string Git = "git_hygiene_and_scope";
    internal const string DotNet = "dotnet_build_arch_test";
    internal const string Frontend = "frontend_static_budget";
    internal const string Docs = "docs_frontmatter_links";

    public int TimeoutSeconds { get; init; } = 600;
    public int MaxOutputBytes { get; init; } = 256 * 1024;
    public int MaxFileBytes { get; init; } = 5 * 1024 * 1024;
    public string[] DisabledSuites { get; init; } = [];
    public GateExtension[] Extensions { get; init; } = [];

    // Workspace policy is administrator-controlled. Never discover or override policy from a submitted tree.
    internal static GateOptions Load(string workspace)
    {
        string file = Path.Combine(workspace, "config", "static-gates.json");
        if (!File.Exists(file)) return new();
        GatePaths.RejectLinks(file);
        var options = JsonSerializer.Deserialize<GateOptions>(File.ReadAllBytes(file), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
        if (options == null || options.TimeoutSeconds is < 1 or > 3600 ||
            options.MaxOutputBytes is < 256 or > 16 * 1024 * 1024 || options.MaxFileBytes <= 0 ||
            options.DisabledSuites == null || options.DisabledSuites.Any(s => s is not (DotNet or Frontend or Docs)) ||
            options.Extensions == null)
            throw new InvalidDataException("Invalid static-gates.json limits or suites. Git hygiene is mandatory.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Git, DotNet, Frontend, Docs };
        foreach (var item in options.Extensions)
        {
            if (item == null || string.IsNullOrEmpty(item.Id) || !ids.Add(item.Id) ||
                !Regex.IsMatch(item.Id, @"^[a-zA-Z0-9_.-]+\z") ||
                item.FileName is not ("dotnet" or "node" or "python" or "pnpm") ||
                item.Arguments is not { Length: > 0 } ||
                item.Arguments.Any(a => string.IsNullOrEmpty(a) || !Regex.IsMatch(a, @"^[\w./=-]+\z") ||
                    a.StartsWith('/') || a.Contains("=/") || a.Contains("..")) ||
                item.Prefixes?.Any(p => !GatePaths.ValidRelative(p)) == true)
                throw new InvalidDataException("Invalid static-gates.json extension. Use a unique id and relative tool arguments.");
        }
        return options;
    }
}
