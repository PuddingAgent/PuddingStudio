using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using PuddingCode.Configuration;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class WorkspaceFileSearchTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"pudding-search-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Clean()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private FileSearchPage? Find(string? project, string term = "note", CancellationToken ct = default)
    {
        var paths = PuddingDataPaths.FromRoot(Path.Combine(root, "data"));
        return DeliverablePreview.FindFiles(paths, new WorkspacePathValidator(paths), "sample", project, term, ct);
    }

    private void Write(string path)
    {
        var file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "sample");
    }

    [TestMethod]
    public void RequiresWorkspaceEvidenceAccess()
    {
        var controller = typeof(WorkspaceFileSearchController);
        Assert.IsNotNull(controller.GetCustomAttribute<AuthorizeAttribute>());
        Assert.IsNotNull(controller.GetCustomAttribute<WorkspaceEvidenceAccessAttribute>());
    }

    [TestMethod]
    public void OnlyReturnsPreviewableProjectPathsAndMetadata()
    {
        Write("project/docs/Note.md");
        Write("project/.git/note.txt");
        Write("project/node_modules/note.ts");
        Write("project/note.key");
        Write("neighbor/note.md");
        var project = Path.Combine(root, "project");
        var page = Find(project)!;
        Assert.IsFalse(page.Truncated);
        Assert.AreEqual("docs/Note.md", page.Items.Single().Path);
        Assert.AreEqual(File.GetLastWriteTimeUtc(Path.Combine(project, "docs/Note.md")), page.Items.Single().UpdatedAtUtc);
        Assert.IsEmpty(Find(project, "../neighbor")!.Items);
        Assert.IsEmpty(Find(project, "*.md")!.Items);
    }

    [TestMethod]
    public void RejectsUnavailableProjectsAndPrivateAgentDirectories()
    {
        Write("data/workspaces/sample/note.ts");
        Write("data/workspaces/sample/agents/secret/note.txt");
        Assert.IsNull(Find(Path.Combine(root, "missing")));
        Assert.IsNull(Find(Path.Combine(root, "data")));
        Assert.AreEqual("note.ts", Find(null)!.Items.Single().Path);
    }

    [TestMethod]
    public void CapsResultsAndHonorsCancellation()
    {
        for (var i = 0; i < 51; i++) Write($"project/note-{i}.md");
        var project = Path.Combine(root, "project");
        var page = Find(project)!;
        Assert.HasCount(50, page.Items);
        Assert.IsTrue(page.Truncated);
        Assert.Throws<OperationCanceledException>(() => Find(project, ct: new CancellationToken(true)));
    }
}
