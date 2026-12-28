using System.IO.Compression;
using static PuddingDeliverables.DeliverableLimits;

namespace PuddingDeliverables;

public sealed record ZipPreviewEntry(string Name, long Size, long CompressedSize);

public sealed record DeliverableZipPreview(int TotalEntries, IReadOnlyList<ZipPreviewEntry> Entries)
{
    public bool Truncated => TotalEntries > Entries.Count;

    // Names are untrusted display data only. Never open an entry or turn a name into a local path.
    public static DeliverableZipPreview Read(Stream source, CancellationToken ct = default)
    {
        if (!source.CanSeek) throw new NotSupportedException();
        ct.ThrowIfCancellationRequested();
        // Entries materializes the central directory before Count is available. Limit actual metadata
        // reads (including the end-record search), independently of declared sizes and entry counts.
        using var metadata = new MetadataStream(source, ct);
        using var archive = new ZipArchive(metadata, ZipArchiveMode.Read, leaveOpen: true);
        var entries = archive.Entries;
        if (entries.Count > MaxZipPreviewEntries)
            throw new DeliverableLimitException("压缩包条目超过 5000 个，请下载后查看");
        var result = new List<ZipPreviewEntry>(Math.Min(entries.Count, MaxZipDisplayedEntries));
        foreach (var entry in entries.Take(MaxZipDisplayedEntries))
        {
            ct.ThrowIfCancellationRequested();
            result.Add(new(entry.FullName, entry.Length, entry.CompressedLength));
        }
        return new(entries.Count, result);
    }

    private sealed class MetadataStream(Stream source, CancellationToken ct) : Stream
    {
        private int _remaining = MaxZipMetadataBytes;

        public override int Read(Span<byte> buffer)
        {
            ct.ThrowIfCancellationRequested();
            var read = source.Read(buffer[..Math.Min(buffer.Length, _remaining + 1)]);
            _remaining -= read;
            if (_remaining < 0) throw new DeliverableLimitException("压缩包目录过大，请下载后查看");
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => true;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
