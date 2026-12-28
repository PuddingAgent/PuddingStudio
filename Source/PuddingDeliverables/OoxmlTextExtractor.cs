using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Xml;
using static PuddingDeliverables.DeliverableLimits;

namespace PuddingDeliverables;

public sealed record OoxmlPreview(string Content, bool Truncated);

/// <summary>Reads only text-bearing package parts. Never follows external relationships.</summary>
public sealed partial class OoxmlTextExtractor
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly CancellationToken _ct;
    private readonly StringBuilder _output = new();
    private int _remaining = MaxOoxmlUncompressedBytes;
    private bool _truncated;
    private bool _full;

    private OoxmlTextExtractor(CancellationToken ct) => _ct = ct;

    public static OoxmlPreview Extract(Stream stream, string fileName, CancellationToken ct = default)
    {
        var reader = new OoxmlTextExtractor(ct);
        reader.CheckTime();
        if (stream.Length > MaxOoxmlFileBytes) throw new DeliverableLimitException("文档超过 16 MiB 预览上限");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > MaxOoxmlEntries) throw new DeliverableLimitException("文档内部文件过多");
        reader.CheckTime();
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".docx":
                reader.ReadPart(archive.GetEntry("word/document.xml"), xml => reader.ReadParagraphs(xml, word: true));
                break;
            case ".pptx":
                var slides = NumberedParts(archive, "ppt/slides/slide");
                if (slides.Length > 100) reader._truncated = true;
                foreach (var (number, entry) in slides.Take(100))
                {
                    reader.AppendBlock($"## 第 {number} 页\n\n");
                    reader.ReadPart(entry, xml => reader.ReadParagraphs(xml, word: false));
                }
                break;
            case ".xlsx":
                reader.ReadWorkbook(archive);
                break;
            default: throw new InvalidDataException();
        }
        reader.CheckTime();
        return new(reader._output.ToString(), reader._truncated);
    }

    private static (int Number, ZipArchiveEntry Entry)[] NumberedParts(ZipArchive archive, string prefix)
    {
        var parts = new List<(int Number, ZipArchiveEntry Entry)>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".xml", StringComparison.Ordinal)) continue;
            var digits = name.AsSpan(prefix.Length, name.Length - prefix.Length - 4);
            if (digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9') &&
                int.TryParse(digits, out var number) && number > 0) parts.Add((number, entry));
        }
        if (parts.Count == 0) throw new InvalidDataException();
        return parts.OrderBy(p => p.Number).ToArray();
    }

    private void CheckTime()
    {
        _ct.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(_start) >= OoxmlTimeout)
            throw new DeliverableLimitException("文档解析超时，请下载后本地查看");
    }

    private void ReadPart(ZipArchiveEntry? entry, Action<XmlReader> parse)
    {
        CheckTime();
        if (entry is null) throw new InvalidDataException();
        if (entry.Length > MaxOoxmlEntryBytes || entry.Length > _remaining) throw TooLarge();
        using var raw = entry.Open();
        using var bounded = new BoundedReadStream(raw, this);
        using var xml = XmlReader.Create(bounded, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxOoxmlEntryBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        parse(xml);
        // Even when the display is truncated, enforce budgets on the entire selected part.
        while (Next(xml)) { }
        if (bounded.BytesRead != entry.Length) throw new InvalidDataException();
    }

    private bool Next(XmlReader xml)
    {
        CheckTime();
        if (xml.Depth > 128) throw new InvalidDataException();
        return xml.Read();
    }

    private static DeliverableLimitException TooLarge() => new("文档内部数据过大，请下载后本地查看");

    private sealed class BoundedReadStream(Stream source, OoxmlTextExtractor owner) : Stream
    {
        public int BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            owner.CheckTime();
            var limit = Math.Min(MaxOoxmlEntryBytes - BytesRead, owner._remaining);
            var n = source.Read(buffer[..Math.Min(buffer.Length, limit + 1)]);
            if (n > limit) throw TooLarge();
            BytesRead += n;
            owner._remaining -= n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private void AppendBlock(string block)
    {
        if (_full || block.Length > MaxOoxmlCharacters - _output.Length)
        {
            _full = _truncated = true;
            return;
        }
        _output.Append(block);
    }

    // Do not turn untrusted document text into active Markdown links, images or HTML.
    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("<", "&lt;")
        .Replace("[", "\\[").Replace("|", "\\|").Replace("*", "\\*").Replace("`", "\\`");

    private void AppendRow(List<string> cells, bool first)
    {
        if (cells.Count == 0 || _full) return;
        var row = new StringBuilder("|");
        foreach (var cell in cells)
        {
            if (cell.Length > MaxOoxmlCharacters - row.Length - _output.Length)
            {
                _full = _truncated = true;
                return;
            }
            row.Append(' ').Append(Escape(cell).ReplaceLineEndings(" ")).Append(" |");
        }
        row.Append('\n');
        if (first) row.Append('|').AppendJoin("", Enumerable.Repeat(" --- |", cells.Count)).Append('\n');
        AppendBlock(row.ToString());
    }

    private void ReadParagraphs(XmlReader xml, bool word)
    {
        var first = true;
        List<string>? cells = null;
        var cell = new StringBuilder();
        var paragraph = new StringBuilder();
        var heading = "";
        while (Next(xml) && !_full)
        {
            if (xml.NodeType == XmlNodeType.Element && !xml.IsEmptyElement)
            {
                switch (xml.LocalName)
                {
                    case "tbl" when word: first = true; break;
                    case "tr" when word: cells = []; break;
                    case "tc" when word: cell.Clear(); break;
                    case "p": heading = ""; paragraph.Clear(); break;
                    case "t": paragraph.Append(xml.ReadString()); break;
                }
            }
            if (xml.NodeType == XmlNodeType.Element)
            {
                switch (xml.LocalName)
                {
                    case "pStyle" when word:
                        var style = xml.GetAttribute("w:val") ?? xml.GetAttribute("val", xml.NamespaceURI);
                        heading = style switch { "Heading1" => "# ", "Heading2" => "## ", "Heading3" => "### ", _ => "" };
                        break;
                    case "tab": paragraph.Append('\t'); break;
                    case "br": paragraph.Append('\n'); break;
                }
            }
            if (xml.NodeType != XmlNodeType.EndElement) continue;
            switch (xml.LocalName)
            {
                case "p" when paragraph.Length > 0:
                    if (cells is null) AppendBlock(heading + Escape(paragraph.ToString()) + "\n\n");
                    else cell.Append(paragraph).Append(' ');
                    break;
                case "tc" when cells != null: cells.Add(cell.ToString().TrimEnd()); break;
                case "tr" when cells != null:
                    AppendRow(cells, first);
                    first = false;
                    cells = null;
                    break;
                case "tbl" when word: AppendBlock("\n"); break;
            }
        }
    }
}
