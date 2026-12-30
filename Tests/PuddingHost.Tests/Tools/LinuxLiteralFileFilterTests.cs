using PuddingAgent.Tools;
using PuddingRuntime.Services.Search;
using PuddingRuntime.Services.Skills;

namespace PuddingHost.Tests.Tools;

public sealed class LinuxLiteralFileFilterTests
{
    [Fact]
    public async Task FilterPreservesFallbackAndCancellation()
    {
        ILiteralFileFilter filter = new LinuxLiteralFileFilter();
        Assert.Null(await filter.FindCandidatesAsync([], "query", true, default));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            filter.FindCandidatesAsync([], "query", true, new CancellationToken(true)));
    }

    [Fact]
    public void RuntimeConsumesTheSharedMatcherWithoutTheLinuxAdapter()
    {
        var references = typeof(SearchGrepTool).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.Contains("PuddingGrep", references);
        Assert.Contains("PuddingTools.TextPatch", references);
        Assert.DoesNotContain("PuddingLinuxTools", references);
    }
}
