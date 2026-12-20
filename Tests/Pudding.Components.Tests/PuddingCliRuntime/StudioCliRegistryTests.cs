using PuddingCliRuntime;

namespace PuddingCliRuntimeTests;

[TestClass]
[TestCategory("Component.PuddingCliRuntime")]
[TestCategory("Domain.Foundation")]
public sealed class StudioCliRegistryTests
{
    [TestMethod]
    public void MissingCodexPackageOnlyFollowsRegisteredUpdatesOfSamePublisherAndArchitecture()
    {
        var root = Path.Combine(Path.GetTempPath(), "WindowsApps");
        string PathFor(string version, string arch = "x64", string publisher = "2p2nqsd0c76g0") =>
            Path.Combine(root, $"OpenAI.Codex_{version}_{arch}__{publisher}", "app", "resources", "codex.exe");
        var old = PathFor("26.1209.2770.0");
        string[] invalid = [PathFor("26.1201.0.0"), old, PathFor("27.1.0.0", "arm64"),
            PathFor("27.1.0.0", publisher: "different"), Path.Combine(root, "codex.exe"),
            PathFor("27.1.0.0").Replace("WindowsApps", "Other")];
        Assert.IsNull(LocalCliDiscovery.NewerCodexPackage(old, root, invalid));
        Assert.IsNull(LocalCliDiscovery.NewerCodexPackage(Path.Combine(root, "codex.exe"), root, [old]));
        Assert.AreEqual(PathFor("26.1212.5555.0"), LocalCliDiscovery.NewerCodexPackage(old, root,
            [.. invalid, PathFor("26.1212.5555.0"), PathFor("26.1212.900.0")]));
    }

    [TestMethod]
    public void DiscoveryAndActivationAreIndependentOfPriorAgentRegistration()
    {
        var dir = Directory.CreateTempSubdirectory("studio-discovery-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, OperatingSystem.IsWindows() ? "dsh.exe" : "dsh"), "");
            var detected = LocalCliDiscovery.Scan([dir.FullName], includeKnownLocations: false);
            Assert.AreEqual(4, detected.Count);
            var dsh = detected.Single(t => t.Driver == "dsh");
            Assert.IsNotNull(dsh.Executable);
            Assert.IsFalse(detected.Single(t => t.Driver == "claude").Supported);
            var registry = new StudioCliRegistry(Path.Combine(dir.FullName, "studio-cli.json"));
            var grant = registry.Enable("w", "alice", dsh);
            Assert.IsNotNull(grant.Undo);
            Assert.AreEqual(grant.Installation.Id, registry.Enable("w", "alice", dsh).Installation.Id);
            Assert.IsEmpty(registry.List("w", "bob"));
            Assert.IsEmpty(registry.List("other", "alice"));
            grant.Undo();
            Assert.IsEmpty(registry.List("w", "alice"));
        }
        finally { dir.Delete(true); }
    }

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
