using System.Text;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCrypto;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool(
    id: "crypto_rsa",
    name: "RSA keygen, sign/verify, encrypt/decrypt, and key inspection",
    description: "RSA 密钥生成、签名验签、加解密与密钥解析。支持动作 action: keygen（2048/3072/4096 位）、sign（pkcs1/pss，hash 支持 sha256/sha384/sha512）、verify、encrypt（pkcs1/oaep）、decrypt、parse_key（解析 PKCS#1/PKCS#8/SPKI PEM/DER）。",
    category: ToolCategory.Security,
    permission: ToolPermissionLevel.Medium,
    safety: ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 33,
    CatalogPath = "运维与安全/密码学/RSA",
    ShortDescription = "RSA 加解密签名")]
public sealed class CryptoRsaTool : PuddingToolBase<CryptoRsaArgs>
{
    internal static readonly string[] SupportedActions = ["keygen", "sign", "verify", "encrypt", "decrypt", "parse_key"];

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        CryptoRsaArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var action = args.Action?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action))
            return Task.FromResult(CryptoToolHelper.Fail(action, $"Missing required parameter 'action'. Supported: {string.Join(", ", SupportedActions)}."));

        try
        {
            return action switch
            {
                "keygen" => Task.FromResult(HandleKeygen(args)),
                "sign" => Task.FromResult(HandleSign(args)),
                "verify" => Task.FromResult(HandleVerify(args)),
                "encrypt" => Task.FromResult(HandleEncrypt(args)),
                "decrypt" => Task.FromResult(HandleDecrypt(args)),
                "parse_key" => Task.FromResult(HandleParseKey(args)),
                _ => Task.FromResult(CryptoToolHelper.Fail(action, $"Unknown action '{args.Action}'. Supported: {string.Join(", ", SupportedActions)}.")),
            };
        }
        catch (Exception ex)
        {
            return Task.FromResult(CryptoToolHelper.Fail(action, ex.Message));
        }
    }

    private static ToolExecutionResult HandleKeygen(CryptoRsaArgs args)
    {
        int keySize = args.KeySize ?? 2048;
        var pair = RsaCryptoService.GenerateKeyPair(keySize);

        return CryptoToolHelper.Ok("keygen", new Dictionary<string, object?>
        {
            ["keySizeBits"] = pair.KeySizeBits,
            ["privateKeyPem"] = pair.PrivateKeyPem,
            ["publicKeyPem"] = pair.PublicKeyPem,
            ["publicKeySha256Fingerprint"] = pair.PublicKeySha256Fingerprint,
        });
    }

    private static ToolExecutionResult HandleSign(CryptoRsaArgs args)
    {
        var key = args.PrivateKey ?? args.Key;
        if (string.IsNullOrWhiteSpace(key))
            return CryptoToolHelper.Fail("sign", "Missing required parameter 'private_key' or 'key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("sign", "Missing required parameter 'input'.");

        var data = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var padding = args.Padding ?? "pkcs1";
        var hash = args.Hash ?? "sha256";
        var sig = RsaCryptoService.Sign(data, key, padding, hash);

        return CryptoToolHelper.Ok("sign", new Dictionary<string, object?>
        {
            ["padding"] = padding.ToLowerInvariant(),
            ["hash"] = hash.ToLowerInvariant(),
            ["signatureHex"] = Convert.ToHexString(sig).ToLowerInvariant(),
            ["signatureBase64"] = Convert.ToBase64String(sig),
            ["bytes"] = sig.Length,
        });
    }

    private static ToolExecutionResult HandleVerify(CryptoRsaArgs args)
    {
        var key = args.PublicKey ?? args.Key;
        if (string.IsNullOrWhiteSpace(key))
            return CryptoToolHelper.Fail("verify", "Missing required parameter 'public_key' or 'key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("verify", "Missing required parameter 'input'.");
        if (string.IsNullOrWhiteSpace(args.Signature))
            return CryptoToolHelper.Fail("verify", "Missing required parameter 'signature'.");

        var data = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var sig = CryptoToolHelper.DecodeInputBytes(args.Signature, args.SignatureEncoding ?? "base64", "signature");
        var padding = args.Padding ?? "pkcs1";
        var hash = args.Hash ?? "sha256";
        bool valid = RsaCryptoService.Verify(data, sig, key, padding, hash);

        return CryptoToolHelper.Ok("verify", new Dictionary<string, object?>
        {
            ["valid"] = valid,
            ["padding"] = padding.ToLowerInvariant(),
            ["hash"] = hash.ToLowerInvariant(),
        });
    }

    private static ToolExecutionResult HandleEncrypt(CryptoRsaArgs args)
    {
        var key = args.PublicKey ?? args.Key;
        if (string.IsNullOrWhiteSpace(key))
            return CryptoToolHelper.Fail("encrypt", "Missing required parameter 'public_key' or 'key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("encrypt", "Missing required parameter 'input'.");

        var plaintext = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var padding = args.Padding ?? "oaep";
        var hash = args.Hash ?? "sha256";
        var ct = RsaCryptoService.Encrypt(plaintext, key, padding, hash);

        return CryptoToolHelper.Ok("encrypt", new Dictionary<string, object?>
        {
            ["padding"] = padding.ToLowerInvariant(),
            ["hash"] = hash.ToLowerInvariant(),
            ["ciphertextHex"] = Convert.ToHexString(ct).ToLowerInvariant(),
            ["ciphertextBase64"] = Convert.ToBase64String(ct),
            ["bytes"] = ct.Length,
        });
    }

    private static ToolExecutionResult HandleDecrypt(CryptoRsaArgs args)
    {
        var key = args.PrivateKey ?? args.Key;
        if (string.IsNullOrWhiteSpace(key))
            return CryptoToolHelper.Fail("decrypt", "Missing required parameter 'private_key' or 'key'.");
        if (string.IsNullOrWhiteSpace(args.Input))
            return CryptoToolHelper.Fail("decrypt", "Missing required parameter 'input'.");

        var ciphertext = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding ?? "base64", "input");
        var padding = args.Padding ?? "oaep";
        var hash = args.Hash ?? "sha256";
        var pt = RsaCryptoService.Decrypt(ciphertext, key, padding, hash);

        string? utf8 = null;
        try
        {
            utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(pt);
        }
        catch
        {
            // Binary plaintext
        }

        return CryptoToolHelper.Ok("decrypt", new Dictionary<string, object?>
        {
            ["padding"] = padding.ToLowerInvariant(),
            ["hash"] = hash.ToLowerInvariant(),
            ["plaintext"] = utf8,
            ["plaintextHex"] = Convert.ToHexString(pt).ToLowerInvariant(),
            ["plaintextBase64"] = Convert.ToBase64String(pt),
            ["bytes"] = pt.Length,
        });
    }

    private static ToolExecutionResult HandleParseKey(CryptoRsaArgs args)
    {
        var key = args.Key ?? args.PublicKey ?? args.PrivateKey ?? args.Input;
        if (string.IsNullOrWhiteSpace(key))
            return CryptoToolHelper.Fail("parse_key", "Missing required parameter 'key' (or 'input').");

        CryptoToolHelper.ValidateTextSize(key, "key");
        var info = RsaCryptoService.ParseKey(key);

        return CryptoToolHelper.Ok("parse_key", new Dictionary<string, object?>
        {
            ["keyType"] = info.KeyType,
            ["format"] = info.Format,
            ["keySizeBits"] = info.KeySizeBits,
            ["exponent"] = info.ExponentDecimal,
            ["exponentHex"] = info.ExponentHex,
            ["modulusHexPreview"] = info.ModulusHexPreview,
            ["sha256Fingerprint"] = info.Sha256Fingerprint,
            ["sha1Fingerprint"] = info.Sha1Fingerprint,
        });
    }
}

public sealed record CryptoRsaArgs
{
    [ToolParam("操作类型，可选值：keygen、sign、verify、encrypt、decrypt、parse_key。")]
    public string? Action { get; init; }

    [ToolParam("keygen 密钥长度：2048（默认）、3072、4096。")]
    public int? KeySize { get; init; }

    [ToolParam("待处理数据（明文/密文/消息，≤1 MiB）。")]
    public string? Input { get; init; }

    [ToolParam("input 编码格式：utf8（sign/encrypt 默认）、base64（decrypt 默认）、hex、base64url。")]
    public string? InputEncoding { get; init; }

    [ToolParam("RSA 密钥（PEM 或 Base64/Hex DER：PKCS#1/PKCS#8/SPKI）。")]
    public string? Key { get; init; }

    [ToolParam("RSA 私钥（PEM 或 DER）。")]
    public string? PrivateKey { get; init; }

    [ToolParam("RSA 公钥（PEM 或 DER）。")]
    public string? PublicKey { get; init; }

    [ToolParam("verify 时的签名内容。")]
    public string? Signature { get; init; }

    [ToolParam("签名编码格式：base64（默认）、hex。")]
    public string? SignatureEncoding { get; init; }

    [ToolParam("填充方案：sign/verify 支持 pkcs1（默认）/pss；encrypt/decrypt 支持 oaep（默认）/pkcs1。")]
    public string? Padding { get; init; }

    [ToolParam("摘要算法：sha256（默认）、sha384、sha512。")]
    public string? Hash { get; init; }
}
