using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.EntityFrameworkCore;
using PuddingConfigTransfer;
using PuddingSecretReferences;


namespace PuddingConfigTransferTests;

[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingConfigTransfer")]
public sealed class ConfigTransferTests
{
    private string _root = null!;
    private const string Agent = "default.agent";
    private const string Ref = "{{vault:source.one}}";

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory().FullName;
        Write("config/system.json", """{"runtime":{"enableFakeLlm":true},"http":{"port":9234}}""");
        Write("config/llm.providers.json", """
            // configuration
            {"providers":[{"providerId":"llm","baseUrl":"https://example.org/v1","apiKey":"{{vault:source.one}}","models":[{"modelId":"m","isEmbedding":true}]}],}
            """);
        Write("config/voice/providers.json", """{"providers":[]}""");
        Write("agents/default.agent/manifest.json",
            """{"displayName":"private","mainSessionId":"original","preferredProviderId":"llm","preferredModelId":"m","maxRounds":8,"systemPrompt":"private"}""");
        Write("agents/default.agent/config/llm.json", """{"conscious":{"modelId":"m","providerId":"llm"}}""");
    }

    [TestCleanup]
    public void Clean() => Directory.Delete(_root, true);

    private void Write(string path, string text)
    {
        var f = Path.Join(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, text);
    }

    [TestMethod]
    public async Task ExportOmitsSecretsIdentityAndInstructionsByDefault()
    {
        var p = await new TransferConfigFiles(_root, Agent).ExportAsync(false);
        Assert.IsEmpty(p.Secrets);
        Assert.DoesNotContain(Ref, p.Llm.ToJsonString());
        foreach (var field in new[] { "displayName", "mainSessionId", "systemPrompt" })
            Assert.IsFalse(p.Agent.ContainsKey(field));
    }

    [TestMethod]
    public async Task EncryptedTransportRejectsTamperingAndWrongPassword()
    {
        var p = await new TransferConfigFiles(_root, Agent).ExportAsync(false);
        var secret = Guid.NewGuid().ToString("N");
        p.Secrets.Add("transfer.llm.llm", secret);
        var pass = Guid.NewGuid().ToString("N");
        var data = TransferEnvelope.Seal(p, pass);
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(data));
        Assert.AreEqual(secret, TransferEnvelope.Open(data, pass).Secrets.Values.Single());
        Assert.Throws<AuthenticationTagMismatchException>(() => TransferEnvelope.Open(data, pass + "x"));
        data[^1] ^= 1;
        Assert.Throws<AuthenticationTagMismatchException>(() => TransferEnvelope.Open(data, pass));
    }

    [TestMethod]
    public async Task PlanDoesNotWriteAndApplyPreservesDestinationIdentity()
    {
        var files = new TransferConfigFiles(_root, Agent);
        var p = await files.ExportAsync(false);
        TransferConfigFiles.SetEmbedding(p, "llm/m", 1024);
        Write("agents/default.agent/manifest.json", """{"mainSessionId":"target","maxRounds":4}""");
        var changes = files.Plan(p);
        Assert.AreEqual(4, (await files.ExportAsync(false)).Agent["maxRounds"]!.GetValue<int>());
        await files.ApplyAsync(p, changes);
        await files.VerifyAsync(p, changes);
        var manifest = changes["agents/default.agent/manifest.json"];
        Assert.AreEqual("target", manifest["mainSessionId"]!.ToString());
        Assert.AreEqual("llm", manifest["embeddingProviderId"]!.ToString());
        Assert.AreEqual(8, manifest["maxRounds"]!.GetValue<int>());
        Assert.AreEqual(9234, changes["config/system.json"]["http"]!["port"]!.GetValue<int>());
        Assert.AreEqual(Ref, changes["config/llm.providers.json"]["providers"]![0]!["apiKey"]!.ToString());
    }

    [TestMethod]
    public async Task RejectsTraversalAndInvalidVectorRoute()
    {
        Assert.Throws<InvalidDataException>(() => new TransferConfigFiles(_root, "../a"));
        var p = await new TransferConfigFiles(_root, Agent).ExportAsync(false);
        Assert.Throws<InvalidDataException>(() => TransferConfigFiles.SetEmbedding(p, "invalid/x", 1024));
    }

    [TestMethod]
    public async Task VoiceReplacementIsExplicitAndCannotWipeTheLastProvider()
    {
        var files = new TransferConfigFiles(_root, Agent);
        var p = await files.ExportAsync(false);
        const string path = "config/voice/providers.json";
        Write(path, """{"providers":[{"providerId":"unused","isEnabled":false,"apiKey":"${UNSET}"}]}""");
        Assert.Throws<InvalidDataException>(() => files.Plan(p, replaceVoice: true));
        p.Voice["providers"]!.AsArray().Add(new JsonObject
            { ["providerId"] = "speech", ["endpoint"] = "https://example.org" });
        Assert.AreEqual(2, files.Plan(p)[path]["providers"]!.AsArray().Count);
        Assert.AreEqual(1, files.Plan(p, replaceVoice: true)[path]["providers"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task KeySharingRequiresExplicitSameOriginAndSkipsUnusedKey()
    {
        var files = new TransferConfigFiles(_root, Agent);
        var p = await files.ExportAsync(false);
        p.Secrets.Add("transfer.llm.llm", "source");
        p.Secrets.Add("transfer.llm.vector", "old");
        var vector = new JsonObject { ["providerId"] = "vector", ["baseUrl"] = "https://other.example/api" };
        p.Llm["providers"]!.AsArray().Add(vector);
        Assert.Throws<InvalidDataException>(() => files.Plan(p, null, "vector", "llm"));
        vector["baseUrl"] = "https://example.org/api";
        var changes = files.Plan(p, null, "vector", "llm");
        Assert.AreEqual(1, p.Secrets.Count);
        Assert.AreEqual("{{vault:transfer.llm.llm}}",
            changes["config/llm.providers.json"]["providers"]![1]!["apiKey"]!.ToString());
        Assert.Throws<InvalidDataException>(() => files.Plan(p, "llm"));
    }

    [TestMethod]
    public async Task DestinationVaultEncryptsRollsBackAndAllowsReplay()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Join(_root, "databases"));
        Write("databases/pudding_platform.db", "");
        Directory.CreateDirectory(Path.Join(_root, "secrets"));
        var protector = SecretProtection.Create(SecretProtection.VaultPurpose);
        File.WriteAllBytes(Path.Join(_root, "secrets", "keyvault.master"), protector.Protect(RandomNumberGenerator.GetBytes(32)));
        var vault = new InstanceVault(_root, true);
        await using var db = vault.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE KeyVaults (Id INTEGER PRIMARY KEY, KeyVaultId TEXT, Name TEXT UNIQUE, Description TEXT, EncryptedValue TEXT, Category TEXT, Tags TEXT, CreatedAt TEXT, UpdatedAt TEXT)
            """);
        var key = Guid.NewGuid().ToString("N");
        var secrets = new Dictionary<string,string> { ["source.one"] = key };
        await Assert.ThrowsAsync<IOException>(() => vault.SaveAsync(secrets, () => throw new IOException()));
        Assert.AreEqual(0, await db.KeyVaults.CountAsync());
        await vault.SaveAsync(secrets, () => { });
        await vault.SaveAsync(secrets, () => { });
        Assert.AreEqual(key, await vault.ReadAsync("source.one"));
        Assert.AreNotEqual(key, (await db.KeyVaults.SingleAsync()).EncryptedValue);
        var p = await new TransferConfigFiles(_root, Agent).ExportAsync(true);
        Assert.AreEqual(key, p.Secrets["transfer.llm.llm"]);
        secrets["source.one"] += "conflict";
        await Assert.ThrowsAsync<InvalidDataException>(() => vault.SaveAsync(secrets, () => { }));
        Assert.AreEqual(key, await vault.ReadAsync("source.one"));
    }
}
