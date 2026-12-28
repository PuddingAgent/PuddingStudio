using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingDeliverables;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingWorkspace.Contracts;

namespace PuddingPlatformTests.Services;

public sealed partial class WorkspaceProjectBasePathTests
{
    private WorkspaceFileApiController Files(PlatformDbContext db, IServiceProvider? services = null)
    {
        var controller = new WorkspaceFileApiController(db, NullLogger<WorkspaceFileApiController>.Instance, _validator);
        SetUser(controller, "reader");
        controller.Request.Method = HttpMethods.Get;
        if (services != null) controller.HttpContext.RequestServices = services;
        controller.Response.Body = new MemoryStream();
        return controller;
    }

    [TestMethod]
    [DataRow(null, 200, 0, 64)]
    [DataRow("bytes=0-15", 206, 0, 16)]
    [DataRow("bytes=32-", 206, 32, 32)]
    [DataRow("bytes=-5", 206, 59, 5)]
    [DataRow("bytes=70-80", 416, 0, 0)]
    public async Task Download_ExecutesMvcResultAndPreservesOriginalBytes(string? range, int status, int start, int length)
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        await using var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
        var controller = Files(db, services);
        if (range != null) controller.Request.Headers.Range = range;
        const string name = "交付 v1.zip";
        var path = Path.Combine(_dataPaths.WorkspaceRoot("default"), name);
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        await File.WriteAllBytesAsync(path, bytes);
        var result = await controller.Download("default", path, null, null, _dataPaths, default);
        Assert.IsInstanceOfType<FileStreamResult>(result);
        var stream = ((FileStreamResult)result).FileStream;
        Assert.IsInstanceOfType<FileStream>(stream);
        await result.ExecuteResultAsync(controller.ControllerContext);
        Assert.IsFalse(stream.CanRead);
        var response = controller.Response;
        Assert.AreEqual(status, response.StatusCode);
        Assert.AreEqual("bytes", response.Headers.AcceptRanges.ToString());
        Assert.AreEqual("application/octet-stream", response.ContentType);
        Assert.AreEqual("private, no-store", response.Headers.CacheControl.ToString());
        Assert.AreEqual("nosniff", response.Headers.XContentTypeOptions.ToString());
        Assert.IsNotNull(response.GetTypedHeaders().LastModified);
        var header = response.Headers.ContentDisposition.ToString();
        Assert.StartsWith("attachment; filename=", header);
        Assert.Contains("filename*=UTF-8''" + Uri.EscapeDataString(name), header);
        if (status == 206) Assert.AreEqual($"bytes {start}-{start + length - 1}/64", response.Headers.ContentRange.ToString());
        CollectionAssert.AreEqual(bytes.Skip(start).Take(length).ToArray(), ((MemoryStream)response.Body).ToArray());
    }

    [TestMethod]
    public async Task Download_InlineChecksTypeAndMagicAndRewinds()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aMGsAAAAASUVORK5CYII=");
        byte[] html = "<html>fake</html>"u8.ToArray();
        (string Name, byte[] Bytes, string? Mime)[] cases = [
            ("report.pdf", "%PDF-1.7"u8.ToArray(), "application/pdf"), ("real.png", png, "image/png"),
            ("movie.mp4", "\0\0\0\u0014ftypisom"u8.ToArray(), "video/mp4"), ("song.mp3", "ID3abc"u8.ToArray(), "audio/mpeg"),
            ("fake.pdf", html, null), ("fake.png", html, null), ("fake.mp3", html, null),
            ("fake.mp4", html, null), ("wrong.jpg", png, null), ("unsafe.html", png, null),
            ("unsafe.svg", "%PDF-"u8.ToArray(), null), ("unsafe.js", html, null)
        ];
        foreach (var (name, bytes, mime) in cases)
        {
            var controller = Files(db);
            var path = Path.Combine(_dataPaths.WorkspaceRoot("default"), name);
            await File.WriteAllBytesAsync(path, bytes);
            var result = await controller.Download("default", path, null, "inline", _dataPaths, default) as FileStreamResult;
            Assert.IsNotNull(result, name);
            await using var stream = result.FileStream;
            Assert.AreEqual(mime ?? "application/octet-stream", result.ContentType, name);
            Assert.StartsWith(mime is null ? "attachment;" : "inline;", controller.Response.Headers.ContentDisposition.ToString());
            Assert.Contains("filename*=UTF-8''" + name, controller.Response.Headers.ContentDisposition.ToString());
            Assert.AreEqual(0L, stream.Position);
            Assert.AreEqual((int)bytes[0], stream.ReadByte());
        }
    }

    [TestMethod]
    public async Task Download_PinsFactoryRootAndRejectsRebinding()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        db.WorkspaceMembers.Add(new() { Workspace = workspace, AccessLevel = WorkspaceAccessPolicy.ReadOnly,
            User = new AppUserEntity { UserId = "user-reader", Username = "reader", Email = "reader@test.invalid" } });
        await db.SaveChangesAsync();
        const string name = "shared.bin";
        await File.WriteAllTextAsync(Path.Combine(_dataPaths.WorkspaceRoot("default"), name), "managed");
        await File.WriteAllTextAsync(Path.Combine(_projectsRoot, name), "project");
        var factory = new WorkspaceFileBrowserFactory(db, _dataPaths, _validator);
        var browser = await factory.OpenAsync("default", "user-reader", default);
        var rootId = browser.Tree(null, null, null, 0, 10).RootId;
        var (file, _) = await DeliverablePathResolver.OpenFileAsync(_dataPaths, _validator, "default",
            null, name, default, rootId, () => _projectsRoot);
        Assert.IsNotNull(file);
        using (var reader = new StreamReader(file.Stream)) Assert.AreEqual("managed", await reader.ReadToEndAsync());
        workspace.ProjectBasePath = _projectsRoot;
        await db.SaveChangesAsync();
        var controller = Files(db);
        var conflict = await controller.Download("default", name, rootId, null, _dataPaths, default) as ObjectResult;
        Assert.AreEqual(409, conflict?.StatusCode);
        Assert.AreEqual(WorkspaceErrorCodes.VersionConflict,
            JsonSerializer.SerializeToElement(conflict!.Value).GetProperty("errorCode").GetString());
        var newRoot = (await factory.OpenAsync("default", "user-reader", default)).Tree(null, null, null, 0, 10).RootId;
        var result = await controller.Download("default", name, newRoot, "attachment", _dataPaths, default) as FileStreamResult;
        Assert.IsNotNull(result);
        using (var reader = new StreamReader(result.FileStream)) Assert.AreEqual("project", await reader.ReadToEndAsync());

        controller.Request.QueryString = new("?rootId=&rootId=x");
        Assert.AreEqual(400, (await controller.Download("default", name, null, null, _dataPaths, default) as ObjectResult)?.StatusCode);
    }

    [TestMethod]
    public async Task Download_RejectsEscapesLinksDirectoryAndOversizeWithoutLeakingMetadata()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var controller = Files(db);
        var managed = _dataPaths.WorkspaceRoot("default");
        var outside = Path.Combine(_projectsRoot, "secret.exe");
        await File.WriteAllTextAsync(outside, "outside");
        CreateDirectoryLinkOrJunction(Path.Combine(managed, "escape"), _projectsRoot);
        var dir = Directory.CreateDirectory(Path.Combine(managed, ".work", "result")).FullName;
        var big = Path.Combine(dir, "large.bin");
        await using (var stream = File.Create(big)) stream.SetLength(DeliverableLimits.MaxDownloadBytes + 1L);

        async Task Reject(string path, int status)
        {
            var response = await controller.Download("default", path, null, null, _dataPaths, default) as ObjectResult;
            Assert.AreEqual(status, response?.StatusCode, path);
            var json = JsonSerializer.SerializeToElement(response!.Value);
            Assert.IsTrue(json.TryGetProperty("errorCode", out _));
            Assert.IsFalse(json.TryGetProperty("size", out _));
        }
        foreach (var path in new[] { "../other/a.exe", @"\\server\file", outside, dir, Path.Combine(managed, "agents/a.txt") })
            await Reject(path, 400);
        await Reject(Path.Combine(managed, "escape/secret.exe"), 404);
        await Reject(big, 413);
        File.Delete(big);
        var (directory, _) = await DeliverablePathResolver.ResolveDirectoryAsync(_dataPaths, _validator, "default",
            null, dir + "/", default);
        Assert.AreEqual(".work/result", directory?.NormalizedPath);
        var (bad, _) = await DeliverablePathResolver.ResolveDirectoryAsync(_dataPaths, _validator, "default",
            null, Path.Combine(managed, "escape"), default);
        Assert.IsNull(bad);
    }

    [TestMethod]
    public async Task Download_DeliverableLimitsCanBeLoweredAndCannotExceedOneGiB()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var controller = new WorkspaceFileApiController(db, NullLogger<WorkspaceFileApiController>.Instance,
            _validator, configuration: config);
        SetUser(controller, "reader");
        var path = Path.Combine(_dataPaths.WorkspaceRoot("default"), "data.bin");
        foreach (var (configured, limit) in new[] { ("1", 1), ("2048", 1024), ("-1", 200) })
        {
            config["Deliverables:MaxDownloadMiB"] = configured;
            await using (var file = File.Create(path)) file.SetLength(limit * 1024L * 1024 + 1);
            var result = await controller.Download("default", path, null, null, _dataPaths, default) as ObjectResult;
            Assert.AreEqual(413, result?.StatusCode);
        }
    }

    [TestMethod]
    public async Task Preview_OfficeDelimitedTextJsonMetadataAndBomb()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var controller = Files(db);
        var root = _dataPaths.WorkspaceRoot("default");
        async Task<JsonElement> Preview(string name, int status)
        {
            var result = await controller.Preview("default", Path.Combine(root, name), _dataPaths, default) as ObjectResult;
            Assert.AreEqual(status, result?.StatusCode, name);
            return JsonSerializer.SerializeToElement(result!.Value);
        }
        foreach (var ext in new[] { "csv", "tsv", "json" })
        {
            await File.WriteAllTextAsync(Path.Combine(root, "demo." + ext), "中文");
            var value = await Preview("demo." + ext, 200);
            Assert.AreEqual(ext == "json" ? "code" : "text", value.GetProperty("kind").GetString());
            Assert.AreEqual(ext, value.GetProperty("language").GetString());
            Assert.AreEqual("中文", value.GetProperty("content").GetString());
        }
        foreach (var (name, part, text) in new[] {
            ("a.docx", "word/document.xml", "<p><t>中文</t></p>"),
            ("a.pptx", "ppt/slides/slide1.xml", "<p><t>中文</t></p>"),
            ("a.xlsx", "xl/worksheets/sheet1.xml", "<row><c><v>中文</v></c></row>"),
            ("bomb.docx", "word/document.xml", "<p>" + new string(' ', 5_000_000) + "</p>"),
            ("bad.docx", "word/document.xml", "<!DOCTYPE p><p/>") })
        {
            using (var zip = ZipFile.Open(Path.Combine(root, name), ZipArchiveMode.Create))
            using (var stream = zip.CreateEntry(part).Open()) stream.Write(Encoding.UTF8.GetBytes(text));
            if (name == "bomb.docx") { await Preview(name, 413); continue; }
            if (name == "bad.docx") { await Preview(name, 415); continue; }
            var value = await Preview(name, 200);
            Assert.AreEqual("office", value.GetProperty("kind").GetString());
            Assert.Contains("中文", value.GetProperty("content").GetString()!);
            Assert.IsFalse(value.GetProperty("truncated").GetBoolean());
        }
        await File.WriteAllBytesAsync(Path.Combine(root, "中文.exe"), [0, 1, 2]);
        var meta = await Preview("中文.exe", 415);
        Assert.AreEqual("中文.exe", meta.GetProperty("fileName").GetString());
        Assert.AreEqual(3L, meta.GetProperty("size").GetInt64());
        Assert.IsTrue(meta.GetProperty("downloadable").GetBoolean());
        Assert.IsTrue(meta.GetProperty("lastModifiedUtc").TryGetDateTimeOffset(out _));
        Assert.IsFalse((await Preview("missing.exe", 404)).TryGetProperty("fileName", out _));
    }
}
