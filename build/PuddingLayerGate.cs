// Loaded by MSBuild's RoslynCodeTaskFactory, never linked into a product.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public sealed class PuddingLayerGate : Task
{
    [Required] public string ProjectName { get; set; }
    [Required] public string Layer { get; set; }
    [Required] public ITaskItem[] Manifest { get; set; }
    public ITaskItem[] Exemptions { get; set; } = Array.Empty<ITaskItem>();
    public ITaskItem[] Direct { get; set; } = Array.Empty<ITaskItem>();
    public ITaskItem[] Packages { get; set; } = Array.Empty<ITaskItem>();
    public ITaskItem[] Frameworks { get; set; } = Array.Empty<ITaskItem>();
    public bool WebSdk { get; set; }
    public string ProjectAssetsFile { get; set; } = "";
    public bool Closure { get; set; }
    public ITaskItem[] Sources { get; set; } = Array.Empty<ITaskItem>();
    public ITaskItem[] ArchivedFixtures { get; set; } = Array.Empty<ITaskItem>();
    public ITaskItem[] References { get; set; } = Array.Empty<ITaskItem>();

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly HashSet<string> handled = new HashSet<string>(Names);

    public override bool Execute()
    {
        foreach (var item in Exemptions)
            handled.Add(item.ItemSpec);

        var layers = new Dictionary<string, string>(Names);
        foreach (var item in Manifest)
        {
            var value = item.GetMetadata("PuddingLayer");
            if (layers.ContainsKey(item.ItemSpec) || value.Length != 2 || value[0] != 'L' || value[1] < '0' || value[1] > '6')
            {
                Reject("Project", item.ItemSpec, "层级重复或无效");
                return false;
            }
            layers.Add(item.ItemSpec, value);
        }
        var direct = new HashSet<string>(Direct.Select(r => r.GetMetadata("Filename")), Names);
        if (!Closure)
        {
            foreach (var name in direct)
                CheckProject(name, layers);
            if (WebSdk && Layer[1] < '5')
                Reject("Sdk", "Microsoft.NET.Sdk.Web");
            foreach (var framework in Frameworks)
                if (Forbidden(framework.ItemSpec))
                    Reject(framework.GetMetadata("IsImplicitlyDefined") == "true" ? "ImplicitFramework" : "Framework", framework.ItemSpec);
            foreach (var package in Packages)
                if (Forbidden(package.ItemSpec))
                    Reject("Package", package.ItemSpec);
        }
        else
        {
            // EF remains in the application's runtime graph. Block direct source use in
            // the composition root, including linked files, without banning that graph.
            if (Names.Equals(ProjectName, "PuddingHost"))
                CheckCompositionRoot();

            // WinUI 关闭传递编译引用，ReferencePath 看不到所有已还原的间接依赖。
            // NuGet 的库键是 "ID/version"，对照完整 ID，避免误报同前缀组件。
            if (IsDesktopLauncher && File.Exists(ProjectAssetsFile)
                && File.ReadAllText(ProjectAssetsFile).IndexOf("\"PuddingCore/", StringComparison.OrdinalIgnoreCase) >= 0)
                CheckProject("PuddingCore", layers);

            var archived = new HashSet<string>(ArchivedFixtures.Select(f => f.GetMetadata("Filename")), Names);
            foreach (var reference in References)
            {
                var assembly = reference.GetMetadata("Filename");
                var source = reference.GetMetadata("MSBuildSourceProjectFile");
                var name = source.Length == 0 ? assembly : Path.GetFileNameWithoutExtension(source);
                if (archived.Contains(assembly))
                    Reject("ArchivedFixture", assembly);
                if (layers.ContainsKey(name) && !direct.Contains(name))
                    CheckProject(name, layers);

                // A shared framework contributes hundreds of reference assemblies. Report it once.
                var framework = reference.GetMetadata("FrameworkReferenceName");
                if (Names.Equals(framework, "Microsoft.NETCore.App")) continue;
                if (Names.Equals(framework, "Microsoft.AspNetCore.App"))
                {
                    if (Forbidden(framework))
                        Reject("ResolvedFramework", framework);
                    continue;
                }
                var package = reference.GetMetadata("NuGetPackageId");
                if (Forbidden(package))
                    Reject("ResolvedPackage", package);
                else if (Forbidden(assembly))
                    Reject("Assembly", assembly);
            }
        }
        return !Log.HasLoggedErrors;
    }

    private void CheckCompositionRoot()
    {
        var forbidden = new Regex(
            @"\b(PlatformDbContext|IDbContextFactory|DbContext|DbSet|ControllerBase|ApiController(?:Attribute)?)\b" +
            @"|:\s*Controller\b|\bMicrosoft\s*\.\s*EntityFrameworkCore\b|\bclass\s+\w+Controller\b");
        foreach (var file in Sources)
        {
            var path = file.GetMetadata("FullPath");
            if (!File.Exists(path)) continue;
            // Ignore documentation and strings (e.g. a log category named after EF).
            var source = Regex.Replace(File.ReadAllText(path),
                @"//[^\r\n]*|/\*[\s\S]*?\*/|""(?:\\.|[^""\\\r\n])*""", " ");
            var match = forbidden.Match(source);
            if (match.Success)
                Reject("Source", file.ItemSpec, match.Value);
        }
    }

    private bool IsDesktopLauncher =>
        Names.Equals(ProjectName, "PuddingDesktop") || Names.Equals(ProjectName, "PuddingDesktop.WpfArchive");

    private void CheckProject(string name, Dictionary<string, string> layers)
    {
        string target;
        if (!layers.TryGetValue(name, out target))
        {
            Reject("Project", name, "未登记层级");
            return;
        }

        // L0 契约、L1 叶子可同层组合。L3 仅走契约/领域端口，L5 只直接调用契约或应用层。
        bool forbidden = target[1] > Layer[1] || (target == Layer && Layer[1] >= '2')
            || (Layer == "L3" && target == "L2")
            // Platform applications use execution contracts. Only the composition root selects the Runtime implementation.
            || (Layer == "L4" && Family(ProjectName, "PuddingPlatform") && Names.Equals(name, "PuddingRuntime"))
            || (!Closure && Layer == "L5" && target != "L0" && target != "L4")
            || (Names.Equals(ProjectName, "PuddingNode.Agent") && target[1] > '1')
            || (Names.Equals(ProjectName, "PuddingDesktop") && target[1] > '1')
            || (IsDesktopLauncher && Names.Equals(name, "PuddingCore"))
            || Names.Equals(ProjectName, "PuddingDesktop.Guardian");

        if (forbidden)
            Reject(Closure ? "TransitiveProject" : "Project", name, target);
    }

    private bool Forbidden(string name)
    {
        if (IsDesktopLauncher && (Family(name, "CliWrap") || Family(name, "Serilog") || Family(name, "Microsoft.ML.Tokenizers")))
            return true;
        if (!Closure && Names.Equals(ProjectName, "PuddingHost") && Family(name, "Microsoft.EntityFrameworkCore"))
            return true;
        bool pure = Layer == "L0" || Layer == "L1" || Layer == "L3";
        if (pure && (Family(name, "Microsoft.EntityFrameworkCore") || Family(name, "Microsoft.AspNetCore")
            || Family(name, "PuddingComputer.Windows")))
            return true;
        if (Layer == "L0" && (Family(name, "CliWrap") || Family(name, "Serilog") || Family(name, "Microsoft.Win32")))
            return true;
        if (Layer == "L2" && ProjectName.EndsWith(".Persistence", StringComparison.OrdinalIgnoreCase)
            && Family(name, "Microsoft.AspNetCore"))
            return true;
        if (Layer == "L4" && Family(name, "Microsoft.AspNetCore.Mvc"))
            return true;
        return Layer[1] <= '4' && !Names.Equals(ProjectName, "PuddingCodeIntelligence") && Family(name, "Microsoft.CodeAnalysis");
    }

    private static bool Family(string name, string prefix) =>
        Names.Equals(name, prefix) || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase);

    private void Reject(string kind, string name, string target = "")
    {
        var key = ProjectName + "|" + kind + "|" + name;
        if (!handled.Add(key)) return;
        var code = kind == "Project" ? "PUDDING002" : "PUDDING003";
        Log.LogError(null, code, null, BuildEngine.ProjectFileOfTaskNode, 0, 0, 0, 0,
            "{0} ({1}) 禁止引用 {2} {3} {4} [{5}]", ProjectName, Layer, kind, name, target, key);
    }
}
