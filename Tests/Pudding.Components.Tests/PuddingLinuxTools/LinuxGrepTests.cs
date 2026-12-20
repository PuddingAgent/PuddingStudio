using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingLinuxTools;

namespace PuddingLinuxToolsTests;

[TestClass]
[TestCategory("Component.PuddingLinuxTools")]
[TestCategory("Domain.Extensions")]
public sealed class LinuxGrepTests
{
    private readonly ILiteralFileFilter _grep = new LinuxGrep();

    [TestMethod]
    public async Task OnlyAdmittedFilesWithExactLiteralAndNulDelimitedPaths()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var a = Path.Combine(root.FullName, "-a\n中文: a");
            var b = Path.Combine(root.FullName, "B");
            File.WriteAllText(a, "-Needle.* $(echo) 中文");
            File.WriteAllText(b, "-needle.* $(echo)");
            File.WriteAllText(Path.Combine(root.FullName, "ignored"), "-Needle.* $(echo)");
            var one = await _grep.FindCandidatesAsync([a, b], "-Needle.* $(echo)", true, default);
            Assert.IsTrue(one?.SetEquals([a]) == true);
            Assert.IsTrue((await _grep.FindCandidatesAsync([a, b], "-needle", false, default))?.SetEquals([a, b]) == true);
            Assert.IsTrue((await _grep.FindCandidatesAsync([a, b], "中文", true, default))?.SetEquals([a]) == true);
            Assert.AreEqual(0, (await _grep.FindCandidatesAsync([a, b], "absent", true, default))?.Count);
            Assert.IsNull(await _grep.FindCandidatesAsync([a, b + ".missing"], "Needle", true, default));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public async Task UnsupportedInputsFallBack()
    {
        Assert.IsNull(await _grep.FindCandidatesAsync(["relative"], "x", true, default));
        Assert.IsNull(await _grep.FindCandidatesAsync(["/tmp/f"], "x\ny", true, default));
        Assert.IsNull(await _grep.FindCandidatesAsync(["/tmp/f"], "Ö", false, default));
        Assert.IsNull(await _grep.FindCandidatesAsync([], "x", true, default));
    }

    [TestMethod]
    public async Task CancellationIsNotAnEmptyResult() =>
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _grep.FindCandidatesAsync(["/tmp/f"], "x", true, new CancellationToken(true)));

    [TestMethod]
    public void NoProductDependency() => Assert.IsFalse(typeof(LinuxGrep).Assembly.GetReferencedAssemblies()
        .Any(a => a.Name!.StartsWith("Pudding", StringComparison.Ordinal)));
}
