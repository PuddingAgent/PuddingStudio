using PuddingCode.Configuration;
using PuddingHost.Services;

namespace PuddingHost.Tests;

public sealed class SystemCliDiscoveryTests
{
    [Fact]
    public void ScanUsesSupportedLocalEntryPointsOnly()
    {
        var tools = new SystemCliDiscovery().Scan();
        Assert.Equal(new[] { "antigravity", "claude", "codex", "dsh" }, tools.Select(t => t.Driver).Order());
        Assert.False(tools.Single(t => t.Driver == "claude").Supported);
        Assert.All(tools.Where(t => t.Executable != null), tool => Assert.True(Path.IsPathFullyQualified(tool.Executable!)));
        Assert.All(tools.Where(t => t.Supported), tool => Assert.True(Path.IsPathFullyQualified(tool.Node!)));
    }

    [Fact]
    public async Task ProbeRejectsUnboundPathsBeforeLaunchingWorker()
    {
        var input = new CliProvider { ProviderId = "sample", Name = "Test", Driver = "codex",
            IsEnabled = true, Executable = "not-bound", Node = "not-bound" };
        await Assert.ThrowsAsync<ModelConfigException>(() => new SystemCliDiscovery().ProbeAsync(input, default));
    }
}
