using Microsoft.Build.Locator;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCodeIndex.Contracts;
using PuddingCodeIntelligence.CSharp;

namespace PuddingCodeIntelligenceTests.CSharp;

[TestClass]
[TestCategory("Component.PuddingCodeIntelligence")]
public sealed class RoslynWorkspaceBootstrapperRegistrationTests
{
    private sealed record FakeInstance(string Name, Version Version);

    [TestMethod]
    public void MaxByVersion_ReturnsHighestVersion()
    {
        var items = new[]
        {
            new FakeInstance("sdk-10", new Version(10, 0, 401)),
            new FakeInstance("sdk-11", new Version(11, 0, 101)),
            new FakeInstance("sdk-9", new Version(9, 0, 100)),
        };

        var selected = RoslynWorkspaceBootstrapper.MaxByVersion(items, item => item.Version);

        Assert.IsNotNull(selected);
        Assert.AreEqual("sdk-11", selected.Name);
    }

    [TestMethod]
    public void MaxByVersion_Empty_ReturnsNull()
    {
        Assert.IsNull(RoslynWorkspaceBootstrapper.MaxByVersion(
            Array.Empty<FakeInstance>(), item => item.Version));
    }

    /// <summary>
    /// 回归：机器只装了「比当前运行时更新」的 .NET SDK 时（2026-12-18 14:10 装 SDK 11.0.101 后宿主跑在
    /// .NET 10 上），MSBuildLocator.RegisterDefaults() 抛 <c>No instances of MSBuild could be detected</c>，
    /// C# 索引每 30 分钟失败一次。回退路径必须能注册成功。
    /// </summary>
    [TestMethod]
    public async Task OpenWorkspaceAsync_RegistersMsBuild_WhenRegisterDefaultsFindsNothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pudding-msbuild-registration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var descriptor = new CodeWorkspaceDescriptor("ws-1", "proj-1", dir);
            var bootstrapper = new RoslynWorkspaceBootstrapper(NullLogger.Instance);

            using var workspace = await bootstrapper.OpenWorkspaceAsync(descriptor, CancellationToken.None);

            Assert.IsNotNull(workspace);
            Assert.IsTrue(
                MSBuildLocator.IsRegistered,
                "MSBuildLocator 必须完成注册——旧实现只调 RegisterDefaults，在只有更新 SDK 的机器上会抛 InvalidOperationException。");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
