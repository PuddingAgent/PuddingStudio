using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingHost.Hosting;
using PuddingMcpHub;
using PuddingMcpServer;
using PuddingMcpServer.Contracts;

namespace PuddingHost.Tests.Hosting;

public sealed class LocalMcpPortRebindTests
{
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static LocalMcpService NewService(PuddingDataPaths paths, int port, out McpServerOptions options,
        Func<McpServerRuntime, CancellationToken, Task<McpServerHost>>? startHost = null)
    {
        options = new McpServerOptions { Port = port };
        var store = new ExternalAgentBindingStore(paths.SystemConfigFile("external-agent-bindings.json"));
        var runtime = new McpServerRuntime(options, store, []);
        var configuration = new ConfigurationBuilder().Build();
        return new LocalMcpService(runtime, configuration, paths, NullLogger<LocalMcpService>.Instance, true, startHost);
    }

    [Fact]
    public async Task DisabledRegistration_RejectsPortWithoutListeningOrWriting()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration["Pudding:LocalMcp:Enabled"] = "false";
            builder.Configuration["Pudding:LocalMcp:Port"] = "0";
            LocalMcpService.Register(builder, paths);
            // Keep the real service registration but avoid resolving the full platform backend.
            builder.Services.AddSingleton(new McpServerRuntime(new() { Port = 0 },
                new ExternalAgentBindingStore(paths.SystemConfigFile("bindings.json")), []));
            await using var app = builder.Build();
            var settings = app.Services.GetRequiredService<ILocalHubSettings>();
            var service = Assert.IsType<LocalMcpService>(settings);
            Assert.False(settings.Read().Enabled);
            await service.StartAsync(default);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                settings.UpdateEndpointAsync(FreePort(), null, default));
            Assert.Contains("禁用", error.Message);
            Assert.False(settings.Read().Listening);
            Assert.Equal(0, settings.Read().Port);
            Assert.False(File.Exists(paths.SystemConfigFile("system.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CancelledRebind_RestoresActualPortAndRethrowsCancellation()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            using var cancel = new CancellationTokenSource();
            var starts = 0;
            await using var service = NewService(paths, 0, out var options, (runtime, ct) =>
            {
                if (++starts == 2) cancel.Cancel();
                ct.ThrowIfCancellationRequested();
                return McpServerHost.StartAsync(runtime, ct);
            });
            await service.StartAsync(default);
            var original = service.BaseAddress!;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.UpdateEndpointAsync(FreePort(), null, cancel.Token));
            Assert.Equal(original, service.BaseAddress);
            Assert.Equal(original.Port, options.Port);
            Assert.False(File.Exists(paths.SystemConfigFile("system.json")));
            using var client = new HttpClient { BaseAddress = original, Timeout = TimeSpan.FromSeconds(3) };
            using var response = await client.GetAsync("/mcp");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SameActivePort_DoesNotRestartOrPersist()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            var starts = 0;
            await using var service = NewService(paths, 0, out _, (runtime, ct) =>
            {
                starts++;
                return McpServerHost.StartAsync(runtime, ct);
            });
            await service.StartAsync(default);
            await service.StartAsync(default);
            var port = service.BaseAddress!.Port;
            Assert.Equal(port, (await service.UpdateEndpointAsync(port, null, default)).ActivePort);
            Assert.Equal(1, starts);
            Assert.False(File.Exists(paths.SystemConfigFile("system.json")));
            await service.StopAsync(default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateEndpointAsync(port, null, default));
            Assert.False(service.Read().Listening);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Dispose_DrainsRebindAndPreventsRestart()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var service = NewService(paths, 0, out _, async (runtime, ct) =>
            {
                if (runtime.Options.Port != 0)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return await McpServerHost.StartAsync(runtime, ct);
            });
            await service.StartAsync(default);
            var port = FreePort();
            var update = service.UpdateEndpointAsync(port, null, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var dispose = service.DisposeAsync().AsTask();
            try { Assert.False(dispose.IsCompleted); }
            finally { release.TrySetResult(); }
            await Task.WhenAll(update, dispose);
            Assert.False(service.Read().Listening);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => service.UpdateEndpointAsync(port, null, default));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartAsync(default));
            await service.StopAsync(default);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UpdatePort_RebindsListener_PersistsPort_AndKeepsOldPortOnConflict()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var service = NewService(paths, 0, out _);
            await service.StartAsync(default);
            var initialPort = service.BaseAddress!.Port;

            var target = FreePort();
            var updated = await service.UpdateEndpointAsync(target, null, default);

            Assert.Equal(target, updated.Port);
            Assert.Equal(target, updated.ActivePort);
            Assert.True(updated.Listening);
            Assert.Equal(target, service.BaseAddress!.Port);

            var written = JsonNode.Parse(await File.ReadAllTextAsync(paths.SystemConfigFile("system.json")));
            Assert.Equal(target, written!["Pudding"]!["LocalMcp"]!["Port"]!.GetValue<int>());
            Assert.NotEqual(initialPort, target);

            using var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            var occupiedPort = ((IPEndPoint)occupied.LocalEndpoint).Port;

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.UpdateEndpointAsync(occupiedPort, null, default));

            // The previous listener is restored on failure.
            Assert.Equal(target, service.BaseAddress!.Port);
            var afterConflict = JsonNode.Parse(await File.ReadAllTextAsync(paths.SystemConfigFile("system.json")));
            Assert.Equal(target, afterConflict!["Pudding"]!["LocalMcp"]!["Port"]!.GetValue<int>());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task StartupConflict_FallsBackAndCanRebindUnchangedConfiguredPort()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var service = NewService(paths, port, out _);
            await service.StartAsync(default);
            var fallback = service.Read();
            Assert.True(fallback.Listening);
            Assert.Equal(port, fallback.Port);
            Assert.NotEqual(port, fallback.ActivePort);
            Assert.False(File.Exists(paths.SystemConfigFile("system.json")));

            occupied.Stop();
            var restored = await service.UpdateEndpointAsync(port, null, default);
            Assert.Equal(port, restored.ActivePort);
            Assert.Equal(port, restored.Port);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task WriteFailure_RestoresActualListenerAndLeavesConfigUnchanged()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var service = NewService(paths, 0, out var options);
            await service.StartAsync(default);
            var original = service.BaseAddress!;
            var file = paths.SystemConfigFile("system.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "{");
            await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => service.UpdateEndpointAsync(FreePort(), null, default));
            Assert.Equal(original, service.BaseAddress);
            Assert.Equal(original.Port, options.Port);
            Assert.Equal(0, service.Read().Port);
            Assert.Equal("{", await File.ReadAllTextAsync(file));
            using var client = new HttpClient { BaseAddress = original, Timeout = TimeSpan.FromSeconds(3) };
            using var response = await client.GetAsync("/mcp");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ConcurrentRebinds_CompleteInOrderAndPersistLastListener()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = 0;
            await using var service = NewService(paths, 0, out _, async (runtime, ct) =>
            {
                if (Interlocked.Increment(ref starts) == 2)
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                return await McpServerHost.StartAsync(runtime, ct);
            });
            await service.StartAsync(default);
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var secondPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
            var firstPort = FreePort();
            var first = service.UpdateEndpointAsync(firstPort, null, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = service.UpdateEndpointAsync(secondPort, null, default);
            try { Assert.False(second.IsCompleted); }
            finally
            {
                reservation.Stop();
                release.TrySetResult();
            }
            Assert.Equal(firstPort, (await first).ActivePort);
            Assert.Equal(secondPort, (await second).ActivePort);
            Assert.Equal(secondPort, service.BaseAddress!.Port);
            var json = JsonNode.Parse(await File.ReadAllTextAsync(paths.SystemConfigFile("system.json")));
            Assert.Equal(secondPort, json!["Pudding"]!["LocalMcp"]!["Port"]!.GetValue<int>());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UpdatePort_RejectsOutOfRangePort()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var service = NewService(paths, 0, out _);
            await service.StartAsync(default);
            var before = service.BaseAddress!.Port;

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.UpdateEndpointAsync(0, null, default));
            Assert.Equal(before, service.BaseAddress!.Port);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Read_ReportsConfiguredDefaultAndActivePort()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var service = NewService(paths, 0, out _);
            var before = service.Read();
            Assert.False(before.Listening);
            Assert.Equal(0, before.Port);
            Assert.Equal(McpServerOptions.DefaultPort, before.DefaultPort);
            Assert.False(before.PortFromConfigFile);

            await service.StartAsync(default);
            var after = service.Read();
            Assert.True(after.Listening);
            Assert.Equal(service.BaseAddress!.Port, after.ActivePort);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
