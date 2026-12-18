using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCrypto;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool(
    id: "crypto_hash",
    name: "Cryptographic hash, HMAC, KDF, and hash identifier",
    description: "密码学摘要、HMAC、密钥派生与哈希识别。支持动作 action: hash（md5/sha1/sha256/sha384/sha512/sha3-256/sm3，支持文本或 ≤64 MiB 流式文件）、hmac（同上算法）、pbkdf2（hmac_sha256/hmac_sm3）、hkdf（sha256/sm3）、identify（识别哈希候选算法与置信度）。",
    category: ToolCategory.Security,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 31,
    CatalogPath = "运维与安全/密码学/摘要",
    ShortDescription = "哈希/摘要")]
public sealed class CryptoHashTool : PuddingToolBase<CryptoHashArgs>
{
    internal static readonly string[] SupportedActions = ["hash", "hmac", "pbkdf2", "hkdf", "identify"];

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        CryptoHashArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var action = args.Action?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action))
            return CryptoToolHelper.Fail(action, $"Missing required parameter 'action'. Supported: {string.Join(", ", SupportedActions)}.");

        try
        {
            return action switch
            {
                "hash" => await HandleHashAsync(args, context, ct).ConfigureAwait(false),
                "hmac" => HandleHmac(args),
                "pbkdf2" => HandlePbkdf2(args),
                "hkdf" => HandleHkdf(args),
                "identify" => HandleIdentify(args),
                _ => CryptoToolHelper.Fail(action, $"Unknown action '{args.Action}'. Supported: {string.Join(", ", SupportedActions)}."),
            };
        }
        catch (Exception ex)
        {
            return CryptoToolHelper.Fail(action, ex.Message);
        }
    }

    private static async Task<ToolExecutionResult> HandleHashAsync(
        CryptoHashArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.Algorithm))
            return CryptoToolHelper.Fail("hash", "Missing required parameter 'algorithm'.");

        byte[] digest;
        long sourceBytes;
        string sourceKind;

        if (!string.IsNullOrWhiteSpace(args.File))
        {
            var resolvedPath = CryptoToolHelper.ResolveFilePath(args.File, context);
            var info = new FileInfo(resolvedPath);
            sourceBytes = info.Length;
            sourceKind = "file";
            await using var stream = new FileStream(
                resolvedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                useAsync: true);
            digest = await DigestService.HashStreamAsync(args.Algorithm, stream, ct).ConfigureAwait(false);
        }
        else if (args.Input is not null)
        {
            var data = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
            sourceBytes = data.Length;
            sourceKind = "input";
            digest = DigestService.Hash(args.Algorithm, data);
        }
        else
        {
            return CryptoToolHelper.Fail("hash", "Missing required parameter 'input' or 'file'.");
        }

        return CryptoToolHelper.Ok("hash", new Dictionary<string, object?>
        {
            ["algorithm"] = args.Algorithm.Trim().ToLowerInvariant(),
            ["source"] = sourceKind,
            ["inputBytes"] = sourceBytes,
            ["hex"] = Convert.ToHexString(digest).ToLowerInvariant(),
            ["base64"] = Convert.ToBase64String(digest),
            ["bytes"] = digest.Length,
        });
    }

    private static ToolExecutionResult HandleHmac(CryptoHashArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Algorithm))
            return CryptoToolHelper.Fail("hmac", "Missing required parameter 'algorithm'.");
        if (args.Key is null)
            return CryptoToolHelper.Fail("hmac", "Missing required parameter 'key'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("hmac", "Missing required parameter 'input'.");

        var keyBytes = CryptoToolHelper.DecodeInputBytes(args.Key, args.KeyEncoding ?? "utf8", "key");
        var dataBytes = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
        var mac = DigestService.Hmac(args.Algorithm, keyBytes, dataBytes);

        return CryptoToolHelper.Ok("hmac", new Dictionary<string, object?>
        {
            ["algorithm"] = args.Algorithm.Trim().ToLowerInvariant(),
            ["hex"] = Convert.ToHexString(mac).ToLowerInvariant(),
            ["base64"] = Convert.ToBase64String(mac),
            ["bytes"] = mac.Length,
        });
    }

    private static ToolExecutionResult HandlePbkdf2(CryptoHashArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Algorithm))
            return CryptoToolHelper.Fail("pbkdf2", "Missing required parameter 'algorithm' (hmac_sha256 or hmac_sm3).");
        if (args.Password is null)
            return CryptoToolHelper.Fail("pbkdf2", "Missing required parameter 'password'.");
        if (args.Salt is null)
            return CryptoToolHelper.Fail("pbkdf2", "Missing required parameter 'salt'.");

        int iterations = args.Iterations ?? 100_000;
        int dkLen = args.DkLen ?? 32;

        var passwordBytes = CryptoToolHelper.DecodeInputBytes(args.Password, args.InputEncoding, "password");
        var saltBytes = CryptoToolHelper.DecodeInputBytes(args.Salt, args.SaltEncoding ?? "utf8", "salt");
        var dk = DigestService.Pbkdf2(args.Algorithm, passwordBytes, saltBytes, iterations, dkLen);

        return CryptoToolHelper.Ok("pbkdf2", new Dictionary<string, object?>
        {
            ["algorithm"] = args.Algorithm.Trim().ToLowerInvariant(),
            ["iterations"] = iterations,
            ["dkLen"] = dkLen,
            ["hex"] = Convert.ToHexString(dk).ToLowerInvariant(),
            ["base64"] = Convert.ToBase64String(dk),
            ["bytes"] = dk.Length,
        });
    }

    private static ToolExecutionResult HandleHkdf(CryptoHashArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Algorithm))
            return CryptoToolHelper.Fail("hkdf", "Missing required parameter 'algorithm' (sha256 or sm3).");
        if (args.Ikm is null)
            return CryptoToolHelper.Fail("hkdf", "Missing required parameter 'ikm'.");

        int length = args.Length ?? args.DkLen ?? 32;
        var ikmBytes = CryptoToolHelper.DecodeInputBytes(args.Ikm, args.InputEncoding, "ikm");
        var saltBytes = args.Salt is null ? null : CryptoToolHelper.DecodeInputBytes(args.Salt, args.SaltEncoding ?? "utf8", "salt");
        var infoBytes = args.Info is null ? null : CryptoToolHelper.DecodeInputBytes(args.Info, args.InfoEncoding ?? "utf8", "info");

        var okm = DigestService.Hkdf(args.Algorithm, ikmBytes, saltBytes, infoBytes, length);

        return CryptoToolHelper.Ok("hkdf", new Dictionary<string, object?>
        {
            ["algorithm"] = args.Algorithm.Trim().ToLowerInvariant(),
            ["length"] = length,
            ["hex"] = Convert.ToHexString(okm).ToLowerInvariant(),
            ["base64"] = Convert.ToBase64String(okm),
            ["bytes"] = okm.Length,
        });
    }

    private static ToolExecutionResult HandleIdentify(CryptoHashArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Input))
            return CryptoToolHelper.Fail("identify", "Missing required parameter 'input'.");

        CryptoToolHelper.ValidateTextSize(args.Input, "input");
        var result = DigestService.Identify(args.Input);

        return CryptoToolHelper.Ok("identify", new Dictionary<string, object?>
        {
            ["detectedEncoding"] = result.DetectedEncoding,
            ["inputLength"] = result.InputLength,
            ["byteLength"] = result.ByteLength,
            ["candidates"] = result.Candidates,
        });
    }
}

public sealed record CryptoHashArgs
{
    [ToolParam("操作类型，可选值：hash、hmac、pbkdf2、hkdf、identify。")]
    public string? Action { get; init; }

    [ToolParam("算法名称：hash/hmac 支持 md5/sha1/sha256/sha384/sha512/sha3-256/sm3；pbkdf2 支持 hmac_sha256/hmac_sm3；hkdf 支持 sha256/sm3。")]
    public string? Algorithm { get; init; }

    [ToolParam("输入数据（≤1 MiB）。")]
    public string? Input { get; init; }

    [ToolParam("hash 操作的文件路径（≤64 MiB，流式计算）。")]
    public string? File { get; init; }

    [ToolParam("input/password/ikm 的编码格式，可选 utf8（默认）、hex、base64、base64url。")]
    public string? InputEncoding { get; init; }

    [ToolParam("hmac 密钥。")]
    public string? Key { get; init; }

    [ToolParam("hmac 密钥编码格式，可选 utf8（默认）、hex、base64、base64url。")]
    public string? KeyEncoding { get; init; }

    [ToolParam("pbkdf2 口令。")]
    public string? Password { get; init; }

    [ToolParam("pbkdf2 或 hkdf 的盐值。")]
    public string? Salt { get; init; }

    [ToolParam("salt 编码格式，可选 utf8（默认）、hex、base64、base64url。")]
    public string? SaltEncoding { get; init; }

    [ToolParam("pbkdf2 迭代次数（默认 100000）。")]
    public int? Iterations { get; init; }

    [ToolParam("pbkdf2 输出密钥字节长度（默认 32）。")]
    public int? DkLen { get; init; }

    [ToolParam("hkdf 原始密钥材料 IKM。")]
    public string? Ikm { get; init; }

    [ToolParam("hkdf 上下文信息 info。")]
    public string? Info { get; init; }

    [ToolParam("info 编码格式，可选 utf8（默认）、hex、base64、base64url。")]
    public string? InfoEncoding { get; init; }

    [ToolParam("hkdf 输出密钥字节长度（默认 32）。")]
    public int? Length { get; init; }
}
