namespace PuddingDeliverables;

public sealed record DeliverableMedia(string Kind, string MimeType, string? Language = null)
{
    public bool AllowInline => Kind is "pdf" or "image" or "media";
    public bool IsText => Kind is "text" or "code" or "markdown";
    public bool Previewable => IsText || Kind is "image" or "office";
}

public static class DeliverableMediaCatalog
{
    public static DeliverableMedia Classify(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".md" or ".markdown" => new("markdown", "text/markdown"),
            ".txt" or ".log" => new("text", "text/plain"),
            ".csv" => new("text", "text/csv", "csv"),
            ".tsv" => new("text", "text/tab-separated-values", "tsv"),
            ".json" => new("code", "application/json", "json"),
            ".docx" => new("office", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
            ".xlsx" => new("office", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
            ".pptx" => new("office", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
            ".pdf" => new("pdf", "application/pdf"),
            ".png" => new("image", "image/png"),
            ".jpeg" or ".jpg" => new("image", "image/jpeg"),
            ".webp" => new("image", "image/webp"),
            ".gif" => new("image", "image/gif"),
            ".mp3" => new("media", "audio/mpeg"),
            ".wav" => new("media", "audio/wav"),
            ".ogg" => new("media", "audio/ogg"),
            ".m4a" => new("media", "audio/mp4"),
            ".aac" => new("media", "audio/aac"),
            ".flac" => new("media", "audio/flac"),
            ".mp4" => new("media", "video/mp4"),
            ".webm" => new("media", "video/webm"),
            ".zip" => new("archive", "application/zip"),
            ".7z" => new("archive", "application/x-7z-compressed"),
            ".rar" => new("archive", "application/vnd.rar"),
            ".gz" => new("archive", "application/gzip"),
            ".tar" => new("archive", "application/x-tar"),
            ".js" or ".mjs" or ".cjs" => new("code", "text/javascript", "javascript"),
            ".ts" or ".mts" or ".cts" => new("code", "text/plain", "typescript"),
            ".css" => new("code", "text/css", "css"),
            ".jsx" or ".tsx" or ".java" or ".go" or ".sql" or ".c" or ".cpp" or ".py" => new("code", "text/plain", ext[1..]),
            ".h" or ".hpp" or ".cc" => new("code", "text/plain", "cpp"),
            ".cs" => new("code", "text/plain", "csharp"),
            ".rs" => new("code", "text/plain", "rust"),
            ".sh" or ".bash" => new("code", "text/plain", "bash"),
            ".ps1" or ".psm1" => new("code", "text/plain", "powershell"),
            ".xml" or ".csproj" => new("code", "application/xml", "markup"),
            ".html" or ".htm" => new("code", "text/html", "markup"),
            ".yaml" or ".yml" => new("code", "application/yaml", "yaml"),
            ".svg" => new("binary", "image/svg+xml"),
            _ => new("binary", "application/octet-stream")
        };
    }

    // Images require an additional dimensions check by the caller.
    public static bool MatchesMediaHeader(string mime, ReadOnlySpan<byte> bytes) => mime switch
    {
        "application/pdf" => bytes.StartsWith("%PDF-"u8),
        "audio/mpeg" => bytes.StartsWith("ID3"u8) ||
            bytes.Length >= 4 && bytes[0] == 0xff && (bytes[1] & 0xe6) == 0xe2,
        "audio/wav" => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WAVE"u8),
        "audio/ogg" => bytes.StartsWith("OggS"u8),
        "audio/aac" => bytes.Length >= 7 && bytes[0] == 0xff && (bytes[1] & 0xf6) == 0xf0,
        "audio/flac" => bytes.StartsWith("fLaC"u8),
        "audio/mp4" or "video/mp4" => bytes.Length >= 12 && bytes[4..].StartsWith("ftyp"u8) &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes) is >= 12 and <= 4096,
        "video/webm" => bytes is [0x1a, 0x45, 0xdf, 0xa3, ..] && bytes.IndexOf("webm"u8) >= 0,
        _ => false
    };
}
