using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pudding.ToolPlugins.Runtime;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingRuntime.Services.Plugins;
using PuddingRuntime.Services.Tools;
using PuddingRuntime.Tools.Security.Crypto;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class CryptoInspectionTests
{
    private readonly SecurityScanTool _scan = new();
    private readonly DecompileInspectTool _inspect = new();
    private readonly string _assembly = typeof(SecurityScanTool).Assembly.Location;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("pudding-inspect-");

    [TestCleanup]
    public void Cleanup() => _temp.Delete(recursive: true);

    private async Task<JsonElement> Run(IPuddingTool tool, object args, bool success = true, string? root = null)
    {
        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ArgumentsJson = JsonSerializer.Serialize(args), ToolCallId = "inspect",
            Context = new ToolExecutionContext
            {
                WorkspaceId = "test", SessionId = "test", AgentInstanceId = "test",
                WorkingDirectory = root ?? _temp.FullName
            }
        });
        Assert.AreEqual(success, result.Success, result.Error);
        Assert.IsLessThanOrEqualTo(8192, Encoding.UTF8.GetByteCount(result.Output));
        using var doc = JsonDocument.Parse(result.Output);
        var json = doc.RootElement.Clone();
        Assert.AreEqual(success, json.GetProperty("ok").GetBoolean());
        Assert.IsTrue(json.TryGetProperty("truncated", out _));
        if (!success)
            Assert.IsFalse(string.IsNullOrEmpty(json.GetProperty("error").GetString()));
        return json;
    }

    private static string[] Rules(JsonElement result) =>
        result.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("rule").GetString()!).ToArray();

    [TestMethod]
    public async Task BothToolsAreInNativeCatalogAndInstalledHostPackage()
    {
        var native = new ServiceCollection();
        native.AddPuddingToolRegistry();
        await using var provider = native.BuildServiceProvider();
        var catalog = provider.GetRequiredService<IPuddingToolCatalogService>().ListTools();

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PuddingAgentNetwork.slnx")))
            root = root.Parent;
        Assert.IsNotNull(root);
        var packages = HostToolPackage.ReadInstalled(Path.Combine(root.FullName, "Source", "PuddingHost", "ToolPackages"));
        var host = new ServiceCollection();
        HostToolContributions.Register(host);
        host.AddPuddingToolRegistry();
        await using var product = host.BuildServiceProvider();
        await using var mounts = new HostToolContributions(product, packages);
        var installed = mounts.InstalledDescriptors().ToArray();
        foreach (var id in new[] { "security_scan", "decompile_inspect" })
        {
            var descriptor = catalog.Single(d => d.ToolId == id);
            StringAssert.StartsWith(descriptor.CatalogPath!, "运维与安全/");
            var export = installed.Single(d => d.ToolId == id);
            Assert.AreEqual("pudding.security", export.SourceId);
            Assert.AreEqual(descriptor.Description, export.Description);
        }
    }

    [TestMethod]
    public void DescriptionsAdvertiseEverySupportedAction()
    {
        Check(_scan, typeof(SecurityScanArgs), ["secret_scan", "weak_crypto_scan", "entropy", "jwt_analyze"]);
        Check(_inspect, typeof(DecompileInspectArgs), ["dotnet_metadata", "dotnet_il", "availability",
            "dotnet_decompile", "java_class", "bin_disasm", "bin_strings"]);
        Assert.IsTrue(_scan.Descriptor.Safety.HasFlag(ToolSafetyFlags.ReadOnly));
        Assert.AreEqual(ToolPermissionLevel.Medium, _inspect.Descriptor.PermissionLevel);
        var policy = new ToolPermissionPolicyService();
        Assert.AreNotEqual(ToolPermissionTier.AutoAllowed, policy.Classify(_inspect.Descriptor).Tier);

        static void Check(IPuddingTool tool, Type args, string[] actions)
        {
            var param = args.GetProperty("Action")!.GetCustomAttribute<ToolParamAttribute>()!;
            foreach (var name in actions)
            {
                StringAssert.Contains(tool.Descriptor.Description, name);
                StringAssert.Contains(param.Description, name);
            }
        }
    }

    [TestMethod]
    public async Task SecretScan_ReportsLocationsAndEntropyWithoutValues()
    {
        const string text = """
            -----BEGIN RSA PRIVATE KEY-----
            password = "short"
            api_key: 'mock-value'
            Authorization: Bearer sampleABC1234
            value = "abcdefghijklmnopqrstuvwxyz0123456789"
            value = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            """;
        var result = await Run(_scan, new { action = "secret_scan", text });
        CollectionAssert.AreEqual(new[] { "private_key", "password", "token", "token", "high_entropy_literal" }, Rules(result));
        Assert.AreEqual(5, result.GetProperty("findings")[4].GetProperty("line").GetInt32());
        foreach (var value in new[] { "short", "mock-value", "sampleABC", "abcdef" })
            Assert.DoesNotContain(value, result.ToString());
    }

    [TestMethod]
    public async Task DirectoryScan_ReadsNestedFilesAndPreservesContent()
    {
        var sub = _temp.CreateSubdirectory("nested");
        var file = Path.Combine(sub.FullName, "sample.cs");
        File.WriteAllText(file, "MD5.Create(); SHA1Managed x;\r\nDES.Create(); RC4();\n" +
            "aes.IV = new byte[16];\naes.Key = Convert.FromBase64String(\"secret\");");
        var hash = SHA256.HashData(File.ReadAllBytes(file));
        var result = await Run(_scan, new { action = "weak_crypto_scan", path = "." });
        CollectionAssert.AreEqual(new[] { "md5", "sha1", "des", "rc4", "fixed_iv", "hardcoded_key" }, Rules(result));
        Assert.AreEqual(4, result.GetProperty("findings")[5].GetProperty("line").GetInt32());
        CollectionAssert.AreEqual(hash, SHA256.HashData(File.ReadAllBytes(file)));
        Assert.AreEqual(1, _temp.EnumerateFiles("*", SearchOption.AllDirectories).Count());
    }

    [TestMethod]
    public async Task ModernCryptoAndReferencesHaveNoFindings()
    {
        const string text = "SHA256.HashData(bytes); aes.IV = RandomNumberGenerator.GetBytes(16); aes.Key = key;";
        foreach (var action in new[] { "secret_scan", "weak_crypto_scan" })
            Assert.IsEmpty(Rules(await Run(_scan, new { action, text })));
    }

    [TestMethod]
    public async Task WeakAlgorithmNamesDoNotMatchLongerIdentifiers()
    {
        const string text = "SHA-1 / DESC / DESIGN / RC40 / md512 / SHA128";
        var result = await Run(_scan, new { action = "weak_crypto_scan", text });
        CollectionAssert.AreEqual(new[] { "sha1" }, Rules(result));
    }

    [TestMethod]
    public async Task SecretScan_SkipsBinaryAndBoundsLongLines()
    {
        File.WriteAllBytes(Path.Combine(_temp.FullName, "data.bin"), [0, 3, 5, 6]);
        File.WriteAllText(Path.Combine(_temp.FullName, "data.txt"), new string('x', 1024 * 1024 + 1));
        var result = await Run(_scan, new { action = "secret_scan", path = "." });
        Assert.IsEmpty(Rules(result));
        Assert.AreEqual(2, result.GetProperty("skipped").GetInt32());
        Assert.IsTrue(result.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task OutputStaysValidJsonWhenEscapedRowsOverflow()
    {
        var name = "测试.cs";
        File.WriteAllText(Path.Combine(_temp.FullName, name), string.Concat(Enumerable.Repeat("MD5.Create();\n", 500)));
        var result = await Run(_scan, new { action = "weak_crypto_scan", path = name });
        Assert.IsTrue(result.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(Rules(result).Length is > 0 and < 500);
    }

    [TestMethod]
    public async Task ByteEntropy_UsesAllByteValues()
    {
        const string path = "bytes.dat";
        File.WriteAllBytes(Path.Combine(_temp.FullName, path), Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
        var result = await Run(_scan, new { action = "entropy", path });
        Assert.AreEqual(8d, result.GetProperty("bits_per_byte").GetDouble());
        Assert.AreEqual("possibly_packed_or_encrypted", result.GetProperty("assessment").GetString());
        foreach (var text in new[] { "", "aaaaaaaa" })
        {
            var low = await Run(_scan, new { action = "entropy", text });
            Assert.AreEqual(0d, low.GetProperty("bits_per_byte").GetDouble());
            Assert.AreEqual("insufficient_data", low.GetProperty("assessment").GetString());
        }
    }

    [TestMethod]
    [DataRow("none", 1L, "alg_none")]
    [DataRow("HS1", 1L, "weak_alg")]
    [DataRow("HS256", 4102444800L, "check_shared_key_strength")]
    public async Task Jwt_ReportsRisksWithoutClaims(string alg, long exp, string issue)
    {
        string Part(object data) => System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(data));
        var text = Part(new { alg }) + "." + Part(new { exp, sub = "secret-subject" }) + ".";
        var result = await Run(_scan, new { action = "jwt_analyze", text });
        Assert.IsFalse(result.GetProperty("verified").GetBoolean());
        Assert.AreEqual(exp == 1, result.GetProperty("expired").GetBoolean());
        StringAssert.Contains(result.GetProperty("issues").ToString(), issue);
        Assert.DoesNotContain("secret-subject", result.ToString());
    }

    [TestMethod]
    [DataRow("no-token")]
    [DataRow("aaa.bbb.ccc")]
    [DataRow("e30.e30.")]
    public async Task Jwt_RejectsMalformedInput(string text)
    {
        var result = await Run(_scan, new { action = "jwt_analyze", text }, false);
        Assert.AreEqual("invalid_jwt", result.GetProperty("error").GetString());
    }

    [TestMethod]
    public async Task EnforcesByteLimitsAndInputChoice()
    {
        var result = await Run(_scan, new { action = "entropy", text = new string('文', 350000) }, false);
        Assert.AreEqual("text_too_large", result.GetProperty("error").GetString());
        await Run(_scan, new { action = "secret_scan" }, false);
        await Run(_scan, new { action = "entropy", text = "x", path = "y" }, false);
        await Run(_scan, new { action = "other" }, false);
        const string path = "large";
        using (var stream = File.Create(Path.Combine(_temp.FullName, path)))
            stream.SetLength(64 * 1024 * 1024 + 1);
        result = await Run(_scan, new { action = "entropy", path }, false);
        Assert.AreEqual("file_too_large", result.GetProperty("error").GetString());
        await Run(_inspect, new { action = "dotnet_il", path }, false);
    }

    [TestMethod]
    [DataRow("../outside")]
    [DataRow(@"\\server\share\file")]
    [DataRow("https://invalid.example/test")]
    public async Task RejectsOutsidePaths(string path)
    {
        var result = await Run(_scan, new { action = "secret_scan", path }, false);
        Assert.AreEqual("access_denied", result.GetProperty("error").GetString());
        await Run(_inspect, new { action = "dotnet_metadata", path }, false);
    }

    [TestMethod]
    public async Task MetadataReadsRealPuddingRuntimeWithoutLoadingTarget()
    {
        var result = await Run(_inspect, new { action = "dotnet_metadata", path = _assembly, type = "SecurityScanTool" },
            root: Path.GetDirectoryName(_assembly));
        string lines = result.GetProperty("lines").ToString();
        StringAssert.Contains(lines, "PuddingRuntime.Tools.Security.Crypto.SecurityScanTool");
        StringAssert.Contains(lines, "method ExecuteCoreAsync");
        StringAssert.Contains(lines, "attribute PuddingCode.Tools.ToolAttribute");
        Assert.IsFalse(result.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task IlDecodesRealMethodWithOffsetsAndSymbols()
    {
        var result = await Run(_inspect, new { action = "dotnet_il", path = _assembly, type = "SecurityScanTool", method = "ExecuteCoreAsync" },
            root: Path.GetDirectoryName(_assembly));
        var lines = result.GetProperty("lines").EnumerateArray().Select(l => l.GetString()!).ToArray();
        StringAssert.Contains(lines[0], "SecurityScanTool::ExecuteCoreAsync");
        StringAssert.StartsWith(lines[1], "IL_0000:");
        Assert.IsTrue(lines.Any(l => l.Contains(": call ")));
        StringAssert.EndsWith(lines[^1], ": ret");
        Assert.IsFalse(result.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task MetadataTruncatesAndInvalidFilesFailCleanly()
    {
        var result = await Run(_inspect, new { action = "dotnet_metadata", path = _assembly }, root: Path.GetDirectoryName(_assembly));
        Assert.IsTrue(result.GetProperty("truncated").GetBoolean());
        File.WriteAllText(Path.Combine(_temp.FullName, "bogus.dll"), "not a PE");
        await Run(_inspect, new { action = "dotnet_il", path = "bogus.dll" }, false);
        await Run(_inspect, new { action = "arbitrary_command" }, false);
    }

    [TestMethod]
    public async Task MissingCommandsAreExplicitAndNeverRun()
    {
        var tool = new DecompileInspectTool(_ => null);
        var availability = await Run(tool, new { action = "availability" });
        Assert.IsTrue(availability.GetProperty("dotnet_il").GetBoolean());
        foreach (var action in new[] { "dotnet_decompile", "java_class", "bin_strings", "bin_disasm" })
        {
            Assert.IsFalse(availability.GetProperty("tools").GetProperty(action).GetProperty("available").GetBoolean());
            var result = await Run(tool, new { action, path = "input" }, false);
            Assert.IsFalse(result.GetProperty("available").GetBoolean());
            Assert.AreEqual("cli_unavailable", result.GetProperty("error").GetString());
        }
    }

    [TestMethod]
    public void CliUsesArgumentListAndRedactsSensitiveLines()
    {
        string target = Path.Combine(_temp.FullName, "a & b.class");
        var info = InspectionCli.StartInfo(Path.Combine(_temp.FullName, "javap"), "java_class", target);
        Assert.IsFalse(info.UseShellExecute);
        CollectionAssert.AreEqual(new[] { "-c", "-p", target }, info.ArgumentList.ToArray());
        var redacted = ScanRules.Redact("normal\npassword = \"hidden\"\n-----BEGIN PRIVATE KEY-----\nbody\n-----END PRIVATE KEY-----");
        StringAssert.Contains(redacted, "normal");
        Assert.IsFalse(redacted.Contains("hidden") || redacted.Contains("body"));
    }
}
