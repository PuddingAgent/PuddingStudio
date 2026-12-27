using System.Text.Json;
using Pudding.Components.Tests;
using PuddingWorkspace;
using PuddingWorkspace.Contracts;

namespace PuddingWorkspaceTests;

[TestClass]
[TestCategory("Component.PuddingWorkspace")]
public sealed class WorkspaceFileBrowserTests
{
    private sealed class Files : IWorkspaceFileSource
    {
        public string WorkspaceId => "ws";
        public string RootId => "root";
        public string Text { get; init; } = "一\r\n\r\n三\n四\r";
        public int Calls { get; private set; }

        public IEnumerable<WorkspaceChild> Enumerate(string directory, CancellationToken ct)
        {
            Calls++;
            Assert.AreEqual("src", directory);
            foreach (var name in new[] { "sub", ".secret.cs", "../bad.cs", "a.cs", "b.CS", "other.txt" })
            {
                var folder = name == "sub";
                yield return new(name, folder, folder ? null : 3, DateTimeOffset.UnixEpoch,
                    !folder, !folder, folder ? null : "v1");
            }
        }

        public Task<WorkspaceText> ReadTextAsync(string path, string? versionRef, CancellationToken ct)
        {
            Calls++;
            Assert.AreEqual("src/a.cs", path);
            return Task.FromResult(new WorkspaceText(Text, "v1"));
        }
    }

    [TestMethod]
    public void ProductionBoundary() =>
        ComponentAssemblySettings.VerifyComponent("PuddingWorkspace", "PuddingWorkspace.Contracts");

    [TestMethod]
    public void ResourceRef_WireNamesAndHeadingRoundTrip()
    {
        var reference = new ResourceRef("ws", null, "document", "guide.md", "rev",
            new(Heading: "目录"), "repo");
        var json = JsonSerializer.SerializeToElement(reference);
        Assert.AreEqual("ws", json.GetProperty("workspaceId").GetString());
        Assert.AreEqual(JsonValueKind.Null, json.GetProperty("rootId").ValueKind);
        Assert.AreEqual("repo", json.GetProperty("repoId").GetString());
        Assert.AreEqual("document", json.GetProperty("resourceType").GetString());
        Assert.AreEqual("guide.md", json.GetProperty("stableId").GetString());
        Assert.AreEqual("rev", json.GetProperty("versionRef").GetString());
        Assert.AreEqual("目录", json.GetProperty("anchor").GetProperty("heading").GetString());
        Assert.AreEqual(reference, json.Deserialize<ResourceRef>());
    }

    [TestMethod]
    public void Tree_FiltersBeforePagingAndSkipsUnsafeNames()
    {
        var source = new Files();
        var browser = new WorkspaceFileBrowser(source);
        var page = browser.Tree(null, "src", ".CS", 0, 1);
        Assert.AreEqual(1, page.NextOffset);
        var item = page.Items.Single();
        Assert.AreEqual("src/a.cs", item.Path);
        Assert.AreEqual(3L, item.Size);
        Assert.AreEqual(DateTimeOffset.UnixEpoch, item.Mtime);
        Assert.IsTrue(item.CanPreview && item.CanReadLines);
        Assert.AreEqual(new ResourceRef("ws", "root", "file", item.Path, "v1"), item.ResourceRef);
        var next = browser.Tree(page.RootId, page.Path, ".CS", page.NextOffset.GetValueOrDefault(), 1);
        Assert.AreEqual("b.CS", next.Items.Single().Name);
        Assert.IsNull(next.NextOffset);
        var folder = browser.Tree(null, "src", null, 0, 10).Items.First();
        Assert.IsTrue(folder.IsDirectory);
        Assert.IsNull(folder.ResourceRef);
        Assert.AreEqual(3, source.Calls);
    }

    [TestMethod]
    [DataRow("../outside.md")]
    [DataRow("src/../x.txt")]
    [DataRow("C:/folder/file.txt")]
    [DataRow(@"\\server\file.txt")]
    [DataRow("src/x.txt:stream")]
    [DataRow("src/.git/config")]
    [DataRow("src//x.txt")]
    [DataRow("/etc/passwd")]
    public async Task RejectsUnsafePathsBeforeSource(string path)
    {
        var source = new Files();
        var browser = new WorkspaceFileBrowser(source);
        Assert.AreEqual(WorkspaceErrorCodes.PathRejected, Assert.ThrowsExactly<WorkspaceException>(
            () => browser.Tree(null, path, null, 0, 10)).Code);
        Assert.AreEqual(WorkspaceErrorCodes.PathRejected, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => browser.LinesAsync(null, path, 1, 1, null))).Code);
        Assert.AreEqual(0, source.Calls);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(2, 1)]
    [DataRow(1, 501)]
    public async Task Lines_InvalidRangeNeverReads(int start, int end)
    {
        var source = new Files();
        Assert.AreEqual(WorkspaceErrorCodes.RequestInvalid, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => new WorkspaceFileBrowser(source).LinesAsync(null, "src/a.cs", start, end, null))).Code);
        Assert.AreEqual(0, source.Calls);
    }

    [TestMethod]
    public async Task Lines_ClampsEndPreservesBlankLinesAndAnchorsActualRange()
    {
        var browser = new WorkspaceFileBrowser(new Files());
        var result = await browser.LinesAsync("root", "src/a.cs", 2, 501, "v1");
        Assert.AreEqual("\n三\n四", result.Content);
        Assert.AreEqual(4, result.TotalLines);
        Assert.AreEqual(4, result.EndLine);
        Assert.AreEqual(new ResourceRef("ws", "root", "file", "src/a.cs", "v1", new(2, 4)), result.ResourceRef);
        Assert.AreEqual("一", (await browser.LinesAsync(null, result.Path, 1, 1, null)).Content);
    }

    [TestMethod]
    [DataRow("", 1)]
    [DataRow("a\n", 2)]
    [DataRow("a\rb", 3)]
    public async Task Lines_NoPhantomLineAfterEof(string text, int start)
    {
        var browser = new WorkspaceFileBrowser(new Files { Text = text });
        Assert.AreEqual(WorkspaceErrorCodes.RangeNotSatisfiable, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => browser.LinesAsync(null, "src/a.cs", start, start, null))).Code);
    }

    [TestMethod]
    public async Task RejectsWrongRootStaleVersionAndBadPaging()
    {
        var source = new Files();
        var browser = new WorkspaceFileBrowser(source);
        Assert.AreEqual(WorkspaceErrorCodes.VersionConflict, Assert.ThrowsExactly<WorkspaceException>(
            () => browser.Tree("other", "src", null, 0, 1)).Code);
        Assert.AreEqual(WorkspaceErrorCodes.RequestInvalid, Assert.ThrowsExactly<WorkspaceException>(
            () => browser.Tree(null, "src", null, -1, 1)).Code);
        Assert.AreEqual(WorkspaceErrorCodes.RequestInvalid, Assert.ThrowsExactly<WorkspaceException>(
            () => browser.Tree(null, "src", null, 0, 201)).Code);
        Assert.AreEqual(0, source.Calls);
        Assert.AreEqual(WorkspaceErrorCodes.VersionConflict, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => browser.LinesAsync("root", "src/a.cs", 1, 2, "old"))).Code);
        Assert.AreEqual(1, source.Calls);
    }
}
