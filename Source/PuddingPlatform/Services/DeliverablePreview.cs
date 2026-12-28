using System.Buffers.Binary;
using System.Text;
using System.Xml;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingDeliverables;

namespace PuddingPlatform.Services;

internal sealed record PreviewFileMetadata(string FileName, long Size, DateTimeOffset LastModifiedUtc);

internal sealed record DeliverablePreviewResult(string? Kind, string? Content, string? Language = null,
    string? ErrorCode = null, string? Message = null, PreviewFileMetadata? Meta = null, bool Truncated = false,
    DeliverableZipPreview? Archive = null, DeliverableMedia? Media = null);

internal static partial class DeliverablePreview
{
    internal const int ImageLimit = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<DeliverablePreviewResult> ReadAsync(PuddingDataPaths paths, WorkspacePathValidator validator,
        string workspaceId, string? projectBasePath, string? path, CancellationToken ct,
        Func<string?>? environmentReader = null, bool extended = false, string? rootId = null)
    {
        var (file, error) = await DeliverablePathResolver.OpenFileAsync(paths, validator, workspaceId,
            projectBasePath, path, ct, rootId, environmentReader);
        if (file == null) return new(null, null, ErrorCode: error!.ErrorCode, Message: error.Message);
        await using var stream = file.Stream;
        var meta = new PreviewFileMetadata(file.DisplayName, file.Length, file.LastWriteTimeUtc);
        DeliverablePreviewResult Unsupported() => new(null, null, ErrorCode: DocumentPreviewErrorCodes.UnsupportedType,
            Message: "暂时无法预览该文件，请下载后在本地打开", Meta: meta);

        try
        {
            var media = DeliverableMediaCatalog.Classify(file.DisplayName);
            // Existing clients only understand text, images and Office. Preserve their 415 download card.
            if (extended && media.MimeType == "application/zip")
                return new(media.Kind, null, Meta: meta, Archive: DeliverableZipPreview.Read(stream, ct));
            if (extended && media.Kind == "media" && await InlineMimeAsync(file, ct) != null)
                return new(media.Kind, null, Meta: meta, Media: media);
            if (!media.Previewable) return Unsupported();
            if (media.Kind == "office")
            {
                var result = OoxmlTextExtractor.Extract(stream, file.DisplayName, ct);
                return new(media.Kind, result.Content, Meta: meta, Truncated: result.Truncated);
            }

            var limit = media.Kind == "image" ? ImageLimit : DocumentPreviewPathPolicy.MaxContentBytes;
            if (file.Length > limit)
                return new(null, null, ErrorCode: DocumentPreviewErrorCodes.TooLarge,
                    Message: $"文件超过 {limit / 1024 / 1024} MiB 预览上限");

            var bytes = new byte[file.Length];
            await stream.ReadExactlyAsync(bytes, ct);
            if (media.Kind == "image")
            {
                var header = InspectImage(bytes);
                if (header is null || header.Width is <= 0 or > VisionImageInspector.MaxImageEdgePixels ||
                    header.Height is <= 0 or > VisionImageInspector.MaxImageEdgePixels)
                    return Unsupported();
                return new(media.Kind, $"data:{header.MimeType};base64,{Convert.ToBase64String(bytes)}");
            }
            return new(media.Kind, DecodeText(bytes), media.Language);
        }
        catch (DeliverableLimitException ex)
        {
            return new(null, null, ErrorCode: DocumentPreviewErrorCodes.TooLarge, Message: ex.Message);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or InvalidDataException or XmlException or NotSupportedException)
        {
            return Unsupported();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(null, null, ErrorCode: DocumentPreviewErrorCodes.NotFound, Message: "文件无法读取，请刷新文件列表");
        }
    }

    internal static async Task<string?> InlineMimeAsync(ResolvedDeliverableFile file, CancellationToken ct)
    {
        var media = DeliverableMediaCatalog.Classify(file.DisplayName);
        if (!media.AllowInline) return null;
        var prefix = new byte[Math.Min(file.Length, media.Kind == "image" ? 512 * 1024 : 512)];
        await file.Stream.ReadExactlyAsync(prefix, ct);
        file.Stream.Position = 0;
        var matches = media.Kind == "image"
            ? InspectImage(prefix)?.MimeType == media.MimeType
            : DeliverableMediaCatalog.MatchesMediaHeader(media.MimeType, prefix);
        return matches ? media.MimeType : null;
    }

    internal static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Contains((byte)0)) throw new DecoderFallbackException();
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return Utf8.GetString(bytes);
    }

    private static ImageHeaderInfo? InspectImage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 13 && (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)))
            return new("image/gif", BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]));
        return VisionImageInspector.InspectPrefix(bytes);
    }
}
