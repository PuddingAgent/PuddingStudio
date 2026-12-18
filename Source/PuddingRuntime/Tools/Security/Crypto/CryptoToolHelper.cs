using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Tools;
using PuddingCrypto;

namespace PuddingRuntime.Tools.Security.Crypto;

internal static class CryptoToolHelper
{
    public const int MaxTextInputBytes = 1 * 1024 * 1024;
    public const long MaxFileInputBytes = 64L * 1024 * 1024;
    public const int MaxOutputBytes = 8 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static ToolExecutionResult Ok(string action, IDictionary<string, object?> fields)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = true,
            ["action"] = action,
        };

        foreach (var kv in fields)
            payload[kv.Key] = kv.Value;

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var byteLen = Encoding.UTF8.GetByteCount(json);
        if (byteLen <= MaxOutputBytes)
            return ToolExecutionResult.Ok(json);

        // Truncate overly large string fields while keeping valid JSON <= 8 KiB.
        var truncatedPayload = new Dictionary<string, object?>(payload, StringComparer.Ordinal)
        {
            ["truncated"] = true,
            ["originalBytes"] = byteLen,
        };

        foreach (var key in payload.Keys.ToArray())
        {
            if (key is "ok" or "action" or "truncated" or "originalBytes")
                continue;

            if (truncatedPayload[key] is string s && s.Length > 2048)
                truncatedPayload[key] = s[..2048] + "...[truncated]";
        }

        var candidate = JsonSerializer.Serialize(truncatedPayload, JsonOptions);
        if (Encoding.UTF8.GetByteCount(candidate) <= MaxOutputBytes)
            return ToolExecutionResult.Ok(candidate, ToolResultStatuses.Truncated);

        // Hard fallback: trim the serialized JSON into a guaranteed valid <= 8 KiB envelope.
        var maxPreviewChars = Math.Min(json.Length, 6000);
        var preview = json[..maxPreviewChars];
        while (maxPreviewChars > 256)
        {
            var envelope = JsonSerializer.Serialize(new
            {
                ok = true,
                action,
                truncated = true,
                originalBytes = byteLen,
                preview,
            }, JsonOptions);

            if (Encoding.UTF8.GetByteCount(envelope) <= MaxOutputBytes)
                return ToolExecutionResult.Ok(envelope, ToolResultStatuses.Truncated);

            maxPreviewChars -= 512;
            preview = json[..Math.Max(0, maxPreviewChars)];
        }

        var minimal = JsonSerializer.Serialize(new
        {
            ok = true,
            action,
            truncated = true,
            originalBytes = byteLen,
        }, JsonOptions);
        return ToolExecutionResult.Ok(minimal, ToolResultStatuses.Truncated);
    }

    public static ToolExecutionResult Fail(string? action, string error, int exitCode = 1)
    {
        var safeError = error.Length > 2048 ? error[..2048] + "...[truncated]" : error;
        var json = JsonSerializer.Serialize(new
        {
            ok = false,
            action = string.IsNullOrWhiteSpace(action) ? null : action.Trim(),
            error = safeError,
        }, JsonOptions);

        return ToolExecutionResult.Fail(json, exitCode) with { Output = json };
    }

    public static void ValidateTextSize(string? text, string paramName)
    {
        if (text is null)
            return;

        if (Encoding.UTF8.GetByteCount(text) > MaxTextInputBytes)
            throw new ArgumentException($"Parameter '{paramName}' exceeds maximum allowed size of 1 MiB ({MaxTextInputBytes} bytes).");
    }

    public static byte[] DecodeInputBytes(string input, string? inputEncoding, string paramName = "input")
    {
        ValidateTextSize(input, paramName);
        var enc = NormalizeEncoding(inputEncoding, defaultEncoding: "utf8");
        return enc switch
        {
            "utf8" or "text" => Encoding.UTF8.GetBytes(input),
            "hex" => EncodingService.DecodeHex(input),
            "base64" => Convert.FromBase64String(input.Trim()),
            "base64url" => EncodingService.DecodeBase64Url(input),
            _ => throw new ArgumentException($"Unsupported inputEncoding: '{inputEncoding}'. Supported: utf8, hex, base64, base64url."),
        };
    }

    public static byte[] DecodeKeyBytes(string value, string? encoding, string paramName)
    {
        ValidateTextSize(value, paramName);
        if (!string.IsNullOrWhiteSpace(encoding))
            return DecodeInputBytes(value, encoding, paramName);

        var trimmed = value.Trim();
        var hexNoPrefix = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (hexNoPrefix.Length > 0 && hexNoPrefix.Length % 2 == 0 && hexNoPrefix.All(Uri.IsHexDigit))
            return Convert.FromHexString(hexNoPrefix);

        return Encoding.UTF8.GetBytes(value);
    }

    public static string ResolveFilePath(string path, ToolExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path is required.");

        var resolved = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(context.WorkingDirectory ?? Environment.CurrentDirectory, path));

        if (!File.Exists(resolved))
            throw new FileNotFoundException($"File not found: '{path}'.", resolved);

        var info = new FileInfo(resolved);
        if (info.Length > MaxFileInputBytes)
            throw new ArgumentException($"File '{path}' exceeds maximum allowed size of 64 MiB ({MaxFileInputBytes} bytes).");

        return resolved;
    }

    public static string FormatBytes(byte[] bytes, string? outputFormat)
    {
        var fmt = NormalizeEncoding(outputFormat, defaultEncoding: "hex");
        return fmt switch
        {
            "hex" => Convert.ToHexString(bytes).ToLowerInvariant(),
            "base64" => Convert.ToBase64String(bytes),
            "base64url" => EncodingService.EncodeBase64Url(bytes),
            "utf8" or "text" => Encoding.UTF8.GetString(bytes),
            _ => throw new ArgumentException($"Unsupported outputFormat: '{outputFormat}'. Supported: hex, base64, base64url, utf8."),
        };
    }

    private static string NormalizeEncoding(string? encoding, string defaultEncoding)
    {
        if (string.IsNullOrWhiteSpace(encoding))
            return defaultEncoding;

        return encoding.Trim().ToLowerInvariant().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
    }
}
