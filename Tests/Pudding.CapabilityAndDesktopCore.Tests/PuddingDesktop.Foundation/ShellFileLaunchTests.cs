namespace PuddingDesktop.FoundationTests;

using PuddingDesktop.Foundation;

[Trait("Component", "PuddingDesktop.Foundation")]
public sealed class ShellFileLaunchTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pudding shell,");

    public void Dispose() => _root.Delete(true);

    private string CreateFile(string name)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, "test");
        return path;
    }

    [Theory]
    [InlineData("报告 1.PDF")]
    [InlineData("some, data.txt")]
    [InlineData("photo.jpg")]
    public void PickedDocument_OpensWithoutArguments(string name)
    {
        var path = CreateFile(name);
        var start = ShellFileLaunch.OpenPickedFile(path);
        Assert.NotNull(start);
        Assert.True(start.UseShellExecute);
        Assert.Equal("open", start.Verb);
        Assert.Equal(path, start.FileName);
        Assert.Empty(start.Arguments);
    }

    [Theory]
    [InlineData("report.pdf.EXE")]
    [InlineData("file.bat")]
    [InlineData("file.ps1")]
    [InlineData("file.js")]
    [InlineData("file.LnK")]
    [InlineData("file.url")]
    [InlineData("file.cmd")]
    [InlineData("file.unknown")]
    public void PickedFile_RejectsActiveOrUnknownTypesEvenIfPresent(string name) =>
        Assert.Null(ShellFileLaunch.OpenPickedFile(CreateFile(name)));

    [Fact]
    public void PickedFile_RequiresCanonicalLocalExistingFile()
    {
        var path = CreateFile("notes.txt");
        foreach (var invalid in new[] { null, "notes.txt", Path.GetRelativePath(_root.Parent!.FullName, path),
            Path.Combine(_root.FullName, ".", "notes.txt"), path + ":data.txt", path + ".missing.txt",
            @"\\server\share\notes.txt", @"\\?\C:\notes.txt", path + "\".txt", path + "\n.txt" })
            Assert.Null(ShellFileLaunch.OpenPickedFile(invalid));
    }

    [Fact]
    public void SelectCraft_UsesOnlyLibraryImageAsQuotedArgument()
    {
        var store = new PanelCraftStore(_root.FullName);
        var craft = store.Save(CreateFile("image.png"), "image", 1, 1, null, null, null, DateTimeOffset.UtcNow);
        var start = ShellFileLaunch.SelectCraft(store, craft);
        Assert.NotNull(start);
        Assert.False(start.UseShellExecute);
        Assert.Equal("explorer.exe", Path.GetFileName(start.FileName));
        if (OperatingSystem.IsWindows()) Assert.True(Path.IsPathFullyQualified(start.FileName));
        Assert.Equal($"/select,\"{store.ResolveImagePath(craft)}\"", start.Arguments);
    }

    [Fact]
    public void SelectCraft_RejectsUntrustedMetadataAndMissingImage()
    {
        var store = new PanelCraftStore(_root.FullName);
        var source = CreateFile("image.png");
        var craft = store.Save(source, "image", 1, 1, null, null, null, DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(store.CraftsDirectory, "file.exe"), "test");
        foreach (var name in new[] { source, "../image.png", "file.exe", "bad\",other.png", "a\r.png",
            "image.png:other.png", "missing.png" })
            Assert.Null(ShellFileLaunch.SelectCraft(store, craft with { FileName = name }));
    }
}
