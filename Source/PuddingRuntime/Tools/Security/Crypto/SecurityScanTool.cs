using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Tools.Security.Crypto;

[Tool("security_scan", "Local security checks",
    "只读检查工作目录内的 path 或 text（二选一）。secret_scan 查找私钥、令牌、口令，weak_crypto_scan 查找弱算法及固定 IV/密钥，" +
    "均支持目录递归，返回规则和行号，不返回原文。entropy 估算字节熵（非加密证明）。jwt_analyze 仅用 text 分析 JWT 风险，不验签。" +
    "文本最多 1 MiB，文件或目录累计 64 MiB，结果最多 8 KiB。", ToolCategory.Security, ToolPermissionLevel.Low,
    ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe, SortOrder = 29,
    CatalogPath = "运维与安全/安全检测", ShortDescription = "本地敏感信息、弱加密、熵和 JWT 检查")]
public sealed class SecurityScanTool : PuddingToolBase<SecurityScanArgs>
{
    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        SecurityScanArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var action = args.Action;
        if (action is not ("secret_scan" or "weak_crypto_scan" or "entropy" or "jwt_analyze"))
            return Inspection.Fail("", "unknown_action");
        if ((args.Text is null) == (args.Path is null) || (action == "jwt_analyze" && args.Text is null))
            return Inspection.Fail(action, "provide_text_or_path");
        if (args.Text != null && Encoding.UTF8.GetByteCount(args.Text) > Inspection.TextLimit)
            return Inspection.Fail(action, "text_too_large");

        try
        {
            if (action == "jwt_analyze")
                return AnalyzeJwt(args.Text!);
            var path = args.Path is null ? null : Inspection.LocalPath(args.Path, context);
            if (action == "entropy")
            {
                using Stream stream = path is null
                    ? new MemoryStream(Encoding.UTF8.GetBytes(args.Text!))
                    : Inspection.Open(path);
                return await EntropyAsync(stream, ct);
            }
            return await ScanAsync(action, args.Text, path, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Inspection.Error(action, ex);
        }
    }

    private static async Task<ToolExecutionResult> EntropyAsync(Stream input, CancellationToken ct)
    {
        var counts = new int[256];
        var buffer = new byte[32768];
        int total = 0, read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > Inspection.FileLimit)
                return Inspection.Fail("entropy", "file_too_large");
            foreach (byte b in buffer.AsSpan(0, read))
                counts[b]++;
        }
        var entropy = ScanRules.Shannon(counts, total);
        return Inspection.Ok(new
        {
            ok = true, action = "entropy", bytes = total, bits_per_byte = Math.Round(entropy, 5),
            assessment = total < 256 ? "insufficient_data" :
                entropy >= 7.5 ? "possibly_packed_or_encrypted" : "no_high_entropy_signal",
            truncated = false
        });
    }

    private static async Task<ToolExecutionResult> ScanAsync(
        string action, string? text, string? path, CancellationToken ct)
    {
        var rows = new InspectionRows<Finding>();
        int scanned = 0, skipped = 0;
        bool partial = false;
        if (text != null)
        {
            using var reader = new StringReader(text);
            await ScanLinesAsync(reader, null);
        }
        else
        {
            bool directory = Directory.Exists(path);
            var files = directory
                ? Directory.EnumerateFiles(path!, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false, MaxRecursionDepth = 32
                })
                : new[] { path! };
            long remaining = Inspection.FileLimit;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (scanned + skipped >= 4096 || remaining <= 0)
                {
                    partial = true;
                    break;
                }
                try
                {
                    using var stream = Inspection.Open(file);
                    if (stream.Length > remaining)
                    {
                        skipped++;
                        continue;
                    }
                    remaining -= stream.Length;
                    using var reader = new StreamReader(stream);
                    var name = directory ? Path.GetRelativePath(path!, file) : Path.GetFileName(file);
                    if (!await ScanLinesAsync(reader, name))
                        break;
                }
                catch (Exception ex) when (directory && ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    skipped++;
                }
            }
        }
        return Inspection.Ok(new
        {
            ok = true, action, scanned, skipped, findings = rows.Items,
            truncated = partial || skipped != 0 || rows.Truncated
        });

        async Task<bool> ScanLinesAsync(TextReader reader, string? name)
        {
            int lineNumber = 0;
            await foreach (var line in BoundedLinesAsync(reader, ct))
            {
                lineNumber++;
                if (line is null || line.Contains('\0'))
                {
                    skipped++;
                    return true;
                }
                foreach (var rule in ScanRules.Match(line, action == "secret_scan"))
                    if (!rows.Add(new Finding(name, lineNumber, rule)))
                        return false;
            }
            scanned++;
            return true;
        }
    }

    // ReadLineAsync could allocate an entire binary or minified file as a single line.
    private static async IAsyncEnumerable<string?> BoundedLinesAsync(
        TextReader reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new char[8192];
        var line = new StringBuilder();
        bool cr = false;
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (c == '\0' || (line.Length == Inspection.TextLimit && c is not ('\n' or '\r')))
                {
                    yield return null;
                    yield break;
                }
                if (c is '\n' or '\r')
                {
                    if (!cr || c != '\n')
                        yield return line.ToString();
                    line.Clear();
                }
                else
                    line.Append(c);
                cr = c == '\r';
            }
        }
        if (line.Length != 0)
            yield return line.ToString();
    }

    private static ToolExecutionResult AnalyzeJwt(string token)
    {
        const string action = "jwt_analyze";
        try
        {
            var parts = token.Trim().Split('.', 4);
            if (parts.Length != 3)
                throw new FormatException();
            using var header = JsonDocument.Parse(Decode(parts[0]));
            using var payload = JsonDocument.Parse(Decode(parts[1]));
            if (parts[2].Length > 0)
                _ = Decode(parts[2]);

            var alg = header.RootElement.GetProperty("alg").GetString();
            if (string.IsNullOrEmpty(alg) || !Regex.IsMatch(alg, @"\A[A-Za-z0-9-]{1,16}\z"))
                throw new FormatException();
            var issues = new List<string>();
            switch (alg.ToUpperInvariant())
            {
                case "NONE": issues.Add("alg_none"); break;
                case "HS1" or "RS1" or "SHA1" or "MD5" or "HSMD5": issues.Add("weak_alg"); break;
                case "HS256" or "HS384" or "HS512": issues.Add("check_shared_key_strength"); break;
                case "RS256" or "RS384" or "RS512" or "ES256" or "ES384" or "ES512"
                    or "PS256" or "PS384" or "PS512" or "EDDSA": break;
                default: issues.Add("unrecognized_alg"); break;
            }
            if (parts[2].Length == 0 && !alg.Equals("none", StringComparison.OrdinalIgnoreCase))
                issues.Add("missing_signature");
            bool? expired = null;
            if (payload.RootElement.TryGetProperty("exp", out var exp))
            {
                var seconds = exp.GetDouble();
                if (!double.IsFinite(seconds))
                    throw new FormatException();
                expired = seconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
                if (expired.Value)
                    issues.Add("expired");
            }
            else
                issues.Add("missing_exp");
            return Inspection.Ok(new { ok = true, action, alg, expired, verified = false, issues, truncated = false });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return Inspection.Fail(action, "invalid_jwt");
        }

        static byte[] Decode(string part)
        {
            if (part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new FormatException();
            return System.Buffers.Text.Base64Url.DecodeFromChars(part);
        }
    }

    private sealed record Finding(string? file, int line, string rule);
}

public sealed record SecurityScanArgs
{
    [ToolParam("secret_scan / weak_crypto_scan / entropy / jwt_analyze")]
    public string? Action { get; init; }
    [ToolParam("工作目录内的本地文件或扫描目录，与 text 二选一。")]
    public string? Path { get; init; }
    [ToolParam("待分析文本或 JWT，UTF-8 最多 1 MiB。")]
    public string? Text { get; init; }
}
