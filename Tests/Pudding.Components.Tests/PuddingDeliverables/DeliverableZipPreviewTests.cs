using System.IO.Compression;
using PuddingDeliverables;

namespace PuddingDeliverablesTests;

[TestClass, TestCategory("Component.PuddingDeliverables")]
public sealed class DeliverableZipPreviewTests
{
    private static MemoryStream Archive(int count, int nameLength = 1)
    {
        var stream = new MemoryStream();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        for (var i = 0; i < count; i++) zip.CreateEntry(new string('z', nameLength) + i);
        return stream;
    }

    [TestMethod]
    public void ReadsOnlyMetadataEvenWithUnreadablePayload()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("报告/中文.txt").Open())
            entry.Write(new byte[1_000_000]);
        // Corrupt the local header. Opening the entry must fail, but its directory is intact.
        stream.GetBuffer()[0] = 0;
        var preview = DeliverableZipPreview.Read(stream);
        Assert.IsFalse(preview.Truncated);
        var file = preview.Entries.Single();
        Assert.AreEqual("报告/中文.txt", file.Name);
        Assert.AreEqual(1_000_000L, file.Size);
        Assert.IsLessThan(2000L, file.CompressedSize);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        Assert.Throws<InvalidDataException>(() => archive.Entries.Single().Open());
    }

    [TestMethod]
    public void LimitsDisplayCountAndRejectsOversizedDirectories()
    {
        using var max = Archive(5000);
        var preview = DeliverableZipPreview.Read(max);
        Assert.AreEqual(5000, preview.TotalEntries);
        Assert.HasCount(200, preview.Entries);
        Assert.IsTrue(preview.Truncated);
        using var extra = Archive(5001);
        Assert.Throws<DeliverableLimitException>(() => DeliverableZipPreview.Read(extra));
        using var large = Archive(100, 45000);
        Assert.Throws<DeliverableLimitException>(() => DeliverableZipPreview.Read(large));
    }

    [TestMethod]
    public void EmptyCorruptAndCancelled()
    {
        using var empty = Archive(0);
        Assert.AreEqual(0, DeliverableZipPreview.Read(empty).TotalEntries);
        using var corrupt = new MemoryStream([1, 2, 3]);
        Assert.Throws<InvalidDataException>(() => DeliverableZipPreview.Read(corrupt));
        Assert.Throws<OperationCanceledException>(() => DeliverableZipPreview.Read(empty, new(true)));
    }
}
