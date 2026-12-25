using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskPipelineServiceTests
{
    [TestMethod]
    public async Task NodeStream_ResumesPersistedEventsAndResetsExpiredCursors()
    {
        await using (var db = _dbFactory!.CreateDbContext())
        {
            db.WorkspaceMembers.Add(new WorkspaceMemberEntity
            {
                Workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default"),
                User = new AppUserEntity { UserId = "reader", Username = "reader", Email = "reader@example.test" },
                AccessLevel = WorkspaceAccessPolicy.ReadOnly
            });
            await db.SaveChangesAsync();
        }
        var service = Service();
        var run = await Start(service, Graph([Node("a", "transform", ("template", "hello")), Node("b", "transform")],
            [Edge("a", "completed", "b")]));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IDbContextFactory<PlatformDbContext>>(_dbFactory);
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(PipelineNodeStreamController).Assembly);
        await using var app = builder.Build();
        app.UseRouting();
        app.Use(async (ctx, next) =>
        {
            var identity = ctx.Request.Headers["fixture-user"].FirstOrDefault() ?? "reader";
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, identity)], "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(12) };
        var path = $"/api/workspaces/default/pipelines/runs/{run}/nodes/a/stream";
        using (var live = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead))
        {
            live.EnsureSuccessStatusCode();
            Assert.AreEqual("text/event-stream", live.Content.Headers.ContentType?.MediaType);
            using var lines = new StreamReader(await live.Content.ReadAsStreamAsync());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            string? line;
            do { line = await lines.ReadLineAsync(timeout.Token); } while (line != null && line != ": heartbeat");
            Assert.AreEqual(": heartbeat", line);
        }
        await Drain(service, run);
        await using (var command = _keepAlive!.CreateCommand())
        {
            command.CommandText = """
                WITH RECURSIVE counter(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM counter WHERE i<135)
                INSERT INTO pipeline_events(event_id,run_id,sequence,event_type,node_id,actor,summary,occurred_at)
                SELECT 'test-'||i,$run,1000+i,'test.public','a','fixture','event-'||i,1 FROM counter
                """;
            command.Parameters.AddWithValue("$run", run);
            await command.ExecuteNonQueryAsync();
        }
        async Task<string> ReadStream(string? cursor)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (cursor != null) request.Headers.Add("Last-Event-ID", cursor);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }
        var first = await ReadStream(null);
        var jsonLine = first.Split('\n').First(s => s.StartsWith("data: "))[6..];
        using var json = JsonDocument.Parse(jsonLine);
        var body = json.RootElement;
        Assert.AreEqual(128, body.GetProperty("events").GetArrayLength());
        Assert.AreEqual(1135, body.GetProperty("sequence").GetInt64());
        Assert.IsFalse(body.GetProperty("reset").GetBoolean());
        Assert.AreEqual("completed", body.GetProperty("snapshot").GetProperty("firedPort").GetString());
        StringAssert.Contains(first, "event: node_end");
        foreach (var expired in new[] { "1", "invalid", "1136" })
            StringAssert.Contains(await ReadStream(expired), "\"reset\":true");
        var resumed = await ReadStream("1133");
        Assert.AreEqual(2, resumed.Split("event: node_activity").Length - 1);
        StringAssert.Contains(resumed, "id: 1134\nevent: node_activity");
        StringAssert.Contains(resumed, "id: 1135\nevent: node_activity");
        Assert.IsFalse(resumed.Contains("\"sequence\":1133", StringComparison.Ordinal));
        Assert.IsFalse((await ReadStream("1135")).Contains("event: node_activity", StringComparison.Ordinal));
        using var wrongNode = await client.GetAsync(path.Replace("/nodes/a/", "/nodes/unknown/"));
        using var wrongWorkspace = await client.GetAsync(path.Replace("/default/", "/other/"));
        Assert.AreEqual(HttpStatusCode.NotFound, wrongNode.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, wrongWorkspace.StatusCode);
        client.DefaultRequestHeaders.Add("fixture-user", "no-access");
        using var denied = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
    }
}
