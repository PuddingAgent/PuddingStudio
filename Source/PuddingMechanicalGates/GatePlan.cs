using System.Xml.Linq;

namespace PuddingMechanicalGates;

internal static class GatePlan
{
    internal const string Web = "Source/PuddingPlatformAdmin";
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

    internal static bool DotNetChange(string path) =>
        path.EndsWith(".cs", IgnoreCase) || path.EndsWith(".csproj", IgnoreCase) ||
        Path.GetFileName(path).StartsWith("Directory.Build.", IgnoreCase);

    internal static bool IsDoc(string path) =>
        path.StartsWith("Docs/", IgnoreCase) && path.EndsWith(".md", IgnoreCase);

    internal static IEnumerable<GateCommand> Select(string root, string[] changed, string[] current,
        string[] projects, GateOptions options)
    {
        bool Enabled(string id) => !options.DisabledSuites.Contains(id);
        if (Enabled(GateOptions.DotNet) && changed.Any(DotNetChange))
            foreach (var check in DotNetCommands(root, changed.Where(DotNetChange), projects))
                yield return check;

        if (Enabled(GateOptions.Frontend) && changed.Any(p => p.StartsWith(Web + "/", IgnoreCase)))
        {
            // The checked-in build script runs check-chat-bundle-budget.cjs after the production build.
            foreach (var step in new[] { "check:layers", "tsc", "biome:lint", "lint:ui-copy", "build" })
                yield return new(GateOptions.Frontend, "pnpm", ["run", step], Web);
        }
        if (Enabled(GateOptions.Docs) && changed.Any(IsDoc))
        {
            var docs = current.Where(IsDoc).ToArray();
            foreach (var batch in Batches(docs))
            {
                yield return new(GateOptions.Docs, "python", ["Tools/Docs/front_matter.py", "--check", "--paths", .. batch]);
                yield return new(GateOptions.Docs, "python", ["Tools/Docs/check_md_links.py", "--paths", .. batch]);
            }
            // A removed page can break links in unchanged documents.
            if (changed.Count(IsDoc) != docs.Length)
                yield return new(GateOptions.Docs, "python", ["Tools/Docs/check_md_links.py"]);
        }
        foreach (var e in options.Extensions)
            if (e.Enabled && (e.Prefixes is not { Length: > 0 } ||
                e.Prefixes.Any(prefix => changed.Any(p => GatePaths.Contains(prefix, p)))))
                yield return new(e.Id, e.FileName, e.Arguments, Required: e.Required);
    }

    // Stay below CreateProcess's command-line limit even when many paths contain spaces.
    internal static IEnumerable<string[]> Batches(IEnumerable<string> paths)
    {
        List<string> batch = [];
        int length = 0;
        foreach (var path in paths)
        {
            if (length + path.Length + 3 > 24000 && batch.Count != 0)
            {
                yield return batch.ToArray();
                batch.Clear();
                length = 0;
            }
            length += path.Length + 3;
            batch.Add(path);
        }
        if (batch.Count > 0) yield return batch.ToArray();
    }

    // Walk tracked project references in reverse. Unknown owners and shared build changes fan out safely.
    private static IEnumerable<GateCommand> DotNetCommands(string root, IEnumerable<string> changes, string[] projects)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var project in projects)
            if (project.StartsWith('-') || project.StartsWith('@'))
                throw new InvalidDataException($"Unsafe project argument: {project}");
        var paths = projects.ToDictionary(p => GatePaths.Inside(root, p), p => p, comparer);
        var byFolder = paths.Keys.ToLookup(p => Path.GetDirectoryName(p)!, comparer);
        var consumers = new Dictionary<string, List<string>>(comparer);
        var affected = new HashSet<string>(comparer);
        var all = false;
        foreach (var path in changes)
        {
            var absolute = Path.GetFullPath(path, root);
            if (path.EndsWith(".csproj", IgnoreCase) && paths.ContainsKey(absolute))
                affected.Add(absolute);
            else if (path.EndsWith(".cs", IgnoreCase))
            {
                var dir = Path.GetDirectoryName(absolute)!;
                while (!byFolder.Contains(dir) && !comparer.Equals(dir, root))
                    dir = Path.GetDirectoryName(dir)!;
                if (!byFolder.Contains(dir)) all = true;
                affected.UnionWith(byFolder[dir]);
            }
            else all = true;
        }

        foreach (var project in paths.Keys)
        {
            var xml = XDocument.Load(project);
            foreach (var element in xml.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                if ((string?)element.Attribute("Include") is not { } include) continue;
                if (include.Contains('$') || include.Contains('*')) { all = true; continue; }
                var target = Path.GetFullPath(include.Replace('\\', '/'), Path.GetDirectoryName(project)!);
                if (!target.StartsWith(root + Path.DirectorySeparatorChar, GatePaths.Comparison))
                    throw new InvalidDataException($"Project reference leaves checkout: {paths[project]}");
                if (!consumers.TryGetValue(target, out var list)) consumers[target] = list = [];
                list.Add(project);
            }
        }

        if (all)
        {
            yield return new(GateOptions.DotNet, "dotnet", ["build", "--no-restore", "PuddingAgentNetwork.slnx"]);
        }
        else
            foreach (var path in affected.Order(StringComparer.Ordinal))
                yield return new(GateOptions.DotNet, "dotnet", ["build", "--no-restore", paths[path]]);

        var queue = new Queue<string>(affected);
        while (queue.TryDequeue(out var dependency))
            if (consumers.TryGetValue(dependency, out var referencing))
                foreach (var project in referencing)
                    if (affected.Add(project)) queue.Enqueue(project);

        foreach (var project in paths.Keys.Order(StringComparer.Ordinal))
        {
            if (!(all || affected.Contains(project)) || !project.EndsWith("Tests.csproj", IgnoreCase)) continue;
            yield return new(GateOptions.DotNet, "dotnet",
                ["test", "--no-restore", paths[project], "--filter", "TestCategory!=Live", "-p:CollectCoverage=false"]);
        }
    }
}
