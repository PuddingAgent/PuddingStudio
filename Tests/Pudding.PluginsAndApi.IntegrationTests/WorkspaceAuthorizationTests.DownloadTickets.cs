using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.IntegrationTests;

public sealed partial class WorkspaceAuthorizationTests
{
    private sealed class DownloadTicketClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly DownloadTicketClock _clock = new();
    private const string Files = Root + "/files/";
    private const string Issue = Files + "download-ticket";

    private async Task<string> CreateFile(string name, byte[] bytes)
    {
        var root = _server.Services.GetRequiredService<PuddingDataPaths>().WorkspaceRoot("default");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private async Task<string> Ticket(string path, string disposition, string? rootId = null)
    {
        As("ReadOnly");
        using var response = await _client.PostAsJsonAsync(Issue, new { path, disposition, rootId });
        _client.DefaultRequestHeaders.Remove("Test-Subject");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(60, json.GetProperty("expiresIn").GetInt32());
        var token = json.GetProperty("ticket").GetString()!;
        Assert.IsFalse(token.Contains('.') || token.Contains(path, StringComparison.Ordinal));
        return Files + "download?ticket=" + token;
    }

    private async Task<HttpResponseMessage> Range(string url, int start, string? cookie = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new(start, start + 3);
        if (cookie != null) req.Headers.Add("Cookie", cookie);
        return await _client.SendAsync(req);
    }

    [TestMethod]
    [DataRow("song.mp3", "audio/mpeg")]
    [DataRow("movie.mp4", "video/mp4")]
    public async Task WorkspaceDownloadTickets_MediaSeeksNeedSameBrowserAndCurrentGrant(string name, string mime)
    {
        var bytes = name.EndsWith(".mp3", StringComparison.Ordinal)
            ? "ID3abcdefghijklm"u8.ToArray() : "\0\0\0\u0014ftypisom1234"u8.ToArray();
        await CreateFile(name, bytes);
        As("ReadOnly");
        var rootId = (await _client.GetFromJsonAsync<JsonElement>(Files + "tree")).GetProperty("rootId").GetString();
        var preview = await _client.GetFromJsonAsync<JsonElement>(Files + $"preview?extended=true&rootId={rootId}&path={name}");
        Assert.AreEqual(mime, preview.GetProperty("meta").GetProperty("mimeType").GetString());
        var url = await Ticket(name, "inline", rootId);
        using var first = await Range(url, 0);
        Assert.AreEqual(HttpStatusCode.PartialContent, first.StatusCode);
        Assert.AreEqual(mime, first.Content.Headers.ContentType!.MediaType);
        Assert.AreEqual("inline", first.Content.Headers.ContentDisposition!.DispositionType);
        Assert.AreEqual("bytes 0-3/16", first.Content.Headers.ContentRange!.ToString());
        CollectionAssert.AreEqual(bytes[..4], await first.Content.ReadAsByteArrayAsync());
        var setCookie = first.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("httponly", setCookie.ToLowerInvariant());
        Assert.Contains("samesite=strict", setCookie.ToLowerInvariant());
        var cookie = setCookie.Split(';')[0];
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Range(url, 8)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Range(url, 8, cookie + "0")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(url)).StatusCode);
        using var seek = await Range(url, 8, cookie);
        Assert.AreEqual(HttpStatusCode.PartialContent, seek.StatusCode);
        CollectionAssert.AreEqual(bytes[8..12], await seek.Content.ReadAsByteArrayAsync());
        Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, (await Range(url, 40, cookie)).StatusCode);

        var member = await _db.WorkspaceMembers.SingleAsync(m => m.User.UserId == "ReadOnly");
        member.AccessLevel = WorkspaceAccessPolicy.None;
        await _db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Range(url, 4, cookie)).StatusCode);
        _clock.Now = _clock.Now.AddSeconds(60);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Range(url, 4, cookie)).StatusCode);
    }

    [TestMethod]
    public async Task WorkspaceDownloadTickets_RejectTamperRebindingReplayAndExpiry()
    {
        var path = await CreateFile("file.bin", [1, 2, 3, 4]);
        var url = await Ticket(path, "attachment");
        foreach (var invalid in new[] { url[..^1] + (url[^1] == 'F' ? "E" : "F"), url + "&path=x",
            url + "&disposition=inline", url + "&rootId=x", url + "&ticket=x", url.Replace("default", "secret"),
            url.Replace("download?", "archive?"), url.Replace("download?", "preview?") })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(invalid)).StatusCode);
        using var mixed = new HttpRequestMessage(HttpMethod.Get, url);
        mixed.Headers.Authorization = new("Bearer", "ignored");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.SendAsync(mixed)).StatusCode);
        using var response = await _client.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, await response.Content.ReadAsByteArrayAsync());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(url)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Range(url, 0)).StatusCode);

        var expired = await Ticket(path, "attachment");
        _clock.Now = _clock.Now.AddSeconds(60);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(expired)).StatusCode);
        var changed = await Ticket(path, "attachment");
        await File.AppendAllTextAsync(path, "changed");
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.GetAsync(changed)).StatusCode);
        var revoked = await Ticket(path, "attachment");
        (await _db.AppUsers.SingleAsync(u => u.UserId == "ReadOnly")).TokenVersion = "new";
        await _db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(revoked)).StatusCode);
    }

    [TestMethod]
    public async Task WorkspaceDownloadTickets_AnonymousBlockedAndOrdinaryBearerStillWorks()
    {
        var path = await CreateFile("fake.mp4", "<html>"u8.ToArray());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Issue, new { path })).StatusCode);
        foreach (var route in new[] { "archive", "download", "preview" })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Files + route)).StatusCode);
        As("ReadOnly");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Issue, new { path = "../escape" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Issue, new { path, rootId = "old" })).StatusCode);
        var download = Files + "download?path=" + Uri.EscapeDataString(path);
        Assert.AreEqual(HttpStatusCode.PartialContent, (await Range(download, 0)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(download + "&ticket=bad")).StatusCode);
        var url = await Ticket(path, "inline");
        using var response = await _client.GetAsync(url);
        Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.AreEqual("application/octet-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Range(url, 0)).StatusCode);
    }

    [TestMethod]
    public async Task WorkspaceFileApiController_ArchiveUsesFileTreeRootAndReadGrant()
    {
        As("ReadOnly");
        var root = _server.Services.GetRequiredService<PuddingDataPaths>().WorkspaceRoot("default");
        var dir = Directory.CreateDirectory(Path.Combine(root, "交付", "详情"));
        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "说明.txt"), "原始内容");
        var git = Directory.CreateDirectory(Path.Combine(dir.FullName, ".git"));
        await File.WriteAllTextAsync(Path.Combine(git.FullName, "config"), "private");
        var rootId = (await _client.GetFromJsonAsync<JsonElement>(Files + "tree")).GetProperty("rootId").GetString();
        var url = Files + "archive?path=交付&rootId=" + rootId;
        using var response = await _client.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/zip", response.Content.Headers.ContentType!.MediaType);
        Assert.AreEqual("交付.zip", response.Content.Headers.ContentDisposition!.FileNameStar);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync());
        var entry = zip.Entries.Single();
        Assert.AreEqual("files/交付/详情/说明.txt", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.AreEqual("原始内容", await reader.ReadToEndAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.GetAsync(url + "&rootId=")).StatusCode);
        As("UserNone");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _client.GetAsync(url)).StatusCode);
    }
}
