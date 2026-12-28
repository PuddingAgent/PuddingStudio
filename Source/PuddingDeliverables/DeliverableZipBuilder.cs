using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using static PuddingDeliverables.DeliverableLimits;

namespace PuddingDeliverables;

/// <summary>The caller authorizes each entry and rechecks its handle when opening it.</summary>
public interface IDeliverableArchiveEntrySource
{
    string EntryName { get; }
    long Length { get; }
    ValueTask<Stream> OpenReadAsync(CancellationToken ct);
}

public static partial class DeliverableZipBuilder
{
    public static async Task WriteAsync(Stream output, IEnumerable<IDeliverableArchiveEntrySource> sources,
        CancellationToken ct = default)
    {
        var entries = Plan(sources, ct);
        // ZipArchive can write synchronously on entry close even when opened asynchronously.
        // Keep these writes local and await the caller's stream after every chunk, entry and directory.
        using var pending = new ZipOutputBuffer(output);
        var buffer = new byte[64 * 1024];
        using (var zip = new ZipArchive(pending, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (var (name, source, length) in entries)
            {
                ct.ThrowIfCancellationRequested();
                await using var input = await source.OpenReadAsync(ct);
                using (var target = zip.CreateEntry(name, CompressionLevel.Fastest).Open())
                {
                    // Reject changes since preflight before copying beyond the reservation.
                    long remaining = length;
                    int count;
                    while ((count = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        if (count > remaining) throw new DeliverableLimitException("文件超出预检大小，请刷新后重试");
                        target.Write(buffer, 0, count);
                        await pending.DrainAsync(ct);
                        remaining -= count;
                    }
                    if (remaining != 0) throw new EndOfStreamException("文件已变化，请刷新后重试");
                }
                await pending.DrainAsync(ct);
            }
        }
        await pending.DrainAsync(ct);
    }

    private sealed class ZipOutputBuffer(Stream destination) : Stream
    {
        // Includes the central directory (500 names of <=240 UTF-16 code units plus ZIP headers).
        private readonly byte[] _buffer = new byte[512 * 1024];
        private int _used;

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            if (_used == 0) return;
            await destination.WriteAsync(_buffer.AsMemory(0, _used), ct);
            _used = 0;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!buffer.TryCopyTo(_buffer.AsSpan(_used))) throw new DeliverableLimitException("压缩包目录过大");
            _used += buffer.Length;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static List<(string, IDeliverableArchiveEntrySource, long)> Plan(
        IEnumerable<IDeliverableArchiveEntrySource> sources, CancellationToken ct)
    {
        var entries = new List<(string, IDeliverableArchiveEntrySource, long)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = MaxArchiveTotalBytes;
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var name = source.EntryName.Replace('\\', '/');
            if (name.Length >= 3 && char.IsAsciiLetter(name[0]) && name[1..3] == ":/") name = name[2..];
            name = name.TrimStart('/');
            var segments = name.Split('/');
            if (segments.Any(s => s.Equals(".git", StringComparison.OrdinalIgnoreCase))) continue;
            if (segments.Length - 1 > MaxArchiveDepth || entries.Count >= MaxArchiveEntries)
                throw new DeliverableLimitException("打包层级或文件数量超限，请分批下载");
            if (segments.Any(s => s.Length == 0 || s.EndsWith('.') || s.EndsWith(' ') ||
                s.Any(char.IsControl) || s.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0 || DeviceName().IsMatch(s)))
                throw new InvalidDataException("压缩包内文件名无效");
            var length = source.Length;
            if (length < 0 || length > remaining || length > MaxDownloadBytes)
                throw new DeliverableLimitException("打包文件过大，请分批下载");
            remaining -= length;

            var ext = Path.GetExtension(name);
            var unique = name;
            for (var i = 2; !used.Add(unique); i++) unique = $"{name[..^ext.Length]} ({i}){ext}";
            if (unique.Length > 240) throw new DeliverableLimitException("压缩包内文件名过长");
            entries.Add((unique, source, length));
        }
        return entries;
    }

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
}
