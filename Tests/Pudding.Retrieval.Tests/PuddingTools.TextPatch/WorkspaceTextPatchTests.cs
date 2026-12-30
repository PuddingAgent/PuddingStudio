using System.Xml.Linq;
using Pudding.TestCommon;

namespace PuddingTools.TextPatch.Tests;

[TestClass]
[TestCategory("Component.PuddingTools.TextPatch")]
public sealed class WorkspaceTextPatchTests
{
    private const string Patch = "--- a/test.txt\n+++ b/test.txt\n@@ -1 +1 @@\n-old\n+new\n";

    [TestMethod]
    public void LeavesHaveNoProjectOrPackageDependencies()
    {
        foreach (var component in new[] { "PuddingTools.TextPatch", "PuddingGrep" })
        {
            var dependencies = ProductionBoundaryVerifier.ReadComponentDependencies(
                component, typeof(WorkspaceTextPatchTests).Assembly);
            // Coverage instrumentation may reference the .NET Standard facade.
            var unexpected = dependencies
                .Where(n => n != "netstandard" && !n.StartsWith("System.", StringComparison.Ordinal)).ToArray();
            Assert.IsEmpty(unexpected, $"{component} references {string.Join(", ", unexpected)}");

            var project = XDocument.Load(Path.Combine(RepoLayout.Root, "Source", component, component + ".csproj"));
            var declared = project.Descendants().Where(e => e.Name.LocalName is
                "ProjectReference" or "PackageReference" or "FrameworkReference" or "Reference").ToArray();
            Assert.IsEmpty(declared, $"{component} must use only the base class library.");
        }
    }

    [TestMethod]
    [DataRow("\r\n")]
    [DataRow("\n")]
    public void SingleFileAndBatchUseSameLineEndings(string eol)
    {
        var edit = WorkspaceTextPatch.Prepare(Patch);
        Assert.AreEqual("test.txt", edit.Path);
        var original = "old" + eol;
        var expected = "new" + eol;
        Assert.AreEqual(expected, edit.Apply(original));
        Assert.AreEqual(expected, UnifiedDiffApplier.Apply(original, UnifiedDiffParser.Parse(Patch).Files.Single()).Content);
    }

    [TestMethod]
    public void CodexPatchUsesTheSameParser()
    {
        var edit = WorkspaceTextPatch.Prepare("*** Begin Patch\n*** Update File: item.txt\n@@\n-old\n+new\n*** End Patch");
        Assert.AreEqual("item.txt", edit.Path);
        Assert.AreEqual("new\n", edit.Apply("old\n"));
    }

    [TestMethod]
    public void RejectsInvalidMultipleAndAbsentTargets()
    {
        Assert.Throws<ArgumentException>(() => WorkspaceTextPatch.Prepare("bad"));
        var multiple = Patch + Patch.Replace("test.txt", "second.txt");
        Assert.HasCount(2, UnifiedDiffParser.Parse(multiple).Files);
        Assert.Throws<ArgumentException>(() => WorkspaceTextPatch.Prepare(multiple));
        var edit = WorkspaceTextPatch.Prepare(Patch);
        Assert.Throws<ArgumentException>(() => edit.Apply("other"));
        // A trailing empty hunk line is context in the existing parser.
        Assert.Throws<ArgumentException>(() => edit.Apply("old"));
    }

    [TestMethod]
    public void ReplacementPreservesCrLfAndSourceCoordinates()
    {
        const string original = "one\r\ntwo\r\nthree";
        var matches = TextReplacement.FindReplacementCandidates(original, "two\nthree", "new", false);
        var hit = matches.Single();
        Assert.AreEqual("two\r\nthree", original.Substring(hit.Index, hit.Length));
        Assert.AreEqual("one\r\nnew", TextReplacement.ApplyReplacements(original, [(hit.Index, hit.Length, "new")]));
    }
}
