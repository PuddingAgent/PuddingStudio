using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using PuddingCode.Platform;

namespace PuddingWebApiTests;

/// <summary>Measures actual Kestrel requests including the time before the first event flush.</summary>
internal sealed class ChatStreamProbe : IStartupFilter
{
    private readonly ConcurrentDictionary<string, int> _active = new();
    private readonly ConcurrentDictionary<string, int> _started = new();
    private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _switched = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? SwitchedSession { get; private set; }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (http, run) =>
        {
            if (http.Request.Path.Value?.Split('/') is not ["", "api", "sessions", var id, "events", "stream"])
            {
                await run(http);
                return;
            }
            _started.AddOrUpdate(id, 1, (_, n) => n + 1);
            _active.AddOrUpdate(id, 1, (_, n) => n + 1);
            if (_active.Values.Count(n => n > 0) == 2) _both.TrySetResult();
            if (_started.Count == 3) _switched.TrySetResult();
            try { await run(http); }
            finally { _active.AddOrUpdate(id, 0, (_, n) => n - 1); }
        });
        next(app);
    };

    public async Task RunFrontendAsync(Uri origin, string main, string task,
        string card, string otherCard, IConversationEventStore store)
    {
        Assert.IsTrue(origin.IsLoopback && origin.Port != 80);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PuddingAgentNetwork.slnx")))
            root = root.Parent;
        Assert.IsNotNull(root);
        var info = new ProcessStartInfo("node")
        {
            WorkingDirectory = Path.Combine(root.FullName, "Source", "PuddingPlatformAdmin"),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true, UseShellExecute = false,
            ArgumentList = {
                "node_modules/jest/bin/jest.js", "--runInBand", "--testMatch=**/ChatMain.loopback.tsx",
                "--env=./tests/ChatLoopbackEnvironment.cjs"
            },
        };
        info.Environment["NODE_PATH"] = Path.Combine(info.WorkingDirectory, "node_modules", ".pnpm", "node_modules");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            // Ephemeral test identity only. Never read browser storage or use machine credentials.
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                { origin, main, task, card, otherCard, token = JwtHelper.GenerateToken() }));
            process.StandardInput.Close();
            var exited = process.WaitForExitAsync(ct);
            async Task SendMarker(string id)
            {
                Assert.AreEqual(1, _active[id]);
                var fact = new NewConversationEvent(Guid.NewGuid().ToString("N"),
                    ConversationEventTypes.MessageCreated, 1, "default", "turn", null, null, "msg",
                    null, null, null, JsonSerializer.SerializeToElement(new { target = id }),
                    "scoped-test", ConversationEventSourceKind.Agent);
                await store.AppendAsync(id, -1, [fact], EventWriteCondition.ForRun("test", 0), ct);
            }
            if (await Task.WhenAny(exited, _both.Task) == _both.Task)
            {
                await SendMarker(main);
                await SendMarker(task);
                if (await Task.WhenAny(exited, _switched.Task) == _switched.Task)
                {
                    Assert.AreEqual(1, _active[main]);
                    SwitchedSession = _started.Keys.Single(id => id != main && id != task);
                    await SendMarker(SwitchedSession);
                }
            }
            await exited;
            Assert.AreEqual(0, process.ExitCode, await stdout + await stderr);
            Assert.HasCount(3, _started);
            foreach (var id in _started.Keys)
            {
                Assert.AreEqual(1, _started[id], "Duplicate stream");
                Assert.AreEqual(0, _active[id], "Leaked stream");
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
