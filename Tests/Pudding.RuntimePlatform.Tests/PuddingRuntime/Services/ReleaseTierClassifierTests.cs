using PuddingRuntime.Services.Deployment;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ReleaseTierClassifierTests
{
    [TestMethod]
    [DataRow("Docs/assets/logo.png")]
    [DataRow(@"Tests\Unit\Fixture.cs")]
    [DataRow("./tools/check.ps1")]
    [DataRow("Source/PuddingRuntime/code_map.MD")]
    [DataRow("README.md")]
    public void DocumentationTestsAndToolsNeedNoBuild(string path)
        => Assert.AreEqual(ReleaseTier.L0, ReleaseTierClassifier.Classify([path]));

    [TestMethod]
    public void EmptyChangeSetNeedsNoBuild()
        => Assert.AreEqual(ReleaseTier.L0, ReleaseTierClassifier.Classify([]));

    [TestMethod]
    public void AdminOnlyNeedsFrontendBuild()
        => Assert.AreEqual(ReleaseTier.L1, ReleaseTierClassifier.Classify(
            [@"Source\PuddingPlatformAdmin\src\app.tsx", "Source/PuddingPlatformAdmin/package.json"]));

    [TestMethod]
    [DataRow("Source/PuddingRuntime/Foo.cs")]
    [DataRow("Source/PuddingHost/PuddingHost.csproj")]
    [DataRow("Directory.Build.props")]
    [DataRow("Source/PuddingPlatformAdmin/Backend.cs")]
    [DataRow("Source/PuddingPlatformAdmin/Directory.Build.targets")]
    [DataRow("Source/PuddingPlatformAdminExtra/file.js")]
    [DataRow("Docs/../Source/PuddingHost/Foo.cs")]
    [DataRow("TestsOther/foo.cs")]
    [DataRow("unknown")]
    [DataRow("")]
    public void BackendAndUnknownPathsNeedCoreBuild(string path)
        => Assert.AreEqual(ReleaseTier.L2, ReleaseTierClassifier.Classify([path]));

    [TestMethod]
    public void MixedChangesTakeHighestTierRegardlessOfOrder()
    {
        const string docs = "Docs/spec.md", ui = "Source/PuddingPlatformAdmin/src/index.ts", core = "Source/PuddingCore/A.cs";
        Assert.AreEqual(ReleaseTier.L1, ReleaseTierClassifier.Classify([docs, ui, docs]));
        Assert.AreEqual(ReleaseTier.L2, ReleaseTierClassifier.Classify([docs, ui, core]));
        Assert.AreEqual(ReleaseTier.L2, ReleaseTierClassifier.Classify([core, ui, docs]));
    }
}
