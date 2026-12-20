using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingSecretReferences;

namespace PuddingSecretReferencesTests;

[TestClass]
[TestCategory("Component.PuddingSecretReferences")]
[TestCategory("Domain.Foundation")]
[DoNotParallelize]
public sealed class SecretProtectionTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private string KeyPath => Path.Combine(_root, "pudding.key");
    private ISecretProtector Create(string purpose = SecretProtection.BootstrapPurpose) =>
        new LinuxSecretProtector(KeyPath, purpose);

    [TestInitialize]
    public void Setup()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(KeyPath, RandomNumberGenerator.GetBytes(32));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    [TestMethod]
    public void ReopensAcrossInstancesAndSeparatesPurposes()
    {
        var plain = RandomNumberGenerator.GetBytes(48);
        var envelope = Create().Protect(plain);
        CollectionAssert.AreEqual(plain, Create().Unprotect(envelope));
        Assert.IsFalse(envelope.SequenceEqual(Create().Protect(plain)));
        Assert.IsFalse(envelope.AsSpan().IndexOf(plain) >= 0);
        Assert.Throws<CryptographicException>(() => Create(SecretProtection.VaultPurpose).Unprotect(envelope));
    }

    [TestMethod]
    public void RejectsTamperingTruncationAndKeyReplacement()
    {
        var envelope = Create().Protect("payload"u8);
        foreach (var index in new[] { 0, 1, 13, envelope.Length - 1 })
        {
            var changed = envelope.ToArray();
            changed[index] ^= 1;
            Assert.Throws<CryptographicException>(() => Create().Unprotect(changed));
        }
        Assert.Throws<CryptographicException>(() => Create().Unprotect(envelope.AsSpan(0, 8)));
        File.WriteAllBytes(KeyPath, RandomNumberGenerator.GetBytes(32));
        Assert.Throws<CryptographicException>(() => Create().Unprotect(envelope));
    }

    [TestMethod]
    public void RejectsMissingOrMalformedCredentialsWithoutRegeneration()
    {
        File.WriteAllBytes(KeyPath, new byte[31]);
        Assert.Throws<CryptographicException>(() => Create().Protect("x"u8));
        Assert.AreEqual(31L, new FileInfo(KeyPath).Length);
        File.Delete(KeyPath);
        Assert.ThrowsExactly<FileNotFoundException>(() => Create().Protect("x"u8));
        Assert.IsFalse(File.Exists(KeyPath));
    }

    [TestMethod]
    public void LinuxRejectsGroupReadableKey()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => Create().Protect("x"u8));
    }

    [TestMethod]
    public void WindowsReadsTheOriginalBootstrapFormat()
    {
        if (!OperatingSystem.IsWindows()) return;
        var before = ProtectedData.Protect("test"u8.ToArray(), "PuddingAgent.BootstrapCredentials.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        CollectionAssert.AreEqual("test"u8.ToArray(), SecretProtection.Create(SecretProtection.BootstrapPurpose).Unprotect(before));
    }
}
