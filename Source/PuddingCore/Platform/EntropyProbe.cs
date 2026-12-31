using System.IO.Compression;
using System.Text;

namespace PuddingCode.Platform;

/// <summary>
/// 上下文熵探针：通过 gzip 压缩比近似文本的信息密度。
/// ratio = 原始 UTF-8 字节数 / gzip 压缩后字节数。下限 1.0。
/// 高度重复文本 ratio &gt;&gt; 1，高熵随机文本 ratio ≈ 1。
/// </summary>
public static class EntropyProbe
{
    public readonly record struct GzipMetrics(
        long RawUtf8Bytes,
        long GzipBytes,
        double GzipRatio);

    /// <summary>
    /// 计算文本的 gzip 压缩比。
    /// 空文本或 null 返回 1.0，不抛出异常。
    /// </summary>
    public static double ComputeGzipRatio(string? text) => Measure(text).GzipRatio;

    // Match AppendLine and the single gzip write exactly. Splitting the same byte sequence
    // across writes can change the reported compressed length on Windows.
    internal static double ComputeLineRatio(List<string> lines)
    {
        if (lines.Count == 0)
            return 1;

        var newline = Environment.NewLine;
        var size = checked(lines.Sum(line => Encoding.UTF8.GetByteCount(line))
            + lines.Count * Encoding.UTF8.GetByteCount(newline));
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var offset = 0;
            foreach (var line in lines)
            {
                offset += Encoding.UTF8.GetBytes(line, buffer.AsSpan(offset));
                offset += Encoding.UTF8.GetBytes(newline, buffer.AsSpan(offset));
            }
            return MeasureBytes(buffer.AsSpan(0, offset)).GzipRatio;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>
    /// Returns the raw UTF-8 and gzip byte counts together with the compression
    /// ratio. Metrics intentionally contain no payload text.
    /// </summary>
    public static GzipMetrics Measure(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return new GzipMetrics(0, 0, 1.0);

        return MeasureBytes(Encoding.UTF8.GetBytes(text));
    }

    private static GzipMetrics MeasureBytes(ReadOnlySpan<byte> originalBytes)
    {
        using var outputStream = new MemoryStream();
        using (var gzipStream = new GZipStream(outputStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzipStream.Write(originalBytes);
        }

        var compressedBytes = outputStream.Length;
        if (compressedBytes == 0)
            return new GzipMetrics(originalBytes.Length, 0, 1.0);

        var ratio = (double)originalBytes.Length / compressedBytes;
        return new GzipMetrics(
            originalBytes.Length,
            compressedBytes,
            Math.Max(1.0, ratio));
    }
}
