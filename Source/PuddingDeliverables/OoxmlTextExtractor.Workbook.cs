using System.IO.Compression;
using System.Text;
using System.Xml;

namespace PuddingDeliverables;

public sealed partial class OoxmlTextExtractor
{
    private void ReadWorkbook(ZipArchive archive)
    {
        var parts = NumberedParts(archive, "xl/worksheets/sheet");
        var shared = new List<string>();
        if (archive.GetEntry("xl/sharedStrings.xml") is { } strings)
            ReadPart(strings, xml =>
            {
                while (Next(xml))
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "si") shared.Add(ReadCell(xml, null));
            });

        // Resolve order and names from workbook relationships, but only within the exact part allowlist.
        var targets = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var relationships = archive.GetEntry("xl/_rels/workbook.xml.rels");
        if (relationships != null)
        {
            var byName = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var (_, entry) in parts) byName.TryAdd(entry.FullName, entry);
            ReadPart(relationships, xml =>
            {
                while (Next(xml))
                {
                    if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "Relationship" ||
                        xml.GetAttribute("TargetMode") == "External" ||
                        xml.GetAttribute("Id") is not { } id || xml.GetAttribute("Target") is not { } target) continue;
                    if (byName.TryGetValue(target.StartsWith('/') ? target[1..] : "xl/" + target, out var part))
                        targets[id] = part;
                }
            });
        }

        var sheets = new List<(string Name, ZipArchiveEntry Part)>();
        if (archive.GetEntry("xl/workbook.xml") is { } workbook)
            ReadPart(workbook, xml =>
            {
                while (Next(xml))
                {
                    if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "sheet") continue;
                    if (sheets.Count == 20) { _truncated = true; break; }
                    var id = xml.GetAttribute("r:id") ?? xml.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
                    if (id != null && targets.TryGetValue(id, out var part))
                        sheets.Add((xml.GetAttribute("name") ?? part.Name, part));
                    else if (relationships == null && sheets.Count < parts.Length)
                        sheets.Add((xml.GetAttribute("name") ?? parts[sheets.Count].Entry.Name, parts[sheets.Count].Entry));
                }
            });
        else
        {
            if (parts.Length > 20) _truncated = true;
            foreach (var (number, part) in parts.Take(20)) sheets.Add(($"Sheet{number}", part));
        }
        if (sheets.Count == 0) throw new InvalidDataException();
        foreach (var (name, part) in sheets)
        {
            AppendBlock($"## {Escape(name)}\n\n");
            ReadPart(part, xml => ReadSheet(xml, shared));
            AppendBlock("\n");
        }
    }

    private void ReadSheet(XmlReader xml, List<string> shared)
    {
        var rows = new List<List<string>>();
        var width = 0;
        while (Next(xml))
        {
            if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "row") continue;
            if (rows.Count == 200) { _truncated = true; break; }
            using var row = xml.ReadSubtree();
            var cells = new List<string>();
            while (Next(row))
            {
                if (row.NodeType != XmlNodeType.Element || row.LocalName != "c") continue;
                var column = 0;
                if (row.GetAttribute("r") is { } address)
                    foreach (var c in address)
                    {
                        if (!char.IsAsciiLetter(c) || column > 30) break;
                        column = column * 26 + char.ToUpperInvariant(c) - 'A' + 1;
                    }
                if (column > 30 || cells.Count >= 30) { _truncated = true; continue; }
                while (cells.Count < column - 1) cells.Add("");
                cells.Add(ReadCell(row, shared));
            }
            width = Math.Max(width, cells.Count);
            rows.Add(cells);
        }
        foreach (var row in rows)
        {
            while (row.Count < width) row.Add("");
            AppendRow(row, row == rows[0]);
        }
    }

    private string ReadCell(XmlReader xml, List<string>? shared)
    {
        var type = xml.GetAttribute("t");
        using var cell = xml.ReadSubtree();
        var value = new StringBuilder();
        while (Next(cell))
            if (cell.NodeType == XmlNodeType.Element && cell.LocalName is "t" or "v" && !cell.IsEmptyElement)
                value.Append(cell.ReadString());
        var text = value.ToString();
        if (shared != null && type == "s" && int.TryParse(text, out var index) && (uint)index < shared.Count)
            return shared[index];
        return type == "b" ? (text == "1" ? "TRUE" : "FALSE") : text;
    }
}
