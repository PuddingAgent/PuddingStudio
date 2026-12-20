using Pudding.ToolPlugins.Contracts;
using Pudding.ToolPlugins.Runtime;

namespace Pudding.ToolPlugins.RuntimeTests;

[TestClass]
[TestCategory("Component.Pudding.ToolPlugins.Runtime")]
[TestCategory("Domain.ToolPlugins")]
public class HostToolMountTests
{
    [TestMethod]
    public async Task RevokeBeforeDrain_SharesAgentMountAndRejectsStaleOrForeignCalls()
    {
        await using var mounts = new HostToolMounts();
        var pack = new HostToolPackage("pudding.files", "1.0.0", new() { ["file_read"] = "FileRead" }, "hash");
        var scope = new PluginScope("workspace", "agent", "session");
        var a = mounts.Load(pack, scope with { SessionId = "" }, "load", 0);
        Assert.AreEqual(a, mounts.Load(pack, scope, "load", 0));
        var sibling = scope with { SessionId = "other" };
        Assert.AreEqual(a, mounts.Load(pack, sibling, "load", 0));
        Assert.AreEqual(a, mounts.List(sibling).Single());
        Assert.AreEqual(1, await mounts.RunAsync(a.ActivationId, sibling, _ => Task.FromResult(1), default));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = mounts.RunAsync(a.ActivationId, scope, async ct =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            entered.SetResult();
            await finish.Task;
            return ct.IsCancellationRequested;
        }, default);
        Task<PluginActivation> stop;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsExactlyAsync<PluginException>(() =>
                mounts.RunAsync(a.ActivationId, scope with { AgentId = "other" }, _ => Task.FromResult(1), default));
            stop = mounts.UnloadAsync(a.ActivationId, sibling, a.Revision, default);
            Assert.IsFalse(stop.IsCompleted);
            await Assert.ThrowsExactlyAsync<PluginException>(() =>
                mounts.RunAsync(a.ActivationId, scope, _ => Task.FromResult(1), default));

            // CancelAsync propagates to the linked token on another thread. Keep the call
            // in flight until it has actually observed cancellation, then let it drain.
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(stop.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.IsTrue(await running);
        Assert.AreEqual("Unloaded", (await stop).State);
        Assert.AreEqual("Unloaded", mounts.Load(pack, scope, "load", null).State);
        Assert.AreNotEqual(a.ActivationId, mounts.Load(pack, scope, "reload", null).ActivationId);
    }
}
