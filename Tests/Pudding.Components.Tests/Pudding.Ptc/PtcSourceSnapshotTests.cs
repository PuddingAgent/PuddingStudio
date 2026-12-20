using Microsoft.VisualStudio.TestTools.UnitTesting;
using Pudding.Ptc;
using System.Runtime.InteropServices;

namespace Pudding.PtcTests;

[TestClass]
[TestCategory("Component.Pudding.Ptc")]
[TestCategory("Domain.Extensions")]
[DoNotParallelize]
public sealed class PtcSourceSnapshotTests
{
    [TestMethod, DataRow("src/模块", true), DataRow("src/bin", false), DataRow("config", false),
     DataRow("../src", false), DataRow("src/credentials", false), DataRow("src//lib", false), DataRow(".", true)]
    public void SourceDirectorySelectionUsesCaptureRules(string path, bool allowed) =>
        Assert.AreEqual(allowed, PtcSourceSnapshot.IsAllowedSourceDirectory(path));

    private string _root = null!;
    [TestInitialize]
    public void Setup()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive();
        _root = Directory.CreateTempSubdirectory("ptc-sources-").FullName;
        Add("Source/Lib/Type.cs", "class Sample {}");
    }

    private string Add(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private Task<PtcSourceSnapshot> Read(string[]? dirs = null, CancellationToken ct = default) =>
        PtcSourceSnapshot.CaptureAsync(_root, dirs ?? ["Source"], p => !p.StartsWith("Source/Denied", StringComparison.Ordinal),
            (s, _) => Task.FromResult(!s.Contains("masked-value", StringComparison.Ordinal)), ct);

    [TestMethod]
    public async Task SnapshotOnlyContainsApprovedUtf8SourceAndKeepsOrdinalOrder()
    {
        Add("Source/UI/页面.tsx", "export const view = 1;");
        foreach (var path in new[] { "Other/A.cs", "Source/.git/x.cs", "Source/bin/x.cs", "Source/pkg/obj/x.cs",
            "Source/config/x.cs", "Source/Denied/File.cs", "Source/.env", "Source/test.db", "Source/Secrets.cs",
            "Source/node_modules/foo.js", "Source/keys/id.py", "Source/credentials.ts" })
            Add(path, "hidden");
        Add("Source/Value.cs", "masked-value");
        Add("Source/Token.cs", "const string apiKey = \"not-for-model\";");
        Add("Source/Other.cs", "{{vault:anything}}");
        Add("Source/Embedded.cs", "a\0b");
        Add("Source/Long.cs", new string('a', 512 * 1024 + 1));
        File.WriteAllBytes(Add("Source/Bad.cs", ""), [255, 254, 1]);
        var view = await Read();
        CollectionAssert.AreEqual(new[] { "Source/Lib/Type.cs", "Source/UI/页面.tsx" }, view.Paths.ToArray());
        Assert.IsTrue(view.Contains(".", true));
        Assert.IsTrue(view.Contains("Source/Lib", true));
        Assert.IsFalse(view.Contains("Source/Denied", true));
        Assert.IsFalse(view.Contains("source/lib/type.cs", false));
        Assert.ThrowsExactly<KeyNotFoundException>(() => view.ReadText("../Other/A.cs"));
    }

    [TestMethod]
    public async Task EachTurnSeesFreshFilesWithoutHoldingUserWrites()
    {
        var old = await Read(["Source/Lib"]);
        Add("Source/Lib/Type.cs", "class Changed {}");
        Add("Source/Lib/New.cs", "class New {}");
        Assert.AreEqual("class Sample {}", old.ReadText("Source/Lib/Type.cs"));
        Assert.HasCount(1, old.Paths);
        var next = await Read();
        Assert.HasCount(2, next.Paths);
        Assert.AreEqual("class Changed {}", next.ReadText("Source/Lib/Type.cs"));
    }

    [TestMethod]
    [DataRow("../Source")]
    [DataRow("Source/..")]
    [DataRow("Source\\Lib")]
    [DataRow("Source/Lib:alt")]
    [DataRow("Source/.git")]
    [DataRow("Source/CON")]
    [DataRow("Source//Lib")]
    [DataRow("C:/Other")]
    public async Task RejectsUnsafeSelections(string path) =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Read([path]));

    [TestMethod]
    public async Task RefusesOverlapsDenialsAndCancellation()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(["Source", "Source/Lib"]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Read(["Source/Denied"]));
        await Assert.ThrowsAsync<OperationCanceledException>(() => Read(ct: new(true)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read([]));
    }

    [TestMethod]
    public async Task HardLinkAndSharingConflictNeverGiveAPartialView()
    {
        var other = Add("Other/X.cs", "outside");
        var alias = Path.Combine(_root, "Source", "Alias.cs");
        Assert.IsTrue(CreateHardLinkW(alias, other, 0));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read());
        File.Delete(alias);
        using var writer = File.Open(Path.Combine(_root, "Source/Lib/Type.cs"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read());
    }

    [TestMethod]
    public async Task WholeWorkspaceSelectionIncludesDocumentationAndRejectsRootOverlap()
    {
        Add("Docs/Guide.md", "# Guide\n说明");
        var view = await Read(["."]);
        Assert.IsTrue(view.Contains("Docs/Guide.md", false));
        Assert.IsTrue(view.Contains("Source/Lib/Type.cs", false));
        Assert.IsTrue(view.Contains("Docs", true));
        Assert.IsFalse(view.Paths.Any(p => p.StartsWith("Source/bin", StringComparison.Ordinal)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read([".", "Source"]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(["Source", "."]));
    }

    [TestMethod]
    public async Task RejectsExcessiveTrees()
    {
        for (var i = 0; i < 193; i++) Add($"Source/T{i}.cs", new string('a', 512 * 1024));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string link, string existing, nint attributes);

    [TestCleanup]
    public void Cleanup()
    {
        if (_root is not null) Directory.Delete(_root, true);
    }
}
