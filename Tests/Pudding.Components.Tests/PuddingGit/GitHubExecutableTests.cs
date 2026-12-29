using PuddingGit;

namespace PuddingGitTests;

[TestClass, TestCategory("Component.PuddingGit")]
public sealed class GitHubExecutableTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pudding-gh-");
    private readonly Dictionary<string, string> _environment = new(StringComparer.OrdinalIgnoreCase);

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    private GitHubExecutable? Resolve() =>
        GitHubExecutable.ResolveWindows(key => _environment.GetValueOrDefault(key));

    private string Install(string directory)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, directory));
        var file = Path.Combine(folder.FullName, "gh.exe");
        File.WriteAllBytes(file, []);
        return file;
    }

    [TestMethod]
    public void FirstAbsolutePathEntryWinsOverOtherInstallations()
    {
        _environment["LOCALAPPDATA"] = _root.FullName;
        Install("Microsoft/WinGet/Links");
        var first = Install("CLI tools");
        var second = Install("other");
        _environment["PATH"] = $";.;\"{Path.GetDirectoryName(first)}\";{Path.GetDirectoryName(second)}";

        Assert.AreEqual(new GitHubExecutable(first, "path"), Resolve());
    }

    [TestMethod]
    public void StalePathFindsLatestWinGetBinaryAndPrefersLinksWhenPresent()
    {
        _environment["PATH"] = Path.Combine(_root.FullName, "obsolete");
        _environment["LOCALAPPDATA"] = _root.FullName;
        Install("Programs/GitHub CLI");
        Install("Microsoft/WinGet/Packages/unrelated/bin");
        var older = Install("Microsoft/WinGet/Packages/GitHub.cli_z/bin");
        var newer = Install("Microsoft/WinGet/Packages/GitHub.cli_a/bin");
        File.SetLastWriteTimeUtc(older, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newer, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.AreEqual(new GitHubExecutable(newer, "probe"), Resolve());
        var link = Install("Microsoft/WinGet/Links");
        Assert.AreEqual(new GitHubExecutable(link, "probe"), Resolve());
    }

    [TestMethod]
    [DataRow("LOCALAPPDATA", "Programs/GitHub CLI")]
    [DataRow("ProgramFiles", "GitHub CLI")]
    [DataRow("ProgramFiles(x86)", "GitHub CLI")]
    [DataRow("USERPROFILE", "scoop/shims")]
    [DataRow("SCOOP", "shims")]
    [DataRow("SCOOP_GLOBAL", "shims")]
    [DataRow("ProgramData", "scoop/shims")]
    [DataRow("ChocolateyInstall", "bin")]
    [DataRow("ProgramData", "chocolatey/bin")]
    public void MissingPathFallsBackToConventionalLocations(string variable, string directory)
    {
        _environment[variable] = _root.FullName;
        var file = Install(directory);
        Assert.AreEqual(new GitHubExecutable(file, "probe"), Resolve());
    }

    [TestMethod]
    public async Task MissingCliReturnsUnavailableWithoutTryingTheMachinesPath()
    {
        _environment["LOCALAPPDATA"] = _root.FullName;
        Install("Microsoft/WinGet/Packages/unrelated/bin");
        var reader = new GitHubReader(new GitHubCommandExecutor { ResolveExecutable = Resolve });

        GitHubAuthStatus status = await reader.AuthStatusAsync();

        Assert.IsFalse(status.Installed);
        Assert.IsFalse(status.Authenticated);
        Assert.AreEqual(GitHubErrorCodes.GhUnavailable, status.ErrorCode);
        Assert.IsNull(status.GhPath);
        Assert.IsNull(status.GhSource);
    }
}
