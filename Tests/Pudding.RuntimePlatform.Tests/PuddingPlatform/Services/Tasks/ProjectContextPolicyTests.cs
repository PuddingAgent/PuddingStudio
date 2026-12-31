using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Pipelines;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests;

[TestClass]
public sealed class ProjectContextPolicyTests
{
    [TestMethod]
    public void Documents_RejectOutsidePathsAndDuplicateBindings()
    {
        foreach (var path in new[] { "../bad.md", "C:/docs/a.md", "//host/share/doc.md", "a\\b.md", ".git/a.md", "config.json", "dir./a.md" })
            Assert.IsFalse(ProjectContextPolicy.Valid(new(Sources: [new(path)])), path);
        Assert.IsFalse(ProjectContextPolicy.Valid(new(Sources: [new("A.md"), new("a.md", true)])));
        Assert.IsTrue(ProjectContextPolicy.Valid(new(Sources: [new("Docs/设计.md")])));
    }

    [TestMethod]
    public void Dispatch_KeepsAllLayersAndExcludesRetiredDrafts()
    {
        var retired = ProjectContextPolicy.Preview("old.md", "---\r\nstatus: archived\r\n---\r\nold secret", "1");
        Assert.AreEqual("archived", retired.State);
        var current = ProjectContextPolicy.Preview("new.md", "---\nstatus: active\n---\n# Current", "2");
        var result = ProjectContextPolicy.Assemble(new("项目A", "本阶段", "NET", "dotnet test", "禁推送"),
            [retired, current], "![图](img)", "复测", ["abc123"], ["PR#9"]);
        foreach (var expected in new[] { "项目A", "本阶段", "NET", "dotnet test", "禁推送", "Current", "new.md [2]", "![图](img)", "复测", "abc123", "PR#9" })
            StringAssert.Contains(result, expected);
        Assert.IsFalse(result.Contains("old"));
    }

    [TestMethod]
    public void Budget_ReservesSpaceForLaterSections()
    {
        var input = new string('x', 30000);
        var result = ProjectContextPolicy.Assemble(new(), [], input, "must-check", Enumerable.Repeat(input, 100), ["#42"]);
        Assert.IsTrue(result.Length < 12000);
        StringAssert.Contains(result, "must-check");
        StringAssert.Contains(result, "#42");
        Assert.AreEqual("a…", ProjectContextPolicy.Clip("a🌞x", 3));
    }

    [TestMethod]
    public void Handoff_PreservesArtifactsAndHonorsEditedReplacement()
    {
        var handoff = new TaskPipelineHandoffRecord { HandoffId = "h", FromNodeId = "a", RunId = "r",
            SummaryMarkdown = "obsolete", ChangedFiles = ["src.cs"], HeadCommitSha = "abc", DownstreamMessageMarkdown = "retest" };
        var text = ProjectContextPolicy.Handoff(handoff, "7 tests", "review");
        foreach (var item in new[] { "目标完成度", "obsolete", "关键产物", "src.cs", "abc", "验证实录", "7 tests", "风险与下一步", "retest" })
            StringAssert.Contains(text, item);
        var replaced = ProjectContextPolicy.Handoff(handoff with { DownstreamContextMode = "replace" }, "obsolete", "review");
        Assert.IsFalse(replaced.Contains("obsolete"));
        StringAssert.Contains(replaced, "retest");
    }
}
