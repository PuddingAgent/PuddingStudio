using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PuddingPlatform.Security;
using PuddingPlatform.Services;
using PuddingDeliverables;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services;

public sealed partial class WorkspaceProjectBasePathTests
{
    [TestMethod]
    public async Task WorkspaceDownloadTickets_OnlyOneConcurrentAttachmentRedemption()
    {
        var path = Path.Combine(_dataPaths.WorkspaceRoot("default"), "file.bin");
        await File.WriteAllTextAsync(path, "payload");
        var (file, _) = await DeliverablePathResolver.OpenFileAsync(_dataPaths, _validator, "default", null, path, default);
        Assert.IsNotNull(file);
        await using var stream = file.Stream;
        using var tickets = new WorkspaceDownloadTickets();
        var ticket = tickets.Issue("reader", "v", "default", path, null, "attachment", file, false);
        Assert.IsNotNull(ticket);
        var contenders = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.Run(() => tickets.Redeem(new DefaultHttpContext(), "default", ticket))));
        var grant = contenders.Single(x => x != null)!;
        Assert.AreEqual("reader", grant.Actor);
        Assert.IsTrue(grant.Matches(file));
        Assert.IsFalse(grant.Matches(file with { FullPath = path + ".other" }));
    }

    [TestMethod]
    public async Task WorkspaceFileApiController_ExtendedPreviewPreservesOldClientsAndValidatesMedia()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var root = _dataPaths.WorkspaceRoot("default");
        var path = Path.Combine(root, "report.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var entry = zip.CreateEntry("中文/说明.txt").Open()) entry.Write(new byte[1024]);
            for (var i = 0; i < 200; i++) zip.CreateEntry($"item{i}");
        }
        async Task<JsonElement> Preview(string name, int status, bool extended = true)
        {
            var controller = Files(db);
            var result = await controller.Preview("default", Path.Combine(root, name), _dataPaths, default, extended) as ObjectResult;
            Assert.AreEqual(status, result?.StatusCode, name);
            return JsonSerializer.SerializeToElement(result!.Value, JsonSerializerOptions.Web);
        }

        Assert.IsTrue((await Preview("report.zip", 415, false)).GetProperty("downloadable").GetBoolean());
        var archive = await Preview("report.zip", 200);
        Assert.AreEqual("archive", archive.GetProperty("kind").GetString());
        Assert.IsTrue(archive.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(201, archive.GetProperty("totalEntries").GetInt32());
        var entries = archive.GetProperty("content");
        Assert.AreEqual(200, entries.GetArrayLength());
        Assert.AreEqual("中文/说明.txt", entries[0].GetProperty("name").GetString());
        Assert.AreEqual(1024L, entries[0].GetProperty("size").GetInt64());
        Assert.IsTrue(entries[0].TryGetProperty("compressedSize", out _));
        Assert.AreEqual(3, entries[0].EnumerateObject().Count());

        await File.WriteAllTextAsync(path, "bad zip");
        await Preview("report.zip", 415);
        await File.WriteAllTextAsync(Path.Combine(root, "fake.mp4"), "fake");
        await Preview("fake.mp4", 415);
        await File.WriteAllBytesAsync(Path.Combine(root, "song.mp3"), "ID3abc"u8.ToArray());
        await Preview("song.mp3", 415, false);
        var song = await Preview("song.mp3", 200);
        Assert.AreEqual("media", song.GetProperty("kind").GetString());
        Assert.AreEqual("audio", song.GetProperty("meta").GetProperty("mediaType").GetString());
        Assert.AreEqual("audio/mpeg", song.GetProperty("meta").GetProperty("mimeType").GetString());
        Assert.AreEqual(6L, song.GetProperty("meta").GetProperty("size").GetInt64());
        Assert.IsFalse(song.TryGetProperty("content", out _));
    }

    [TestMethod]
    public async Task WorkspaceFileApiController_ArchiveRejectsOutsideLinksLimitsAndConcurrentExportsBeforeWriting()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var root = _dataPaths.WorkspaceRoot("default");
        async Task Reject(string path, int status, string? rootId = null)
        {
            var controller = Files(db);
            var result = await controller.Archive("default", path, rootId, _dataPaths, default) as ObjectResult;
            Assert.AreEqual(status, result?.StatusCode, path);
            Assert.AreEqual(0L, controller.Response.Body.Length);
            Assert.IsFalse(controller.Response.Headers.ContainsKey("Content-Disposition"));
            Assert.DoesNotContain(_dataPaths.DataRoot, JsonSerializer.Serialize(result!.Value));
        }
        var folder = Directory.CreateDirectory(Path.Combine(root, "report"));
        await Reject("report", 404);
        await Reject("report", 409, "old-root");
        await Reject("../other", 400);
        await Reject(_projectsRoot, 400);
        await Reject("agents", 400);
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "first.txt"), "ok");
        CreateDirectoryLinkOrJunction(Path.Combine(folder.FullName, "escape"), _projectsRoot);
        await Reject("report/escape", 404);
        await Reject("report", 404);
        var big = Directory.CreateDirectory(Path.Combine(root, "big"));
        await using (var file = File.Create(Path.Combine(big.FullName, "large.bin")))
            file.SetLength(DeliverableLimits.MaxArchiveTotalBytes + 1L);
        await Reject("big", 413);
        var deep = Directory.CreateDirectory(Path.Combine(root, "deep/a/b/c/d/e/f/g/h/i"));
        await File.WriteAllTextAsync(Path.Combine(deep.FullName, "leaf.txt"), "x");
        await Reject("deep", 413);
        using var slot = TaskDeliverableArchiveService.TryAcquire("user-reader");
        Assert.IsNotNull(slot);
        await Reject("report", 429);
    }
}
