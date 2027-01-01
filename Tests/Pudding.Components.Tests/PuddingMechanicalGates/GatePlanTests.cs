using Pudding.Components.Tests;
using PuddingMechanicalGates;

namespace PuddingMechanicalGatesTests;

[TestClass]
[TestCategory("Component.PuddingMechanicalGates")]
public sealed class GatePlanTests
{
    [TestMethod]
    public void BclOnly() => ComponentAssemblySettings.VerifyComponent("PuddingMechanicalGates");

    [TestMethod]
    public void RedactsSensitiveValuesWithoutMatchingTaskNames()
    {
        var token = "sk-" + new string('x', 32);
        var task = "task-" + new string('x', 32);
        Assert.AreEqual(task + " [REDACTED]", GitHygiene.Redact(task + " " + token));
    }

    [TestMethod]
    public void BatchPathsDoNotSplitArgumentsOrDropTrailingFiles()
    {
        string[] files = Enumerable.Range(0, 400).Select(i => $"Docs/{new string('a', 70)} {i}.md").ToArray();
        var batches = GatePlan.Batches(files).ToArray();
        Assert.HasCount(2, batches);
        CollectionAssert.AreEqual(files, batches.SelectMany(b => b).ToArray());
    }

    [TestMethod]
    [DataRow("Source/PuddingPlatformAdmin/src/page.tsx", 5)]
    [DataRow("Source/PuddingPlatformAdmin/package.json", 5)]
    [DataRow("Source/PuddingPlatformAdminOther/src/page.tsx", 0)]
    [DataRow("Docs/README.md", 2)]
    [DataRow("Docs/12_features/设计 方案.md", 2)]
    [DataRow("Docs/logo.png", 0)]
    [DataRow("README.md", 0)]
    [DataRow("Tools/dev.py", 0)]
    public void SelectsByRepositoryPath(string path, int count) =>
        Assert.HasCount(count, GatePlan.Select("", [path], [path], [], new()).ToArray());

    [TestMethod]
    public void FrontendOrderAndDocsAreScoped()
    {
        string[] files = [GatePlan.Web + "/src/page.tsx", "Docs/a b.md", "Docs/c.md", "code_map.md"];
        var commands = GatePlan.Select("", files, files, [], new()).ToArray();
        CollectionAssert.AreEqual(new[] { "pnpm run check:layers", "pnpm run tsc", "pnpm run biome:lint",
            "pnpm run lint:ui-copy", "pnpm run build" }, commands.Take(5).Select(c => c.ToString()).ToArray());
        Assert.IsTrue(commands.Take(5).All(c => c.Directory == GatePlan.Web && c.Suite == GateOptions.Frontend));
        Assert.AreEqual("python Tools/Docs/front_matter.py --check --paths \"Docs/a b.md\" Docs/c.md", commands[5].ToString());
        Assert.AreEqual("python Tools/Docs/check_md_links.py --paths \"Docs/a b.md\" Docs/c.md", commands[6].ToString());
        var deleted = GatePlan.Select("", ["Docs/gone.md"], [], [], new()).Single();
        Assert.AreEqual("python Tools/Docs/check_md_links.py", deleted.ToString());
    }

    [TestMethod]
    [DataRow("Source/Leaf/Nested/File.cs", "Source/Leaf/Leaf.csproj")]
    [DataRow("Source/Leaf/Leaf.csproj", "Source/Leaf/Leaf.csproj")]
    [DataRow("Tests/A.Tests/A.cs", "Tests/A.Tests/A.Tests.csproj")]
    [DataRow("Directory.Build.targets", "PuddingAgentNetwork.slnx")]
    [DataRow("Source/Directory.Build.props", "PuddingAgentNetwork.slnx")]
    [DataRow("Gone/Removed.csproj", "PuddingAgentNetwork.slnx")]
    public void BuildsOwnersAndRunsTransitiveTests(string changed, string build)
    {
        var checks = PlanForChange(changed, new()
        {
            ["Source/Leaf/Leaf.csproj"] = "",
            ["Source/Mid/Mid.csproj"] = @"<ProjectReference Include=""..\Leaf\Leaf.csproj""/>",
            ["Tests/A.Tests/A.Tests.csproj"] = "<ProjectReference Include=\"../../Source/Mid/Mid.csproj\"/>",
            ["Tests/B.Tests/B.Tests.csproj"] = ""
        });
        Assert.AreEqual("dotnet build --no-restore " + build, checks[0].ToString());
        Assert.StartsWith("dotnet test --no-restore Tests/A.Tests/A.Tests.csproj", checks[1].ToString());
        Assert.HasCount(build.EndsWith(".slnx", StringComparison.Ordinal) ? 3 : 2, checks);
        Assert.IsTrue(checks.All(c => c.Suite == GateOptions.DotNet && c.Required));
    }

    [TestMethod]
    [DataRow("Source/PuddingDesktop.WpfArchive/Bootstrap/PuddingBuildOutputSync.cs",
        "../../Source/PuddingDesktop.WpfArchive/Bootstrap/PuddingBuildOutputSync.cs", "Pudding.Core.Tests")]
    [DataRow("Source/PuddingDesktop.WpfArchive/Browser/BrowserBridgeCommandAdapter.cs",
        @"..\..\Source\PuddingDesktop.WpfArchive\Browser\BrowserBridgeCommandAdapter.cs", "PuddingHost.Tests")]
    [DataRow("Tests/PuddingNode.Control.Tests/LoopbackCertificates.cs",
        "../PuddingNode.Control.Tests/LoopbackCertificates.cs", "PuddingNode.IntegrationTests")]
    public void RunsTestsCompilingLinkedSources(string changed, string include, string consumer)
    {
        var owner = string.Join('/', changed.Split('/').Take(2));
        var test = $"Tests/{consumer}/{consumer}.csproj";
        var checks = PlanForChange(changed, new()
        {
            [$"{owner}/{Path.GetFileName(owner)}.csproj"] = "",
            [test] = $"<Compile Include=\"{include}\" Link=\"{Path.GetFileName(changed)}\"/>",
            ["Tests/Other.Tests/Other.Tests.csproj"] = ""
        });
        Assert.IsTrue(checks.Any(c => c.Args[0] == "test" && c.Args[2] == test));
        Assert.IsFalse(checks.Any(c => c.Args[2].Contains("Other.Tests", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("../Shared/Other.cs;../Shared/*.cs", true, false)]
    [DataRow("../Shared/Other.cs;../Shared/Changed.cs", true, false)]
    [DataRow("../Shared/Other.cs", false, false)]
    [DataRow("$(SharedPath)/Changed.cs", true, true)]
    [DataRow("../Shared/**/*.cs", true, true)]
    public void LinkedOwnersPropagateToTestsAndUnresolvedIncludesExpandCoverage(string include, bool runA, bool all)
    {
        var checks = PlanForChange("Source/Shared/Changed.cs", new()
        {
            ["Source/Shared/Shared.csproj"] = "",
            ["Source/Mid/Mid.csproj"] = $"<Compile Include=\"{include}\"/>",
            ["Tests/A.Tests/A.Tests.csproj"] = "<ProjectReference Include=\"../../Source/Mid/Mid.csproj\"/>",
            ["Tests/Other.Tests/Other.Tests.csproj"] = ""
        });
        Assert.AreEqual(all, checks[0].Args[2] == "PuddingAgentNetwork.slnx");
        var tests = checks.Where(c => c.Args[0] == "test").Select(c => c.Args[2]).ToArray();
        Assert.AreEqual(runA, tests.Contains("Tests/A.Tests/A.Tests.csproj"));
        Assert.AreEqual(all, tests.Contains("Tests/Other.Tests/Other.Tests.csproj"));
    }

    private static GateCommand[] PlanForChange(string changed, Dictionary<string, string> projects)
    {
        var root = Directory.CreateTempSubdirectory("gate-includes-");
        try
        {
            foreach (var (path, items) in projects)
            {
                var file = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, $"<Project><ItemGroup>{items}</ItemGroup></Project>");
            }
            return GatePlan.Select(root.FullName, [changed], [changed], projects.Keys.ToArray(), new()).ToArray();
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void WorkspaceOverridesDisableAndExtendIndependentSuites()
    {
        var options = new GateOptions
        {
            DisabledSuites = [GateOptions.DotNet, GateOptions.Frontend, GateOptions.Docs],
            Extensions = [new("lint", "node", ["policy.js"], ["Source"], false),
                new("other", "python", ["tool.py"], ["Other"]), new("off", "dotnet", ["test"], Enabled: false)]
        };
        string[] changed = ["Source/Leaf/File.cs", GatePlan.Web + "/a.ts", "Docs/a.md"];
        var custom = GatePlan.Select("", changed, changed, [], options).Single();
        Assert.AreEqual("lint", custom.Suite);
        Assert.IsFalse(custom.Required);
        Assert.AreEqual("node policy.js", custom.ToString());
    }
}
