using PuddingCliRuntime;

namespace PuddingCliRuntimeTests;

[TestClass]
public sealed class StudioCliRegistryTests
{
    [TestMethod]
    public void OnlyTheWorkspaceAndActorGrantedByTheOperatorCanReuseAnInstallation()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                [{"workspaceId":"w","agentId":"original","actorId":"owner","driver":"dsh"},
                 {"workspaceId":"w","installationId":"ide","actorId":"second","driver":"antigravity"}]
                """);
            var catalog = new StudioCliRegistry(file);
            Assert.AreEqual("original", catalog.List("w", "owner").Single().Id);
            Assert.AreEqual("ide", catalog.List("w", "second").Single().Id);
            Assert.AreEqual(catalog.FindDirect("w", "owner", "original"), catalog.Require("w", "owner", "original"));
            Assert.IsNull(catalog.FindDirect("w", "second", "ide"));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => catalog.Require("w", "second", "original"));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => catalog.Require("other", "owner", "original"));
            File.Delete(file);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => catalog.Require("w", "owner", "original"));
        }
        finally { File.Delete(file); }
    }
}
