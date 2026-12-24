using System.Text.Json.Nodes;
using PuddingCode.Configuration;

namespace PuddingCoreTests.Configuration;

[TestClass]
[TestCategory("Component.PuddingCore")]
public sealed class SystemJsonWriteGateTests
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private string ConfigPath => Path.Combine(_root, "system.json");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task ConcurrentUpdates_SecondReadsFirstCommitAndBothFieldsSurvive()
    {
        await File.WriteAllTextAsync(ConfigPath, """{"other":42}""");
        var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = SystemJsonWriteGate.UpdateAsync(ConfigPath, async ct =>
        {
            var root = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, ct))!;
            snapshotTaken.SetResult();
            await release.Task.WaitAsync(ct);
            root["first"] = 1;
            return root.ToJsonString();
        }, timeout.Token);
        await snapshotTaken.Task.WaitAsync(timeout.Token);

        var second = SystemJsonWriteGate.UpdateAsync(ConfigPath, _ =>
        {
            var root = JsonNode.Parse(File.ReadAllText(ConfigPath))!;
            root["second"] = 2;
            return Task.FromResult(root.ToJsonString());
        }, timeout.Token);
        release.SetResult();
        await Task.WhenAll(first, second);

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!;
        Assert.AreEqual(1, saved["first"]?.GetValue<int>());
        Assert.AreEqual(2, saved["second"]?.GetValue<int>());
        Assert.AreEqual(42, saved["other"]?.GetValue<int>());
    }

    [TestMethod]
    public async Task NestedUpdate_AfterAwaitFailsFastAndReleasesGate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            SystemJsonWriteGate.UpdateAsync(ConfigPath, async ct =>
            {
                await Task.Yield();
                await SystemJsonWriteGate.UpdateAsync(ConfigPath, _ => Task.FromResult("{}"), ct);
                return "{}";
            }, timeout.Token));
        Assert.IsFalse(File.Exists(ConfigPath));
        await SystemJsonWriteGate.UpdateAsync(ConfigPath, _ => Task.FromResult("recovered"), timeout.Token);
        Assert.AreEqual("recovered", await File.ReadAllTextAsync(ConfigPath));
    }
}
