using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingHost.Hosting;
using PuddingWorkspaceIsolation;

namespace PuddingHost.Tests.Hosting;

[Collection("Pudding application host composition")]
public sealed class ResourcePreviewTests
{
    [Fact]
    public async Task RuntimeSweepRunsAtStartupEverySixHoursAndOncePerCriticalEpisode()
    {
        var root = Directory.CreateTempSubdirectory("pudding-runtime-schedule-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton(paths);
            builder.Services.AddSingleton(new WarmWorktreePool(Path.Combine(paths.RuntimeRoot, "worktree-pool")));
            builder.Services.AddSingleton<WorktreeGarbageCollectorWorker>();
            await using var app = builder.Build();
            var worker = app.Services.GetRequiredService<WorktreeGarbageCollectorWorker>();
            string StalePackage()
            {
                var dir = Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "ptc", $"worker-{Guid.NewGuid():N}"));
                File.WriteAllText(Path.Combine(dir.FullName, "node.exe"), "old");
                File.WriteAllText(Path.Combine(dir.FullName, "worker.cjs"), "old");
                return dir.FullName;
            }
            var start = DateTimeOffset.UtcNow;
            var first = StalePackage();
            worker.MaintainRuntime(start, false, default);
            Assert.False(Directory.Exists(first));
            var second = StalePackage();
            worker.MaintainRuntime(start.AddHours(1), false, default);
            Assert.True(Directory.Exists(second));
            worker.MaintainRuntime(start.AddHours(1), true, default);
            Assert.False(Directory.Exists(second));
            var third = StalePackage();
            worker.MaintainRuntime(start.AddHours(2), true, default);
            Assert.True(Directory.Exists(third));
            worker.MaintainRuntime(start.AddHours(7), true, default);
            Assert.False(Directory.Exists(third));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DesktopPreview_AuthenticatesAndNeverAppliesThePlan()
    {
        var root = Directory.CreateTempSubdirectory("pudding-resource-preview-");
        try
        {
            var paths = PuddingDataRootBootstrapper.Bootstrap(Path.Combine(root.FullName, "data"));
            Directory.CreateDirectory(paths.ConfigRoot);
            var token = Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(paths.SystemConfigFile("system.json"), JsonSerializer.Serialize(
                new { desktop = new { core = new { controlToken = token } } }));
            var repo = Directory.CreateDirectory(Path.Combine(root.FullName, "repo")).FullName;
            File.WriteAllText(Path.Combine(repo, "PuddingAgentNetwork.slnx"), "");
            var old = Path.Combine(repo, "temp", "build", "test-output");
            var obj = Directory.CreateDirectory(Path.Combine(old, "obj")).FullName;
            var file = Path.Combine(obj, "sample.dll");
            File.WriteAllBytes(file, new byte[123]);
            var stamp = DateTime.UtcNow.AddDays(-10);
            File.SetLastWriteTimeUtc(file, stamp);
            Directory.SetLastWriteTimeUtc(obj, stamp);
            Directory.SetLastWriteTimeUtc(old, stamp);

            var builder = WebApplication.CreateBuilder();
            builder.Configuration["desktop:guardian:repositoryRoot"] = repo;
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(paths);
            builder.Services.AddSingleton(new DesktopControlTokenValidator(paths.DataRoot));
            builder.Services.AddSingleton(new WarmWorktreePool(Path.Combine(paths.RuntimeRoot, "worktree-pool")));
            builder.Services.AddSingleton<WorktreeGarbageCollectorWorker>();
            await using var app = builder.Build();
            app.MapDesktopChildEndpoints(PuddingHostOptionsFactory.ForDesktopChild(
                ["--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(), "--data-root", paths.DataRoot]));
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            const string preview = "/internal/desktop/resources/preview";
            using var denied = await http.PostAsync(preview, null);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            http.DefaultRequestHeaders.Add("X-Pudding-Desktop-Token", token);
            using var response = await http.PostAsync(preview + "?apply=true", null);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(token, json);
            Assert.DoesNotContain(root.Name, json);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(123, doc.RootElement.GetProperty("recoverableBytes").GetInt64());
            Assert.Equal(1, doc.RootElement.GetProperty("candidates").GetInt32());
            Assert.True(File.Exists(file));
            await app.StopAsync();
        }
        finally { root.Delete(true); }
    }
}
