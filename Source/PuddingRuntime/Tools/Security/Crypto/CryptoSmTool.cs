using System.Text;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCrypto;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool(
    id: "crypto_sm",
    name: "Chinese national cryptography (SM2/SM3/SM4)",
    description: "国密算法工具箱（GM/T）。支持动作 action: sm2_keygen（生成 SM2 密钥对，返回 hex 与可选 PEM）、sm2_sign（签名，支持 raw/der、userId 与 input_is_e 预计算 e）、sm2_verify（验签，支持 raw/der、userId 与 input_is_e 预计算 e）、sm2_encrypt（加密，支持 C1C3C2/C1C2C3 与可选 DER）、sm2_decrypt（解密）、sm3（摘要）、sm4_encrypt（ECB/CBC/GCM 加密）、sm4_decrypt（ECB/CBC/GCM 解密）。",
    category: ToolCategory.Security,
    permission: ToolPermissionLevel.Medium,
    safety: ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 32,
    CatalogPath = "运维与安全/密码学/国密",
    ShortDescription = "SM2/SM3/SM4")]
public sealed class CryptoSmTool : PuddingToolBase<CryptoSmArgs>
{
    internal static readonly string[] SupportedActions =
    [
        "sm2_keygen",
        "sm2_sign",
        "sm2_verify",
        "sm2_encrypt",
        "sm2_decrypt",
        "sm3",
        "sm4_encrypt",
        "sm4_decrypt",
    ];

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        CryptoSmArgs args,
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
                "sm2_keygen" => Task.FromResult(HandleSm2Keygen(args)),
                "sm2_sign" => Task.FromResult(HandleSm2Sign(args)),
                "sm2_verify" => Task.FromResult(HandleSm2Verify(args)),
                "sm2_encrypt" => Task.FromResult(HandleSm2Encrypt(args)),
                "sm2_decrypt" => Task.FromResult(HandleSm2Decrypt(args)),
                "sm3" => Task.FromResult(HandleSm3(args)),
                "sm4_encrypt" => Task.FromResult(HandleSm4Encrypt(args)),
                "sm4_decrypt" => Task.FromResult(HandleSm4Decrypt(args)),
                _ => Task.FromResult(CryptoToolHelper.Fail(action, $"Unknown action '{args.Action}'. Supported: {string.Join(", ", SupportedActions)}.")),
            };
        }
        catch (Exception ex)
        {
            return Task.FromResult(CryptoToolHelper.Fail(action, ex.Message));
        }
    }

    private static ToolExecutionResult HandleSm2Keygen(CryptoSmArgs args)
    {
        bool includePem = args.IncludePem ?? true;
        var pair = SmCryptoService.GenerateSm2KeyPair(includePem);

        return CryptoToolHelper.Ok("sm2_keygen", new Dictionary<string, object?>
        {
            ["curve"] = "sm2p256v1",
            ["privateKeyHex"] = pair.PrivateKeyHex,
            ["publicKeyHex"] = pair.PublicKeyHex,
            ["privateKeyPem"] = pair.PrivateKeyPem,
            ["publicKeyPem"] = pair.PublicKeyPem,
        });
    }

    private static ToolExecutionResult HandleSm2Sign(CryptoSmArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.PrivateKey))
            return CryptoToolHelper.Fail("sm2_sign", "Missing required parameter 'private_key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("sm2_sign", "Missing required parameter 'input'.");

        bool inputIsE = args.InputIsE ?? false;
        var inputBytes = CryptoToolHelper.DecodeInputBytes(
            args.Input,
            inputIsE ? (args.InputEncoding ?? "hex") : args.InputEncoding,
            "input");
        var userId = inputIsE ? null : ResolveUserId(args.UserId, args.UserIdEncoding);
        var sigFormat = ParseSignatureFormat(args.SignatureFormat, defaultFormat: Sm2SignatureFormat.Der);

        var sig = SmCryptoService.Sm2Sign(inputBytes, args.PrivateKey, userId, sigFormat, inputIsE);
        var fields = new Dictionary<string, object?>
        {
            ["signatureFormat"] = sigFormat.ToString().ToLowerInvariant(),
            ["signatureHex"] = Convert.ToHexString(sig).ToLowerInvariant(),
            ["signatureBase64"] = Convert.ToBase64String(sig),
            ["bytes"] = sig.Length,
        };
        if (inputIsE)
        {
            fields["inputIsE"] = true;
            fields["eHex"] = Convert.ToHexString(inputBytes).ToLowerInvariant();
        }
        else
        {
            fields["userIdHex"] = Convert.ToHexString(userId ?? Encoding.ASCII.GetBytes(SmCryptoService.DefaultSm2UserId)).ToLowerInvariant();
        }

        return CryptoToolHelper.Ok("sm2_sign", fields);
    }

    private static ToolExecutionResult HandleSm2Verify(CryptoSmArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.PublicKey))
            return CryptoToolHelper.Fail("sm2_verify", "Missing required parameter 'public_key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("sm2_verify", "Missing required parameter 'input'.");
        if (string.IsNullOrWhiteSpace(args.Signature))
            return CryptoToolHelper.Fail("sm2_verify", "Missing required parameter 'signature'.");

        bool inputIsE = args.InputIsE ?? false;
        var inputBytes = CryptoToolHelper.DecodeInputBytes(
            args.Input,
            inputIsE ? (args.InputEncoding ?? "hex") : args.InputEncoding,
            "input");
        var sigBytes = CryptoToolHelper.DecodeInputBytes(args.Signature, args.SignatureEncoding ?? "hex", "signature");
        var userId = inputIsE ? null : ResolveUserId(args.UserId, args.UserIdEncoding);
        Sm2SignatureFormat? sigFormat = string.IsNullOrWhiteSpace(args.SignatureFormat)
            ? null
            : ParseSignatureFormat(args.SignatureFormat, Sm2SignatureFormat.Der);

        bool valid = SmCryptoService.Sm2Verify(inputBytes, sigBytes, args.PublicKey, userId, sigFormat, inputIsE);
        var fields = new Dictionary<string, object?>
        {
            ["valid"] = valid,
            ["signatureFormat"] = sigFormat?.ToString().ToLowerInvariant() ?? "auto",
        };
        if (inputIsE)
        {
            fields["inputIsE"] = true;
            fields["eHex"] = Convert.ToHexString(inputBytes).ToLowerInvariant();
        }
        else
        {
            fields["userIdHex"] = Convert.ToHexString(userId ?? Encoding.ASCII.GetBytes(SmCryptoService.DefaultSm2UserId)).ToLowerInvariant();
        }

        return CryptoToolHelper.Ok("sm2_verify", fields);
    }

    private static ToolExecutionResult HandleSm2Encrypt(CryptoSmArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.PublicKey))
            return CryptoToolHelper.Fail("sm2_encrypt", "Missing required parameter 'public_key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("sm2_encrypt", "Missing required parameter 'input'.");

        var plaintext = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var order = ParseCipherOrder(args.CipherOrder);
        bool asn1Der = args.Asn1Der ?? false;
        var ct = SmCryptoService.Sm2Encrypt(plaintext, args.PublicKey, order, asn1Der);

        return CryptoToolHelper.Ok("sm2_encrypt", new Dictionary<string, object?>
        {
            ["order"] = order.ToString(),
            ["asn1Der"] = asn1Der,
            ["ciphertextHex"] = Convert.ToHexString(ct).ToLowerInvariant(),
            ["ciphertextBase64"] = Convert.ToBase64String(ct),
            ["bytes"] = ct.Length,
        });
    }

    private static ToolExecutionResult HandleSm2Decrypt(CryptoSmArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.PrivateKey))
            return CryptoToolHelper.Fail("sm2_decrypt", "Missing required parameter 'private_key'.");
        if (string.IsNullOrWhiteSpace(args.Input))
            return CryptoToolHelper.Fail("sm2_decrypt", "Missing required parameter 'input'.");

        var ciphertext = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding ?? "hex", "input");
        var order = ParseCipherOrder(args.CipherOrder);
        var plaintext = SmCryptoService.Sm2Decrypt(ciphertext, args.PrivateKey, order);

        string? utf8 = TryDecodeUtf8(plaintext);
        return CryptoToolHelper.Ok("sm2_decrypt", new Dictionary<string, object?>
        {
            ["order"] = order.ToString(),
            ["plaintext"] = utf8,
            ["plaintextHex"] = Convert.ToHexString(plaintext).ToLowerInvariant(),
            ["plaintextBase64"] = Convert.ToBase64String(plaintext),
            ["bytes"] = plaintext.Length,
        });
    }

    private static ToolExecutionResult HandleSm3(CryptoSmArgs args)
    {
        if (args.Input is null)
            return CryptoToolHelper.Fail("sm3", "Missing required parameter 'input'.");

        var data = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var digest = SmCryptoService.Sm3Hash(data);

        return CryptoToolHelper.Ok("sm3", new Dictionary<string, object?>
        {
            ["algorithm"] = "sm3",
            ["hex"] = Convert.ToHexString(digest).ToLowerInvariant(),
            ["base64"] = Convert.ToBase64String(digest),
            ["bytes"] = digest.Length,
        });
    }

    private static ToolExecutionResult HandleSm4Encrypt(CryptoSmArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Key))
            return CryptoToolHelper.Fail("sm4_encrypt", "Missing required parameter 'key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("sm4_encrypt", "Missing required parameter 'input'.");

        var mode = ParseSm4Mode(args.Mode);
        var key = CryptoToolHelper.DecodeKeyBytes(args.Key, args.KeyEncoding, "key");
        var plaintext = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var ivOrNonceStr = mode == Sm4Mode.Gcm ? (args.Nonce ?? args.Iv) : (args.Iv ?? args.Nonce);
        byte[]? ivOrNonce = string.IsNullOrWhiteSpace(ivOrNonceStr)
            ? null
            : CryptoToolHelper.DecodeKeyBytes(ivOrNonceStr, args.IvEncoding, mode == Sm4Mode.Gcm ? "nonce" : "iv");
        byte[]? aad = args.Aad is null
            ? null
            : CryptoToolHelper.DecodeInputBytes(args.Aad, args.AadEncoding ?? "utf8", "aad");
        bool pkcs7Padding = ParseSm4Padding(args.Padding);

        var result = SmCryptoService.Sm4Encrypt(plaintext, key, mode, ivOrNonce, aad, pkcs7Padding);

        return CryptoToolHelper.Ok("sm4_encrypt", new Dictionary<string, object?>
        {
            ["mode"] = mode.ToString().ToLowerInvariant(),
            ["padding"] = mode == Sm4Mode.Gcm ? "none" : (pkcs7Padding ? "pkcs7" : "none"),
            ["ciphertextHex"] = Convert.ToHexString(result.Ciphertext).ToLowerInvariant(),
            ["ciphertextBase64"] = Convert.ToBase64String(result.Ciphertext),
            ["tagHex"] = result.Tag is null ? null : Convert.ToHexString(result.Tag).ToLowerInvariant(),
            ["ciphertextWithTagHex"] = result.Tag is null ? null : Convert.ToHexString(result.CiphertextWithTag).ToLowerInvariant(),
            ["bytes"] = result.Ciphertext.Length,
        });
    }

    private static ToolExecutionResult HandleSm4Decrypt(CryptoSmArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Key))
            return CryptoToolHelper.Fail("sm4_decrypt", "Missing required parameter 'key'.");
        if (string.IsNullOrWhiteSpace(args.Input))
            return CryptoToolHelper.Fail("sm4_decrypt", "Missing required parameter 'input'.");

        var mode = ParseSm4Mode(args.Mode);
        var key = CryptoToolHelper.DecodeKeyBytes(args.Key, args.KeyEncoding, "key");
        var ciphertext = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding ?? "hex", "input");
        var ivOrNonceStr = mode == Sm4Mode.Gcm ? (args.Nonce ?? args.Iv) : (args.Iv ?? args.Nonce);
        byte[]? ivOrNonce = string.IsNullOrWhiteSpace(ivOrNonceStr)
            ? null
            : CryptoToolHelper.DecodeKeyBytes(ivOrNonceStr, args.IvEncoding, mode == Sm4Mode.Gcm ? "nonce" : "iv");
        byte[]? aad = args.Aad is null
            ? null
            : CryptoToolHelper.DecodeInputBytes(args.Aad, args.AadEncoding ?? "utf8", "aad");
        byte[]? tag = string.IsNullOrWhiteSpace(args.Tag)
            ? null
            : CryptoToolHelper.DecodeKeyBytes(args.Tag, args.TagEncoding ?? "hex", "tag");
        bool pkcs7Padding = ParseSm4Padding(args.Padding);

        var plaintext = SmCryptoService.Sm4Decrypt(ciphertext, key, mode, ivOrNonce, aad, tag, pkcs7Padding);

        return CryptoToolHelper.Ok("sm4_decrypt", new Dictionary<string, object?>
        {
            ["mode"] = mode.ToString().ToLowerInvariant(),
            ["plaintext"] = TryDecodeUtf8(plaintext),
            ["plaintextHex"] = Convert.ToHexString(plaintext).ToLowerInvariant(),
            ["plaintextBase64"] = Convert.ToBase64String(plaintext),
            ["bytes"] = plaintext.Length,
        });
    }

    private static byte[]? ResolveUserId(string? userId, string? userIdEncoding)
    {
        if (string.IsNullOrEmpty(userId))
            return null;

        CryptoToolHelper.ValidateTextSize(userId, "user_id");
        if (string.Equals(userIdEncoding, "hex", StringComparison.OrdinalIgnoreCase))
            return EncodingService.DecodeHex(userId);

        return Encoding.UTF8.GetBytes(userId);
    }

    private static Sm2SignatureFormat ParseSignatureFormat(string? format, Sm2SignatureFormat defaultFormat)
    {
        return (format?.Trim().ToLowerInvariant()) switch
        {
            null or "" => defaultFormat,
            "raw" => Sm2SignatureFormat.Raw,
            "der" => Sm2SignatureFormat.Der,
            _ => throw new ArgumentException($"Unsupported signature_format: '{format}'. Supported: raw, der."),
        };
    }

    private static Sm2CipherOrder ParseCipherOrder(string? order)
    {
        return (order?.Trim().ToUpperInvariant()) switch
        {
            null or "" or "C1C3C2" => Sm2CipherOrder.C1C3C2,
            "C1C2C3" => Sm2CipherOrder.C1C2C3,
            _ => throw new ArgumentException($"Unsupported cipher_order: '{order}'. Supported: C1C3C2, C1C2C3."),
        };
    }

    private static Sm4Mode ParseSm4Mode(string? mode)
    {
        return (mode?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "cbc" => Sm4Mode.Cbc,
            "ecb" => Sm4Mode.Ecb,
            "gcm" => Sm4Mode.Gcm,
            _ => throw new ArgumentException($"Unsupported SM4 mode: '{mode}'. Supported: ecb, cbc, gcm."),
        };
    }

    private static bool ParseSm4Padding(string? padding)
    {
        return (padding?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "pkcs7" => true,
            "none" or "nopad" => false,
            _ => throw new ArgumentException($"Unsupported SM4 padding: '{padding}'. Supported: pkcs7, none."),
        };
    }

    private static string? TryDecodeUtf8(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record CryptoSmArgs
{
    [ToolParam("操作类型，可选值：sm2_keygen、sm2_sign、sm2_verify、sm2_encrypt、sm2_decrypt、sm3、sm4_encrypt、sm4_decrypt。")]
    public required string? Action { get; init; }

    [ToolParam("待处理数据（明文/密文/消息，≤1 MiB）。")]
    public string? Input { get; init; }

    [ToolParam("input 编码格式：utf8（加密/签名/摘要默认）、hex（解密及 input_is_e=true 默认）、base64、base64url。")]
    public string? InputEncoding { get; init; }

    [ToolParam("sm2_sign / sm2_verify 时是否将 input 直接作为预计算的 32 字节摘要 e（默认 false；为 true 时 input 默认按 hex 解码，不参 Z_A、不再哈希）。")]
    public bool? InputIsE { get; init; }

    [ToolParam("SM2 私钥（32B hex 或 PKCS#8/SEC1 PEM）。")]
    public string? PrivateKey { get; init; }

    [ToolParam("SM2 公钥（65B 未压缩 hex 或 SPKI PEM）。")]
    public string? PublicKey { get; init; }

    [ToolParam("sm2_keygen 时是否同时输出 PEM（默认 true）。")]
    public bool? IncludePem { get; init; }

    [ToolParam("SM2 签名数据（sm2_verify 必填）。")]
    public string? Signature { get; init; }

    [ToolParam("SM2 签名编码格式：hex（默认）、base64。")]
    public string? SignatureEncoding { get; init; }

    [ToolParam("SM2 签名格式：der（默认）或 raw（r||s 64B）。")]
    public string? SignatureFormat { get; init; }

    [ToolParam("SM2 用户标识，默认 1234567812345678。")]
    public string? UserId { get; init; }

    [ToolParam("user_id 编码格式：utf8（默认）或 hex。")]
    public string? UserIdEncoding { get; init; }

    [ToolParam("SM2 密文顺序：C1C3C2（GM/T 默认）或 C1C2C3。")]
    public string? CipherOrder { get; init; }

    [ToolParam("sm2_encrypt 时是否输出 ASN.1 DER 格式密文（兼容 OpenSSL，默认 false）。")]
    public bool? Asn1Der { get; init; }

    [ToolParam("SM4 分组模式：ecb、cbc（默认）、gcm。")]
    public string? Mode { get; init; }

    [ToolParam("SM4 16 字节密钥（默认自动识别 32 位 hex 或 UTF-8）。")]
    public string? Key { get; init; }

    [ToolParam("SM4 密钥编码格式：hex、base64、utf8。")]
    public string? KeyEncoding { get; init; }

    [ToolParam("SM4-CBC 16 字节 IV。")]
    public string? Iv { get; init; }

    [ToolParam("SM4-GCM 12 字节 nonce。")]
    public string? Nonce { get; init; }

    [ToolParam("IV/nonce 编码格式：hex、base64、utf8。")]
    public string? IvEncoding { get; init; }

    [ToolParam("SM4-GCM 附加认证数据 AAD。")]
    public string? Aad { get; init; }

    [ToolParam("AAD 编码格式：utf8（默认）、hex、base64。")]
    public string? AadEncoding { get; init; }

    [ToolParam("SM4-GCM 16 字节认证标签（解密时可选，也可拼接在密文末尾）。")]
    public string? Tag { get; init; }

    [ToolParam("tag 编码格式：hex（默认）、base64。")]
    public string? TagEncoding { get; init; }

    [ToolParam("SM4 ECB/CBC 填充模式：pkcs7（默认）或 none。")]
    public string? Padding { get; init; }
}
