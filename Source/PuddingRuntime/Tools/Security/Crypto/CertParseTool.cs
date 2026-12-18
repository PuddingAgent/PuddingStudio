using System.Globalization;
using System.Text;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCrypto;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool(
    id: "cert_parse",
    name: "X.509 certificate, CSR, PKCS#12 metadata, ASN.1, offline chain and SM2 PKCS#7 signature verifier",
    description: "X.509 证书与 ASN.1 解析及本地证书链校验。支持动作 action: parse_cert（解析 PEM 多证书/DER/PKCS#7）、parse_csr（解析 CSR）、parse_pkcs12（仅返回 PKCS#12 元数据，永不导出私钥明文）、asn1_parse（DER/PEM 树状解析）、verify_chain（本地离线证书链校验，不联网取 AIA/CRL）、verify_pkcs7（单签名、无签名属性的 SM2 SignedData，依次验证标准、摘要直验和 CFCA 口径，返回过程值和至多 2 KiB 正文十六进制预览，不校验证书信任链）。",
    category: ToolCategory.Security,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 34,
    CatalogPath = "运维与安全/密码学/证书",
    ShortDescription = "X.509 证书解析")]
public sealed class CertParseTool : PuddingToolBase<CertParseArgs>
{
    internal static readonly string[] SupportedActions =
    [
        "parse_cert",
        "parse_csr",
        "parse_pkcs12",
        "asn1_parse",
        "verify_chain",
        "verify_pkcs7",
    ];

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        CertParseArgs args,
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
                "parse_cert" => Task.FromResult(HandleParseCert(args, context)),
                "parse_csr" => Task.FromResult(HandleParseCsr(args, context)),
                "parse_pkcs12" => Task.FromResult(HandleParsePkcs12(args, context)),
                "asn1_parse" => Task.FromResult(HandleAsn1Parse(args, context)),
                "verify_chain" => Task.FromResult(HandleVerifyChain(args, context)),
                "verify_pkcs7" => Task.FromResult(HandleVerifyPkcs7(args, context)),
                _ => Task.FromResult(CryptoToolHelper.Fail(action, $"Unknown action '{args.Action}'. Supported: {string.Join(", ", SupportedActions)}.")),
            };
        }
        catch (Exception ex)
        {
            return Task.FromResult(CryptoToolHelper.Fail(action, ex.Message));
        }
    }

    private static ToolExecutionResult HandleParseCert(CertParseArgs args, ToolExecutionContext context)
    {
        var bytes = ReadBinaryInput(args.Input, args.File, args.InputEncoding, context);
        var certs = X509Service.ParseCertificates(bytes);

        return CryptoToolHelper.Ok("parse_cert", new Dictionary<string, object?>
        {
            ["count"] = certs.Count,
            ["certificates"] = certs,
        });
    }

    private static ToolExecutionResult HandleParseCsr(CertParseArgs args, ToolExecutionContext context)
    {
        string inputOrPath = ResolveTextOrFilePath(args.Input, args.File, context);
        var csr = X509Service.ParseCsr(inputOrPath);

        return CryptoToolHelper.Ok("parse_csr", new Dictionary<string, object?>
        {
            ["subject"] = csr.Subject,
            ["publicKeyAlg"] = csr.PublicKeyAlg,
            ["publicKeyBits"] = csr.PublicKeyBits,
            ["signatureValid"] = csr.SignatureValid,
            ["san"] = csr.San,
            ["extensions"] = csr.Extensions,
            ["publicKeySha256Fingerprint"] = csr.PublicKeySha256Fingerprint,
        });
    }

    private static ToolExecutionResult HandleParsePkcs12(CertParseArgs args, ToolExecutionContext context)
    {
        var bytes = ReadBinaryInput(args.Input, args.File, args.InputEncoding ?? "base64", context);
        var result = X509Service.ParsePkcs12(bytes, args.Password);

        return CryptoToolHelper.Ok("parse_pkcs12", new Dictionary<string, object?>
        {
            ["entryCount"] = result.EntryCount,
            ["privateKeyExported"] = false,
            ["entries"] = result.Entries,
        });
    }

    private static ToolExecutionResult HandleAsn1Parse(CertParseArgs args, ToolExecutionContext context)
    {
        var bytes = ReadBinaryInput(args.Input, args.File, args.InputEncoding, context);
        int maxDepth = Math.Clamp(args.MaxDepth ?? 16, 1, 64);
        int maxNodes = Math.Clamp(args.MaxNodes ?? 256, 1, 2048);
        var tree = X509Service.ParseAsn1(bytes, maxDepth, maxNodes);

        return CryptoToolHelper.Ok("asn1_parse", new Dictionary<string, object?>
        {
            ["pemLabel"] = tree.PemLabel,
            ["totalBytes"] = tree.TotalBytes,
            ["nodeCount"] = tree.NodeCount,
            ["asn1Truncated"] = tree.Truncated,
            ["nodes"] = tree.Nodes,
        });
    }

    private static ToolExecutionResult HandleVerifyPkcs7(CertParseArgs args, ToolExecutionContext context)
    {
        if (args.Input is not null && !string.IsNullOrWhiteSpace(args.File))
            return CryptoToolHelper.Fail("verify_pkcs7", "Supply only one of input and file.");
        if (args.Content is not null && !string.IsNullOrWhiteSpace(args.ContentFile))
            return CryptoToolHelper.Fail("verify_pkcs7", "Supply only one of content and content_file.");

        var pkcs7 = ReadBinaryInput(args.Input, args.File, args.InputEncoding, context);
        // Preserve exact content bytes, including empty text and leading/trailing whitespace.
        var content = !string.IsNullOrWhiteSpace(args.ContentFile)
            ? File.ReadAllBytes(CryptoToolHelper.ResolveFilePath(args.ContentFile, context))
            : args.Content is null ? null : CryptoToolHelper.DecodeInputBytes(args.Content, args.ContentEncoding, "content");
        var userId = args.UserId is null ? null : CryptoToolHelper.DecodeInputBytes(args.UserId, "utf8", "user_id");
        var result = Pkcs7Verifier.Verify(pkcs7, content, userId);

        return CryptoToolHelper.Ok("verify_pkcs7", new Dictionary<string, object?>
        {
            ["valid"] = result.Valid,
            ["matchedMode"] = result.MatchedMode,
            ["attempts"] = result.Attempts,
            ["contentTypeOid"] = result.ContentTypeOid,
            ["digestAlgorithmOid"] = result.DigestAlgorithmOid,
            ["signatureAlgorithmOid"] = result.SignatureAlgorithmOid,
            ["signer"] = result.Signer,
            ["signatureHex"] = result.SignatureHex,
            ["detached"] = result.Detached,
            ["contentLength"] = result.ContentLength,
            ["contentHex"] = result.ContentHex,
            ["contentTruncated"] = result.ContentTruncated,
            ["sm3Hex"] = result.Sm3Hex,
            ["sm3Base64"] = result.Sm3Base64,
            ["sm3Base64AsciiHex"] = result.Sm3Base64AsciiHex,
            ["zaHex"] = result.ZaHex,
            ["rHex"] = result.RHex,
            ["sHex"] = result.SHex,
            ["tHex"] = result.THex,
            ["x1Hex"] = result.X1Hex,
            ["y1Hex"] = result.Y1Hex,
        });
    }

    private static ToolExecutionResult HandleVerifyChain(CertParseArgs args, ToolExecutionContext context)
    {
        var leafInput = !string.IsNullOrWhiteSpace(args.Leaf)
            ? ResolveSingleCertInput(args.Leaf, context)
            : ResolveTextOrFilePath(args.Input, args.File, context);

        var intermediates = args.Intermediates?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => ResolveSingleCertInput(s, context))
            .ToArray();

        var roots = args.Roots?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => ResolveSingleCertInput(s, context))
            .ToArray();

        DateTimeOffset? verificationTime = null;
        if (!string.IsNullOrWhiteSpace(args.VerificationTime))
        {
            if (!DateTimeOffset.TryParse(args.VerificationTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                return CryptoToolHelper.Fail("verify_chain", $"Invalid verification_time: '{args.VerificationTime}'.");
            verificationTime = parsed;
        }

        var result = X509Service.VerifyChain(leafInput, intermediates, roots, verificationTime);

        return CryptoToolHelper.Ok("verify_chain", new Dictionary<string, object?>
        {
            ["valid"] = result.Valid,
            ["offlineOnly"] = result.OfflineOnly,
            ["trustMode"] = result.TrustMode,
            ["chainLength"] = result.ChainLength,
            ["chain"] = result.Chain,
            ["statuses"] = result.Statuses,
        });
    }

    private static byte[] ReadBinaryInput(string? input, string? file, string? inputEncoding, ToolExecutionContext context)
    {
        if (!string.IsNullOrWhiteSpace(file))
        {
            var path = CryptoToolHelper.ResolveFilePath(file, context);
            return File.ReadAllBytes(path);
        }

        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Missing required parameter 'input' or 'file'.");

        CryptoToolHelper.ValidateTextSize(input, "input");
        var trimmed = input.Trim();
        if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
            return Encoding.ASCII.GetBytes(trimmed);

        if (!string.IsNullOrWhiteSpace(inputEncoding))
            return CryptoToolHelper.DecodeInputBytes(trimmed, inputEncoding, "input");

        var cleaned = trimmed.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);

        if (cleaned.Length % 2 == 0 && cleaned.All(Uri.IsHexDigit) && cleaned.StartsWith("30", StringComparison.OrdinalIgnoreCase))
            return Convert.FromHexString(cleaned);

        return Convert.FromBase64String(cleaned);
    }

    private static string ResolveTextOrFilePath(string? input, string? file, ToolExecutionContext context)
    {
        if (!string.IsNullOrWhiteSpace(file))
            return CryptoToolHelper.ResolveFilePath(file, context);

        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Missing required parameter 'input' or 'file'.");

        CryptoToolHelper.ValidateTextSize(input, "input");
        return input;
    }

    private static string ResolveSingleCertInput(string value, ToolExecutionContext context)
    {
        CryptoToolHelper.ValidateTextSize(value, "certificate");
        var trimmed = value.Trim();
        if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
            return trimmed;

        var candidate = Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(context.WorkingDirectory ?? Environment.CurrentDirectory, trimmed));

        if (File.Exists(candidate))
            return CryptoToolHelper.ResolveFilePath(candidate, context);

        return trimmed;
    }
}

public sealed record CertParseArgs
{
    [ToolParam("操作类型，可选值：parse_cert、parse_csr、parse_pkcs12、asn1_parse、verify_chain、verify_pkcs7。")]
    public string? Action { get; init; }

    [ToolParam("PEM/Base64/Hex 格式的证书、CSR、PKCS#12、PKCS#7 或 ASN.1 数据（≤1 MiB）。verify_pkcs7 支持 Base64 或 Hex，也可用 file 指定 BER/DER 文件。")]
    public string? Input { get; init; }

    [ToolParam("本地文件路径（≤64 MiB）。")]
    public string? File { get; init; }

    [ToolParam("二进制输入编码格式（可选 base64/hex/utf8，PEM 自动识别）。")]
    public string? InputEncoding { get; init; }

    [ToolParam("verify_pkcs7 的分离式正文（≤1 MiB），与 content_file 二选一。内嵌正文时省略两者。")]
    public string? Content { get; init; }

    [ToolParam("verify_pkcs7 的分离式正文文件路径（≤64 MiB），按原始字节读取。")]
    public string? ContentFile { get; init; }

    [ToolParam("content 的编码，默认 utf8，也支持 text、hex 和 base64。")]
    public string? ContentEncoding { get; init; }

    [ToolParam("verify_pkcs7 的 SM2 用户标识（UTF-8），默认 1234567812345678。摘要直验口径不使用此标识。")]
    public string? UserId { get; init; }

    [ToolParam("parse_pkcs12 时的口令（可选）。")]
    public string? Password { get; init; }

    [ToolParam("asn1_parse 最大递归深度（默认 16）。")]
    public int? MaxDepth { get; init; }

    [ToolParam("asn1_parse 最大节点数（默认 256）。")]
    public int? MaxNodes { get; init; }

    [ToolParam("verify_chain 时的终端证书（文件路径或 PEM 文本）。")]
    public string? Leaf { get; init; }

    [ToolParam("verify_chain 时的中间证书列表（文件路径或 PEM 文本）。")]
    public string[]? Intermediates { get; init; }

    [ToolParam("verify_chain 时的可选信任根证书列表（文件路径或 PEM 文本）。")]
    public string[]? Roots { get; init; }

    [ToolParam("verify_chain 时的可选校验时间（ISO-8601 UTC）。")]
    public string? VerificationTime { get; init; }
}
