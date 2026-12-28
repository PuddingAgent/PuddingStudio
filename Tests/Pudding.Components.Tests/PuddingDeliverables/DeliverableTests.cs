using System.IO.Compression;
using System.Text;
using Pudding.Components.Tests;
using PuddingDeliverables;

namespace PuddingDeliverablesTests;

[TestClass, TestCategory("Component.PuddingDeliverables")]
public sealed class DeliverableTests
{
    [TestMethod]
    public void ProductionBoundary() => ComponentAssemblySettings.VerifyComponent("PuddingDeliverables");

    [TestMethod]
    public void ExtractLinksCodeBarePathsAndExternalWithoutFencesOrUnsafeSchemes()
    {
        var paths = DeliverablePathExtractor.Extract("""
            [报告](.work/报告%20final.docx#p) [路径](out/) `src/abc.cs` D:\my documents\a.pdf，表.xlsx
            file:result/test.zip https://example.test/a?x=1#b [evil](javascript:bad) //host/x.md /admin/a.js
            ```
            secret.txt
            ```
            file:///C:/folder/doc.pptx 说明.json app.msi
            """).ToArray();
        CollectionAssert.AreEqual(new[] { ".work/报告 final.docx", "out/", "src/abc.cs", "D:/my documents/a.pdf",
            "表.xlsx", "result/test.zip", "https://example.test/a?x=1#b", "C:/folder/doc.pptx", "说明.json", "app.msi" },
            paths.Select(p => p.Path).ToArray());
        Assert.HasCount(1, paths.Where(p => p.IsExternal).ToArray());
    }

    [TestMethod]
    public void MediaSignaturesAndForbiddenTypes()
    {
        foreach (var ext in new[] { "html", "js", "css", "svg", "mjs", "xml", "swf", "xhtml", "exe" })
            Assert.IsFalse(DeliverableMediaCatalog.Classify("a." + ext).AllowInline);
        (string Name, byte[] Header)[] cases =
        [
            ("a.pdf", "%PDF-"u8.ToArray()), ("a.mp3", "ID3"u8.ToArray()), ("a.wav", "RIFF1234WAVE"u8.ToArray()),
            ("a.aac", [255, 241, 0, 0, 0, 0, 0]), ("a.flac", "fLaC"u8.ToArray()), ("a.ogg", "OggS"u8.ToArray()),
            ("a.mp4", "\0\0\0\u0014ftypisom"u8.ToArray()), ("a.m4a", "\0\0\0\u0014ftypM4A "u8.ToArray()),
            ("a.webm", [0x1a, 0x45, 0xdf, 0xa3, .. "webm"u8])
        ];
        foreach (var (name, header) in cases)
        {
            var media = DeliverableMediaCatalog.Classify(name);
            Assert.IsTrue(media.AllowInline);
            Assert.IsTrue(DeliverableMediaCatalog.MatchesMediaHeader(media.MimeType, header), name);
            Assert.IsFalse(DeliverableMediaCatalog.MatchesMediaHeader(media.MimeType, "<html>"u8));
        }
    }

    private sealed record ZipEntryFixture(string EntryName, long Length = 3) : IDeliverableArchiveEntrySource
    {
        public ValueTask<Stream> OpenReadAsync(CancellationToken ct) => ValueTask.FromResult<Stream>(new MemoryStream("中"u8.ToArray()));
    }

    private sealed class AsyncOnlyResponse(Stream output) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default) =>
            output.WriteAsync(bytes, ct);
    }

    [TestMethod]
    public async Task ZipSupportsAsyncOnlyNonSeekableHttpOutputAtMaximumEntryCount()
    {
        using var output = new MemoryStream();
        await using var response = new AsyncOnlyResponse(output);
        var entries = Enumerable.Range(0, 500).Select(i => new ZipEntryFixture(new string('中', 237) + i.ToString("D3")));
        await DeliverableZipBuilder.WriteAsync(response, entries);
        using var archive = new ZipArchive(output, ZipArchiveMode.Read);
        Assert.HasCount(500, archive.Entries);
        Assert.AreEqual(3L, archive.Entries[499].Length);
    }

    [TestMethod]
    public async Task ZipRoundTripsUnicodeDeduplicatesAndSkipsGit()
    {
        using var output = new MemoryStream();
        await DeliverableZipBuilder.WriteAsync(output,
            [new ZipEntryFixture(@"C:\报告\一.txt"), new ZipEntryFixture("/报告/一.txt"), new ZipEntryFixture(".git/config")]);
        using var zip = new ZipArchive(output, ZipArchiveMode.Read);
        Assert.HasCount(2, zip.Entries);
        Assert.IsNotNull(zip.GetEntry("报告/一.txt"));
        using var reader = new StreamReader(zip.GetEntry("报告/一 (2).txt")!.Open(), Encoding.UTF8);
        Assert.AreEqual("中", await reader.ReadToEndAsync());
    }

    [TestMethod]
    public async Task ZipRejectsTraversalOversizeAndFileGrowth()
    {
        using var output = new MemoryStream();
        foreach (var path in new[] { "../x", "a/../x", @"..\x", "a/.. /x", "f:stream", "NUL.txt" })
            await Assert.ThrowsAsync<InvalidDataException>(() => DeliverableZipBuilder.WriteAsync(output, [new ZipEntryFixture(path)]));
        foreach (var sources in new[] { Enumerable.Repeat(new ZipEntryFixture("x"), 501),
            [new ZipEntryFixture("1/2/3/4/5/6/7/8/9/x")], [new ZipEntryFixture("x", DeliverableLimits.MaxArchiveTotalBytes), new ZipEntryFixture("y")] })
            await Assert.ThrowsAsync<DeliverableLimitException>(() => DeliverableZipBuilder.WriteAsync(output, sources));
        Assert.AreEqual(0L, output.Length);
        await Assert.ThrowsAsync<DeliverableLimitException>(() => DeliverableZipBuilder.WriteAsync(output, [new ZipEntryFixture("x", 2)]));
    }
}
