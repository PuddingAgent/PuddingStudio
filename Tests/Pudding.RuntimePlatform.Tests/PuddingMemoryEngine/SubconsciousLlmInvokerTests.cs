using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingMemoryEngine.Services;

namespace PuddingMemoryEngineTests;

[TestClass]
[TestCategory("Component.PuddingMemoryEngine")]
public sealed class SubconsciousLlmInvokerTests
{
    private static readonly MemoryLlmConfig NoConfig = new(null, null, null);

    private static Mock<IMemoryLlmClient> Client(Func<CancellationToken, Task<string>> handler)
    {
        var llm = new Mock<IMemoryLlmClient>();
        llm.Setup(l => l.ChatWithConfigAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MemoryLlmConfig?>(),
                It.IsAny<IReadOnlyList<object>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, MemoryLlmConfig? _, IReadOnlyList<object>? _, CancellationToken ct) => handler(ct));
        return llm;
    }

    [TestMethod]
    public void DefaultTimeout_IsFifteenSeconds_AndAutoDreamPlanBudgetIsWider()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(15), SubconsciousLlmInvoker.DefaultTimeout);
        Assert.IsTrue(AutoDreamService.DefaultPlanTimeout > SubconsciousLlmInvoker.DefaultTimeout,
            $"plan={AutoDreamService.DefaultPlanTimeout} default={SubconsciousLlmInvoker.DefaultTimeout}");
    }

    [TestMethod]
    public async Task ExplicitTimeout_CancelsSlowClient_AndReturnsNull()
    {
        // 客户端 300ms 后才回；超时 20ms ⇒ 必须提前掐断并返回 null，而不是等客户端返回 "late"。
        var llm = Client(async ct => { await Task.Delay(300, ct); return "late"; });
        var invoker = new SubconsciousLlmInvoker(llm.Object, NullLogger.Instance);
        var answer = await invoker.ChatWithTimeoutAsync(
            "s", "u", NoConfig, "auto-dream.plan", null, CancellationToken.None, TimeSpan.FromMilliseconds(20));
        Assert.IsNull(answer);
    }

    [TestMethod]
    public async Task ExplicitTimeout_LongEnough_ReturnsAnswer()
    {
        var llm = Client(async ct => { await Task.Delay(30, ct); return "ok"; });
        var invoker = new SubconsciousLlmInvoker(llm.Object, NullLogger.Instance);
        var answer = await invoker.ChatWithTimeoutAsync(
            "s", "u", NoConfig, "auto-dream.plan", null, CancellationToken.None, TimeSpan.FromSeconds(5));
        Assert.AreEqual("ok", answer);
    }

    [TestMethod]
    public async Task CallerCancellation_IsNotSwallowedAsTimeout()
    {
        var llm = Client(async ct => { await Task.Delay(Timeout.Infinite, ct); return "never"; });
        var invoker = new SubconsciousLlmInvoker(llm.Object, NullLogger.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAsync<OperationCanceledException>(() => invoker.ChatWithTimeoutAsync(
            "s", "u", NoConfig, "recall", null, cts.Token, TimeSpan.FromSeconds(30)));
    }

    [TestMethod]
    public async Task AutoDreamPlan_UsesInjectedTimeout_NotTheFifteenSecondDefault()
    {
        await using var scope = await MemoryLibraryTests.CreateLibraryScopeAsync(true);
        var lib = await scope.Library.CreateLibraryAsync("ws", "Test", null);
        var book = await scope.Library.CreateBookAsync(lib.LibraryId, "Notes", "");
        await scope.Library.AddChapterAsync(book.BookId, "Old", "WPF", agentInstanceId: "me");

        // 客户端 300ms 后回空操作；注入 20ms 超时必须先触发 ⇒ TimeoutException。
        // 若注入的超时没有传下去（退回默认 15 秒），客户端会在 300ms 正常返回，PlanAsync 不抛。
        var llm = Client(async ct => { await Task.Delay(300, ct); return "{\"operations\":[]}"; });
        var service = new AutoDreamService(scope.Factory, llm.Object, NullLogger<AutoDreamService>.Instance, null,
            TimeSpan.FromMilliseconds(20));
        var job = new ConsolidationJob
        {
            WorkspaceId = "ws", SessionId = "s", AgentId = "me", AgentTemplateId = "me",
            Metadata = new Dictionary<string, string> { ["mode"] = "deep" }
        };
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => service.PlanAsync(job, "timeout-case", null, default));
        Assert.IsTrue(sw.ElapsedMilliseconds < 5000, $"elapsed={sw.ElapsedMilliseconds}ms");
    }
}
