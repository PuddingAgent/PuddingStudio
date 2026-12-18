using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;
using PuddingRuntime.Tools.Security.Crypto;

namespace PuddingRuntimeTests.Tools;

[TestClass]
public sealed class CryptoToolsTests
{
    private static readonly (Type ToolType, Type ArgsType, string ToolId, string CatalogPath, string ShortDescription)[] CryptoToolSpecs =
    [
        (typeof(EncodingConvertTool), typeof(EncodingConvertArgs), "encoding_convert", "运维与安全/密码学/编码", "编码转换"),
        (typeof(CryptoHashTool), typeof(CryptoHashArgs), "crypto_hash", "运维与安全/密码学/摘要", "哈希/摘要"),
        (typeof(CryptoSmTool), typeof(CryptoSmArgs), "crypto_sm", "运维与安全/密码学/国密", "SM2/SM3/SM4"),
        (typeof(CryptoRsaTool), typeof(CryptoRsaArgs), "crypto_rsa", "运维与安全/密码学/RSA", "RSA 加解密签名"),
        (typeof(CertParseTool), typeof(CertParseArgs), "cert_parse", "运维与安全/密码学/证书", "X.509 证书解析"),
        (typeof(OpenSslTool), typeof(OpenSslArgs), "openssl", "运维与安全/密码学/CLI", "OpenSSL 兜底"),
    ];

    [TestMethod]
    public void CryptoTools_AllRegistered_And_CatalogMetadata_Visible()
    {
        var diServices = new ServiceCollection();
        diServices.AddPuddingToolRegistry();
        foreach (var (toolType, _, _, _, _) in CryptoToolSpecs)
        {
            Assert.IsTrue(
                diServices.Any(d => d.ServiceType == toolType),
                $"AddPuddingToolRegistry() must register {toolType.Name}.");
        }

        var services = new ServiceCollection();
        services.AddPuddingTool<EncodingConvertTool>();
        services.AddPuddingTool<CryptoHashTool>();
        services.AddPuddingTool<CryptoSmTool>();
        services.AddPuddingTool<CryptoRsaTool>();
        services.AddPuddingTool<CertParseTool>();
        services.AddPuddingTool<OpenSslTool>();

        using var provider = services.BuildServiceProvider();
        var tools = provider.GetServices<IPuddingTool>().ToArray();
        var registry = new PuddingToolRegistry(tools);

        foreach (var (toolType, argsType, toolId, catalogPath, shortDescription) in CryptoToolSpecs)
        {
            var baseType = typeof(PuddingToolBase<>).MakeGenericType(argsType);
            Assert.IsTrue(baseType.IsAssignableFrom(toolType), $"{toolType.Name} must inherit PuddingToolBase<{argsType.Name}>.");

            var desc = registry.GetDescriptor(toolId);
            Assert.IsNotNull(desc, $"Tool '{toolId}' should be registered in PuddingToolRegistry.");
            Assert.AreEqual(catalogPath, desc.CatalogPath, $"CatalogPath mismatch for '{toolId}'.");
            Assert.AreEqual(shortDescription, desc.ShortDescription, $"ShortDescription mismatch for '{toolId}'.");
            Assert.AreEqual(ToolCategory.Security, desc.Category, $"Category mismatch for '{toolId}'.");
        }
    }

    [TestMethod]
    public void CryptoTools_ActionDescriptions_AdvertiseEverySupportedAction()
    {
        foreach (var (toolType, argsType, toolId, _, _) in CryptoToolSpecs)
        {
            var supported = (string[])toolType
                .GetField("SupportedActions", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
            var toolAttr = toolType.GetCustomAttribute<ToolAttribute>()!;
            var actionParam = argsType.GetProperty("Action")!.GetCustomAttribute<ToolParamAttribute>()!;

            Assert.IsTrue(supported.Length > 0, $"{toolId} must define SupportedActions.");
            foreach (var action in supported)
            {
                StringAssert.Contains(toolAttr.Description, action,
                    $"Tool '{toolId}' [Tool].Description is missing action '{action}'.");
                StringAssert.Contains(actionParam.Description, action,
                    $"Tool '{toolId}' Args.Action [ToolParam].Description is missing action '{action}'.");
            }
        }
    }

    [TestMethod]
    public async Task CryptoTools_UnknownAction_And_MissingRequiredParams_ReturnFail()
    {
        IPuddingTool[] tools =
        [
            new EncodingConvertTool(),
            new CryptoHashTool(),
            new CryptoSmTool(),
            new CryptoRsaTool(),
            new CertParseTool(),
            new OpenSslTool(),
        ];

        foreach (var tool in tools)
        {
            var unknownRes = await ExecuteRawAsync(tool, """{"action":"nonexistent_action_xyz"}""");
            Assert.IsFalse(unknownRes.Success, $"{tool.Descriptor.ToolId} must fail on unknown action.");
            using var doc = JsonDocument.Parse(unknownRes.Error!);
            Assert.IsFalse(doc.RootElement.GetProperty("ok").GetBoolean());

            var missingActionRes = await ExecuteRawAsync(tool, """{}""");
            Assert.IsFalse(missingActionRes.Success, $"{tool.Descriptor.ToolId} must fail when action is missing.");
        }

        // Specific missing required parameters
        Assert.IsFalse((await ExecuteRawAsync(new EncodingConvertTool(), """{"action":"encode","input":"abc"}""")).Success);
        Assert.IsFalse((await ExecuteRawAsync(new CryptoHashTool(), """{"action":"hash","input":"abc"}""")).Success);
        Assert.IsFalse((await ExecuteRawAsync(new CryptoSmTool(), """{"action":"sm4_encrypt","mode":"ecb","input":"abc"}""")).Success);
        Assert.IsFalse((await ExecuteRawAsync(new CryptoRsaTool(), """{"action":"sign","input":"abc"}""")).Success);
        Assert.IsFalse((await ExecuteRawAsync(new CertParseTool(), """{"action":"parse_cert"}""")).Success);
        Assert.IsFalse((await ExecuteRawAsync(new OpenSslTool(), """{"action":"run"}""")).Success);
    }

    [TestMethod]
    public async Task CryptoTools_Encoding_And_Hash_EndToEnd_Including_StreamingFile_And_Truncation()
    {
        var encTool = new EncodingConvertTool();
        var encJson = await ExecuteOkJsonAsync(encTool, """{"action":"encode","scheme":"base58","input":"Hello World"}""");
        Assert.AreEqual("JxF12TrwUP45BMd", encJson.GetProperty("output").GetString());

        var decJson = await ExecuteOkJsonAsync(encTool, """{"action":"decode","scheme":"base58","input":"JxF12TrwUP45BMd"}""");
        Assert.AreEqual("Hello World", decJson.GetProperty("text").GetString());

        // Trigger >8 KiB output truncation and verify valid JSON + truncated=true
        var bigText = new string('A', 6000);
        var truncJson = await ExecuteOkJsonAsync(encTool, JsonSerializer.Serialize(new
        {
            action = "encode",
            scheme = "hex",
            input = bigText,
        }));
        Assert.IsTrue(truncJson.GetProperty("ok").GetBoolean());
        Assert.IsTrue(truncJson.GetProperty("truncated").GetBoolean());

        // CryptoHashTool: text + streaming file + identify
        var hashTool = new CryptoHashTool();
        var sm3Json = await ExecuteOkJsonAsync(hashTool, """{"action":"hash","algorithm":"sm3","input":"abc"}""");
        Assert.AreEqual("66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0", sm3Json.GetProperty("hex").GetString());
        Assert.AreEqual(32, sm3Json.GetProperty("bytes").GetInt32());

        var tempFile = Path.Combine(Path.GetTempPath(), "pudding-hash-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllBytesAsync(tempFile, Encoding.ASCII.GetBytes("abc"));
            var fileJson = await ExecuteOkJsonAsync(hashTool, JsonSerializer.Serialize(new
            {
                action = "hash",
                algorithm = "sm3",
                file = tempFile,
            }));
            Assert.AreEqual("66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0", fileJson.GetProperty("hex").GetString());
        }
        finally
        {
            File.Delete(tempFile);
        }

        var idJson = await ExecuteOkJsonAsync(hashTool, """{"action":"identify","input":"66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0"}""");
        Assert.AreEqual("hex", idJson.GetProperty("detectedEncoding").GetString());
        Assert.IsTrue(idJson.GetProperty("candidates").GetArrayLength() >= 2);
    }

    [TestMethod]
    public async Task CryptoTools_Sm_Rsa_And_CertParse_EndToEnd()
    {
        // SM2/SM3/SM4 tool
        var smTool = new CryptoSmTool();
        var kp = await ExecuteOkJsonAsync(smTool, """{"action":"sm2_keygen"}""");
        var privHex = kp.GetProperty("privateKeyHex").GetString()!;
        var pubHex = kp.GetProperty("publicKeyHex").GetString()!;

        var sig = await ExecuteOkJsonAsync(smTool, JsonSerializer.Serialize(new
        {
            action = "sm2_sign",
            privateKey = privHex,
            input = "hello gm",
            signatureFormat = "raw",
        }));
        var verify = await ExecuteOkJsonAsync(smTool, JsonSerializer.Serialize(new
        {
            action = "sm2_verify",
            publicKey = pubHex,
            input = "hello gm",
            signature = sig.GetProperty("signatureHex").GetString(),
            signatureFormat = "raw",
        }));
        Assert.IsTrue(verify.GetProperty("valid").GetBoolean());

        var sm4Enc = await ExecuteOkJsonAsync(smTool, """{"action":"sm4_encrypt","mode":"ecb","padding":"none","key":"0123456789abcdeffedcba9876543210","input":"0123456789abcdeffedcba9876543210","inputEncoding":"hex"}""");
        Assert.AreEqual("681edf34d206965e86b3e94f536e4246", sm4Enc.GetProperty("ciphertextHex").GetString());

        // RSA tool
        var rsaTool = new CryptoRsaTool();
        var rsaKp = await ExecuteOkJsonAsync(rsaTool, """{"action":"keygen","keySize":2048}""");
        var rsaPriv = rsaKp.GetProperty("privateKeyPem").GetString()!;
        var rsaPub = rsaKp.GetProperty("publicKeyPem").GetString()!;

        var parsedKey = await ExecuteOkJsonAsync(rsaTool, JsonSerializer.Serialize(new { action = "parse_key", key = rsaPub }));
        Assert.AreEqual(2048, parsedKey.GetProperty("keySizeBits").GetInt32());

        var rsaEnc = await ExecuteOkJsonAsync(rsaTool, JsonSerializer.Serialize(new { action = "encrypt", publicKey = rsaPub, input = "secret-rsa", padding = "oaep", hash = "sha256" }));
        var rsaDec = await ExecuteOkJsonAsync(rsaTool, JsonSerializer.Serialize(new { action = "decrypt", privateKey = rsaPriv, input = rsaEnc.GetProperty("ciphertextBase64").GetString(), padding = "oaep", hash = "sha256" }));
        Assert.AreEqual("secret-rsa", rsaDec.GetProperty("plaintext").GetString());

        // CertParse tool (including PKCS#12 metadata only)
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=runtime-test.pudding", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var pfxB64 = Convert.ToBase64String(cert.Export(X509ContentType.Pkcs12, "pw"));

        var certTool = new CertParseTool();
        var certJson = await ExecuteOkJsonAsync(certTool, JsonSerializer.Serialize(new { action = "parse_cert", input = cert.ExportCertificatePem() }));
        Assert.AreEqual(1, certJson.GetProperty("count").GetInt32());

        var pfxJson = await ExecuteOkJsonAsync(certTool, JsonSerializer.Serialize(new { action = "parse_pkcs12", input = pfxB64, password = "pw" }));
        Assert.IsFalse(pfxJson.GetProperty("privateKeyExported").GetBoolean());
        Assert.AreEqual(1, pfxJson.GetProperty("entryCount").GetInt32());
    }

    [TestMethod]
    public async Task OpenSslTool_Enforces_SubcommandAllowlist_And_Runs_AllowedCommands()
    {
        var tool = new OpenSslTool();

        // Disallowed subcommands MUST be rejected by allowlist before spawning any process.
        foreach (var forbidden in new[] { "s_client", "s_server", "req", "ca", "speed", "rand", "engine", "list" })
        {
            Assert.IsFalse(OpenSslTool.IsSubcommandAllowed(forbidden), $"Subcommand '{forbidden}' must NOT be in allowlist.");
            var res = await ExecuteRawAsync(tool, JsonSerializer.Serialize(new
            {
                action = "run",
                subcommand = forbidden,
                args = new[] { "-help" },
            }));
            Assert.IsFalse(res.Success, $"OpenSslTool must reject non-allowlisted subcommand '{forbidden}'.");
            StringAssert.Contains(res.Error!, "not allowed", $"Expected allowlist rejection error for '{forbidden}'.");
        }

        // If local OpenSSL exists, execute version & allowlisted dgst -sm3 with stdin inputBase64.
        if (tool.ResolveExecutablePath() is not null)
        {
            var ver = await ExecuteOkJsonAsync(tool, """{"action":"version"}""");
            StringAssert.Contains(ver.GetProperty("version").GetString()!, "OpenSSL");

            var dgst = await ExecuteOkJsonAsync(tool, JsonSerializer.Serialize(new
            {
                action = "run",
                subcommand = "dgst",
                args = new[] { "-sm3", "-r" },
                inputBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("abc")),
            }));
            StringAssert.StartsWith(dgst.GetProperty("stdout").GetString()!.Trim(), "66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0");
        }
    }

    private static async Task<ToolExecutionResult> ExecuteRawAsync(IPuddingTool tool, string argumentsJson)
    {
        return await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-crypto-test",
            ArgumentsJson = argumentsJson,
            Context = new ToolExecutionContext
            {
                WorkspaceId = "ws-crypto-tests",
                SessionId = "session-crypto-tests",
                AgentInstanceId = "agent-crypto-tests",
            },
        });
    }

    private static async Task<JsonElement> ExecuteOkJsonAsync(IPuddingTool tool, string argumentsJson)
    {
        var result = await ExecuteRawAsync(tool, argumentsJson);
        Assert.IsTrue(result.Success, $"{tool.Descriptor.ToolId} failed: {result.Error}");
        using var doc = JsonDocument.Parse(result.Output);
        Assert.IsTrue(doc.RootElement.GetProperty("ok").GetBoolean());
        return doc.RootElement.Clone();
    }
}
