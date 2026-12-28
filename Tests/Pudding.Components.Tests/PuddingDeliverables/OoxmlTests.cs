using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml;
using PuddingDeliverables;

namespace PuddingDeliverablesTests;

[TestClass, TestCategory("Component.PuddingDeliverables")]
public sealed class OoxmlTests
{
    private static MemoryStream Package(params (string Path, string Xml)[] parts)
    {
        var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var part in parts)
            {
                using var stream = archive.CreateEntry(part.Path).Open();
                stream.Write(Encoding.UTF8.GetBytes(part.Xml));
            }
        output.Position = 0;
        return output;
    }

    private const string Doc = "word/document.xml";

    [TestMethod]
    public void WordHeadingsTableAndWhitelist()
    {
        using var stream = Package((Doc, """
            <w:document xmlns:w="urn:w">
              <w:p><w:pStyle w:val="Heading2"/><w:r><w:t>标题</w:t><w:tab/><w:t>ok</w:t><w:br/><w:t>下一行</w:t></w:r></w:p>
              <w:tbl><w:tr><w:tc><w:p><w:t>列</w:t></w:p></w:tc></w:tr></w:tbl>
              <w:p><w:t>![link](x)</w:t></w:p>
            </w:document>
            """), ("word/media/huge", new string('x', 5_000_000)), ("../word/document.xml", "<bad>"));
        var result = OoxmlTextExtractor.Extract(stream, "demo.DOCX");
        Assert.Contains("## 标题\tok\n下一行", result.Content);
        Assert.Contains("| 列 |\n| --- |", result.Content);
        Assert.DoesNotContain("![link]", result.Content);
        Assert.IsFalse(result.Truncated);
        Assert.IsTrue(stream.CanRead);
    }

    [TestMethod]
    public void WorkbookUsesRelationshipsSharedStringsSparseCellsAndRowLimit()
    {
        using var stream = Package(
            ("xl/workbook.xml", """<book xmlns:r="urn:r"><sheet name="甲" r:id="a"/><sheet name="乙" r:id="b"/></book>"""),
            ("xl/_rels/workbook.xml.rels", """<r><Relationship Id="a" Target="/xl/worksheets/sheet2.xml"/><Relationship Id="b" Target="worksheets/sheet1.xml"/></r>"""),
            ("xl/sharedStrings.xml", "<sst><si><r><t>共享</t></r><r><t>值</t></r></si></sst>"),
            ("xl/worksheets/sheet2.xml", """<sheet><row><c t="s"><v>0</v></c><c r="C1"><v>12</v></c><c r="AE1"><v>skip</v></c></row></sheet>"""),
            ("xl/worksheets/sheet1.xml", "<sheet>" + string.Concat(Enumerable.Repeat("<row><c><is><t>abc</t></is></c></row>", 201)) + "</sheet>"));
        var result = OoxmlTextExtractor.Extract(stream, "test.xlsx");
        Assert.StartsWith("## 甲\n\n| 共享值 |  | 12 |", result.Content);
        Assert.Contains("## 乙", result.Content);
        Assert.DoesNotContain("skip", result.Content);
        Assert.AreEqual(200, result.Content.Split("abc").Length - 1);
        Assert.IsTrue(result.Truncated);
    }

    [TestMethod]
    public void SlidesSortedByNumberAndUntrustedPartsIgnored()
    {
        using var stream = Package(("ppt/slides/slide10.xml", "<p><t>十</t></p>"),
            ("ppt/slides/slide2.xml", "<p><t>二</t></p>"), ("ppt/slides/slide../x.xml", "<bad>"));
        var result = OoxmlTextExtractor.Extract(stream, "slides.pptx");
        Assert.AreEqual("## 第 2 页\n\n二\n\n## 第 10 页\n\n十\n\n", result.Content);
    }

    [TestMethod]
    public void RejectsDtdCorruptionMissingPartAndCancellation()
    {
        using var dtd = Package((Doc, "<!DOCTYPE doc [<!ENTITY x 'blocked'>]><doc>&x;</doc>"));
        Assert.Throws<XmlException>(() => OoxmlTextExtractor.Extract(dtd, "a.docx"));
        using var missing = Package(("word/other.xml", "<x/>"));
        Assert.Throws<InvalidDataException>(() => OoxmlTextExtractor.Extract(missing, "a.docx"));
        using var corrupt = new MemoryStream([1, 2, 3]);
        Assert.Throws<InvalidDataException>(() => OoxmlTextExtractor.Extract(corrupt, "a.docx"));
        Assert.Throws<OperationCanceledException>(() => OoxmlTextExtractor.Extract(dtd, "a.docx", new(true)));
    }

    [TestMethod]
    public void RejectsCountSourcePartAndTotalOverBudget()
    {
        using var many = Package(Enumerable.Range(0, 2001).Select(i => ($"x{i}", "")).ToArray());
        Assert.Throws<DeliverableLimitException>(() => OoxmlTextExtractor.Extract(many, "a.docx"));
        using var big = new MemoryStream(new byte[DeliverableLimits.MaxOoxmlFileBytes + 1]);
        Assert.Throws<DeliverableLimitException>(() => OoxmlTextExtractor.Extract(big, "a.docx"));
        using var bomb = Package((Doc, "<p>" + new string(' ', DeliverableLimits.MaxOoxmlEntryBytes) + "</p>"));
        Assert.Throws<DeliverableLimitException>(() => OoxmlTextExtractor.Extract(bomb, "a.docx"));
        var part = "<p>" + new string(' ', 3_000_000) + "</p>";
        using var total = Package(Enumerable.Range(1, 3).Select(i => ($"ppt/slides/slide{i}.xml", part)).ToArray());
        Assert.Throws<DeliverableLimitException>(() => OoxmlTextExtractor.Extract(total, "a.pptx"));
    }

    [TestMethod]
    public void RejectsForgedUncompressedLength()
    {
        using var bomb = Package((Doc, "<p>" + new string(' ', 5_000_000) + "</p>"));
        var data = bomb.GetBuffer().AsSpan(0, (int)bomb.Length);
        var central = data.LastIndexOf("PK\u0001\u0002"u8);
        BinaryPrimitives.WriteInt32LittleEndian(data[(central + 24)..], 128);
        try
        {
            OoxmlTextExtractor.Extract(bomb, "a.docx");
            Assert.Fail("Forged length was accepted");
        }
        catch (Exception ex) when (ex is DeliverableLimitException or InvalidDataException or XmlException) { }
    }

    [TestMethod]
    public void TruncatesOnlyAtBlockBoundaries()
    {
        using var stream = Package((Doc, "<doc><p><t>kept</t></p><p><t>" +
            new string('a', DeliverableLimits.MaxOoxmlCharacters) + "</t></p><p><t>end</t></p></doc>"));
        var result = OoxmlTextExtractor.Extract(stream, "a.docx");
        Assert.IsTrue(result.Truncated);
        Assert.AreEqual("kept\n\n", result.Content);
    }
}
