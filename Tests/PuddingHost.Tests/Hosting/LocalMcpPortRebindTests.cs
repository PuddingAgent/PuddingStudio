using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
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

    private static LocalMcpService NewService(PuddingDataPaths paths, int port, out McpServerOptions options)
    {
        options = new McpServerOptions { Port = port };
        var store = new ExternalAgentBindingStore(paths.SystemConfigFile("external-agent-bindings.json"));
        var runtime = new McpServerRuntime(options, store, []);
        var configuration = new ConfigurationBuilder().Build();
        return new LocalMcpService(runtime, configuration, paths, NullLogger<LocalMcpService>.Instance);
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
            var updated = await service.UpdatePortAsync(target, default);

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
                service.UpdatePortAsync(occupiedPort, default));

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
    public async Task UpdatePort_RejectsOutOfRangePort()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var paths = new PuddingDataPaths { DataRoot = root };
            await using var service = NewService(paths, 0, out _);
            await service.StartAsync(default);
            var before = service.BaseAddress!.Port;

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.UpdatePortAsync(0, default));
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
