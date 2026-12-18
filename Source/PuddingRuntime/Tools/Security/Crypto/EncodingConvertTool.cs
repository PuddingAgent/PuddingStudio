using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCrypto;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool(
    id: "encoding_convert",
    name: "Encoding converter and JWT decoder",
    description: "通用编码转换与非验签 JWT 解析。支持动作 action: encode（编码）、decode（解码）、jwt_decode（解析 JWT header/payload 为 JSON，不验签）。支持 scheme: hex、base64、base64url、base58、base58check、url、unicode_escape、html_entity。",
    category: ToolCategory.Security,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 30,
    CatalogPath = "运维与安全/密码学/编码",
    ShortDescription = "编码转换")]
public sealed class EncodingConvertTool : PuddingToolBase<EncodingConvertArgs>
{
    internal static readonly string[] SupportedActions = ["encode", "decode", "jwt_decode"];

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        EncodingConvertArgs args,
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
                "encode" => Task.FromResult(HandleEncode(args)),
                "decode" => Task.FromResult(HandleDecode(args)),
                "jwt_decode" => Task.FromResult(HandleJwtDecode(args)),
                _ => Task.FromResult(CryptoToolHelper.Fail(action, $"Unknown action '{args.Action}'. Supported: {string.Join(", ", SupportedActions)}.")),
            };
        }
        catch (Exception ex)
        {
            return Task.FromResult(CryptoToolHelper.Fail(action, ex.Message));
        }
    }

    private static ToolExecutionResult HandleEncode(EncodingConvertArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Scheme))
            return CryptoToolHelper.Fail("encode", "Missing required parameter 'scheme'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("encode", "Missing required parameter 'input'.");

        CryptoToolHelper.ValidateTextSize(args.Input, "input");

        byte? version = null;
        if (args.VersionByte.HasValue)
        {
            if (args.VersionByte.Value is < 0 or > 255)
                return CryptoToolHelper.Fail("encode", "Parameter 'version_byte' must be in range 0..255.");
            version = (byte)args.VersionByte.Value;
        }

        string encoded;
        int inputBytes;
        if (!string.IsNullOrWhiteSpace(args.InputEncoding) &&
            !args.InputEncoding.Equals("utf8", StringComparison.OrdinalIgnoreCase) &&
            !args.InputEncoding.Equals("text", StringComparison.OrdinalIgnoreCase))
        {
            var raw = CryptoToolHelper.DecodeInputBytes(args.Input, args.InputEncoding, "input");
            inputBytes = raw.Length;
            encoded = EncodingService.Encode(args.Scheme, raw, version);
        }
        else
        {
            inputBytes = System.Text.Encoding.UTF8.GetByteCount(args.Input);
            encoded = EncodingService.EncodeText(args.Scheme, args.Input, version);
        }

        return CryptoToolHelper.Ok("encode", new Dictionary<string, object?>
        {
            ["scheme"] = args.Scheme.Trim().ToLowerInvariant(),
            ["output"] = encoded,
            ["inputBytes"] = inputBytes,
            ["versionByte"] = version,
        });
    }

    private static ToolExecutionResult HandleDecode(EncodingConvertArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Scheme))
            return CryptoToolHelper.Fail("decode", "Missing required parameter 'scheme'.");
        if (args.Input is null)
            return CryptoToolHelper.Fail("decode", "Missing required parameter 'input'.");

        CryptoToolHelper.ValidateTextSize(args.Input, "input");
        var decoded = EncodingService.Decode(args.Scheme, args.Input);

        return CryptoToolHelper.Ok("decode", new Dictionary<string, object?>
        {
            ["scheme"] = args.Scheme.Trim().ToLowerInvariant(),
            ["text"] = decoded.Utf8Text,
            ["hex"] = Convert.ToHexString(decoded.Bytes).ToLowerInvariant(),
            ["base64"] = Convert.ToBase64String(decoded.Bytes),
            ["bytes"] = decoded.Bytes.Length,
            ["versionByte"] = decoded.VersionByte,
        });
    }

    private static ToolExecutionResult HandleJwtDecode(EncodingConvertArgs args)
    {
        var token = args.Token ?? args.Input;
        if (string.IsNullOrWhiteSpace(token))
            return CryptoToolHelper.Fail("jwt_decode", "Missing required parameter 'input' or 'token'.");

        CryptoToolHelper.ValidateTextSize(token, "token");
        var jwt = EncodingService.DecodeJwt(token);

        return CryptoToolHelper.Ok("jwt_decode", new Dictionary<string, object?>
        {
            ["header"] = jwt.Header,
            ["payload"] = jwt.Payload,
            ["signature"] = jwt.SignatureBase64Url,
            ["signatureVerified"] = jwt.SignatureVerified,
        });
    }
}

public sealed record EncodingConvertArgs
{
    [ToolParam("操作类型，可选值：encode、decode、jwt_decode。")]
    public string? Action { get; init; }

    [ToolParam("编码方案：hex、base64、base64url、base58、base58check、url、unicode_escape、html_entity。")]
    public string? Scheme { get; init; }

    [ToolParam("待处理文本（≤1 MiB）。")]
    public string? Input { get; init; }

    [ToolParam("encode 时的输入格式，可选 utf8（默认）、hex、base64、base64url。")]
    public string? InputEncoding { get; init; }

    [ToolParam("base58check 编码时可选版本字节（0..255）。")]
    public int? VersionByte { get; init; }

    [ToolParam("jwt_decode 时的 JWT 字符串（也可通过 input 传入）。")]
    public string? Token { get; init; }
}
