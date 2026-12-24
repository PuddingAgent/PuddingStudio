using System.Text.Json;
using System.Text.Json.Nodes;
using PuddingCode.Configuration;
using PuddingHost.Hosting;
using PuddingMcpServer.Contracts;

namespace PuddingHost.Tests.Hosting;

public sealed class LocalMcpSettingsTests
{
    private static PuddingDataPaths Paths(string root) => new() { DataRoot = root };

    private static string WriteSystemJson(string root, string content)
    {
        var dir = Path.Combine(root, "config");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "system.json");
        File.WriteAllText(file, content);
        return file;
    }

    [Fact]
    public void DefaultPort_IsFixedAndUsedByDefaultOptions()
    {
        Assert.True(McpServerOptions.DefaultPort > 1024);
        Assert.Equal(McpServerOptions.DefaultPort, new McpServerOptions().Port);
    }

    [Fact]
    public async Task WritePort_PreservesUnrelatedSectionsAndCreatesPuddingSection()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = WriteSystemJson(root,
                """{"FullTextIndex":{"Enabled":true,"Scopes":["D:\\repo"]},"TaskAutoDispatch":{"Enabled":true}}""");

            await LocalMcpSettingsStore.WritePortAsync(Paths(root), 12345);

            var rootNode = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
            Assert.Equal(12345, rootNode["Pudding"]!["LocalMcp"]!["Port"]!.GetValue<int>());
            Assert.True(rootNode["FullTextIndex"]!["Enabled"]!.GetValue<bool>());
            Assert.Equal(@"D:\repo", rootNode["FullTextIndex"]!["Scopes"]![0]!.GetValue<string>());
            Assert.True(rootNode["TaskAutoDispatch"]!["Enabled"]!.GetValue<bool>());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WritePort_OverwritesExistingValueInPlace()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = WriteSystemJson(root,
                """{"Pudding":{"ControllerEndpoint":"http://localhost:5000","LocalMcp":{"Port":10596,"HeartbeatSeconds":5}}}""");

            await LocalMcpSettingsStore.WritePortAsync(Paths(root), 15000);

            var rootNode = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
            Assert.Equal(15000, rootNode["Pudding"]!["LocalMcp"]!["Port"]!.GetValue<int>());
            Assert.Equal(5, rootNode["Pudding"]!["LocalMcp"]!["HeartbeatSeconds"]!.GetValue<int>());
            Assert.Equal("http://localhost:5000", rootNode["Pudding"]!["ControllerEndpoint"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WritePort_AcceptsCommentsTrailingCommasAndExistingKeyCasing()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = WriteSystemJson(root, """
                {
                  // Local overrides
                  "pudding": { "localMcp": { "port": 12345, "Enabled": true, }, },
                  "Other": 42,
                }
                """);
            await LocalMcpSettingsStore.WritePortAsync(Paths(root), 15000);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file));
            var local = json.RootElement.GetProperty("pudding").GetProperty("localMcp");
            Assert.Equal(15000, local.EnumerateObject().Single(p =>
                p.Name.Equals("port", StringComparison.OrdinalIgnoreCase)).Value.GetInt32());
            Assert.True(local.GetProperty("Enabled").GetBoolean());
            Assert.Equal(42, json.RootElement.GetProperty("Other").GetInt32());
            Assert.False(json.RootElement.TryGetProperty("Pudding", out _));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ConcurrentWrites_PreserveOtherSectionsAndNeverUseSharedTempName()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = WriteSystemJson(root, """{"Other":42}""");
            await File.WriteAllTextAsync(file + ".tmp", "another writer");
            var ports = Enumerable.Range(20000, 16).ToArray();
            await Task.WhenAll(ports.Select(port => LocalMcpSettingsStore.WritePortAsync(Paths(root), port)));
            var json = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            Assert.Contains(json["Pudding"]!["LocalMcp"]!["Port"]!.GetValue<int>(), ports);
            Assert.Equal(42, json["Other"]!.GetValue<int>());
            Assert.Equal("another writer", await File.ReadAllTextAsync(file + ".tmp"));
            Assert.Equal(new[] { file, file + ".tmp" },
                Directory.GetFiles(Path.GetDirectoryName(file)!).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"Pudding":{"LocalMcp":false}}""")]
    [InlineData("""{"Pudding":"invalid"}""")]
    public async Task WritePort_InvalidConfigurationIsNeverReplaced(string original)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = WriteSystemJson(root, original);
            await Assert.ThrowsAnyAsync<JsonException>(() => LocalMcpSettingsStore.WritePortAsync(Paths(root), 15000));
            Assert.Equal(original, await File.ReadAllTextAsync(file));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task WritePort_RejectsOutOfRangeValuesWithoutTouchingTheFile(int port)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string original = """{"FullTextIndex":{"Enabled":true}}""";
            var file = WriteSystemJson(root, original);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                LocalMcpSettingsStore.WritePortAsync(Paths(root), port));

            Assert.Equal(original, await File.ReadAllTextAsync(file));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WritePort_FailsClosedWhenRootIsNotAnObject()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string original = "[1,2,3]";
            var file = WriteSystemJson(root, original);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LocalMcpSettingsStore.WritePortAsync(Paths(root), 15000));

            Assert.Equal(original, await File.ReadAllTextAsync(file));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
