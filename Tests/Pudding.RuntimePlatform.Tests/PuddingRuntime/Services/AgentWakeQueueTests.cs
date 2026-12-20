using Microsoft.Extensions.Logging.Abstractions;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class AgentWakeQueueTests
{
    private static AgentWakeQueue CreateQueue() => new(NullLogger<AgentWakeQueue>.Instance);

    // ── 基础入队/出队 ──

    [TestMethod]
    public async Task EnqueueAndDequeue_SingleAgent()
    {
        var queue = CreateQueue();
        var agentId = "agent-1";
        var ct = CancellationToken.None;

        await queue.EnqueueAsync(agentId, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), ct);
        Assert.AreEqual(1, await queue.CountAsync(ct));

        // 立即出队 — EarliestWakeAt 是 now+30s，所以不应出队
        var tooEarly = await queue.TryDequeueAsync(ct);
        Assert.IsNull(tooEarly);

        // 等待 31 秒后再试
        await Task.Delay(100); // 远小于30s，仍不应出队
        tooEarly = await queue.TryDequeueAsync(ct);
        Assert.IsNull(tooEarly);
    }

    [TestMethod]
    public async Task EnqueueAsync_ReplacesExistingAgent()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnqueueAsync("agent-1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), ct);
        await queue.EnqueueAsync("agent-1", TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), ct);

        // 同一 agent 只保留一条
        Assert.AreEqual(1, await queue.CountAsync(ct));
    }

    // ── EnsureDefaultAsync (P0: 多 Agent 默认心跳) ──

    [TestMethod]
    public async Task EnsureDefaultAsync_AddsAgentWhenQueueIsEmpty()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnsureDefaultAsync("agent-default", ct);

        Assert.AreEqual(1, await queue.CountAsync(ct));
        Assert.IsTrue(await queue.IsInQueueAsync("agent-default", ct));
    }

    [TestMethod]
    public async Task EnsureDefaultAsync_IdempotentForSameAgent()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnsureDefaultAsync("agent-1", ct);
        await queue.EnsureDefaultAsync("agent-1", ct);

        Assert.AreEqual(1, await queue.CountAsync(ct));
    }

    /// <summary>
    /// 回归：队列按 LatestWakeAt 排序，而到期由 EarliestWakeAt 判定。
    /// 只检查队首会让「优先级最高但尚未到期」的条目阻塞其后已到期的条目。
    /// </summary>
    [TestMethod]
    public async Task TryDequeueAsync_NotYetDueHead_DoesNotBlockReadyEntryBehindIt()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        // 队首：EarliestWakeAt 与 LatestWakeAt 都是 1 小时后 → 优先级最高（排在队首），但远未到期
        await queue.EnqueueAsync(
            "agent-head-not-due",
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(1),
            ct);

        // 其后：1.2 秒后即可唤醒，但 LatestWakeAt（2 小时）远大于队首 → 排序在后
        await queue.EnqueueAsync(
            "agent-ready-behind",
            TimeSpan.FromMilliseconds(1200),
            TimeSpan.FromHours(2),
            ct);

        Assert.AreEqual(2, await queue.CountAsync(ct));

        // t≈0：两条都未到期
        Assert.IsNull(await queue.TryDequeueAsync(ct));

        await Task.Delay(1800);

        var picked = await queue.TryDequeueAsync(ct);

        Assert.IsNotNull(picked, "队首未到期不应阻塞其后已到期的条目");
        Assert.AreEqual("agent-ready-behind", picked!.AgentId);
        Assert.AreEqual(1, await queue.CountAsync(ct));
        Assert.IsTrue(await queue.IsInQueueAsync("agent-head-not-due", ct));
    }

    [TestMethod]
    public async Task EnsureDefaultAsync_MultipleAgents()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnsureDefaultAsync("agent-1", ct);
        await queue.EnsureDefaultAsync("agent-2", ct);
        await queue.EnsureDefaultAsync("agent-3", ct);

        Assert.AreEqual(3, await queue.CountAsync(ct));
    }

    [TestMethod]
    public async Task EnsureDefaultAsync_DoesNotOverrideCustomSleep()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        // Agent calls sleep with custom interval
        await queue.EnqueueAsync("agent-1", TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300), ct);

        // EnsureDefaultAsync should not override
        await queue.EnsureDefaultAsync("agent-1", ct);

        Assert.AreEqual(1, await queue.CountAsync(ct));
        var req = await queue.GetWakeRequestAsync("agent-1", ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(TimeSpan.FromSeconds(120), req.MinIdle);
    }

    // ── EnqueueRetryAsync (P3: 指数退避重试) ──

    [TestMethod]
    public async Task EnqueueRetryAsync_EnqueuesWithBackoffDelay()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        Assert.AreEqual(0, await queue.CountAsync(ct));

        // First retry: 30s delay
        var result = await queue.EnqueueRetryAsync("agent-1", 0, ct);
        Assert.IsTrue(result);
        Assert.AreEqual(1, await queue.CountAsync(ct));

        var req = await queue.GetWakeRequestAsync("agent-1", ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(TimeSpan.FromSeconds(30), req.MinIdle);
    }

    [TestMethod]
    public async Task EnqueueRetryAsync_SecondRetryUses60s()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        var result = await queue.EnqueueRetryAsync("agent-1", 1, ct);
        Assert.IsTrue(result);

        var req = await queue.GetWakeRequestAsync("agent-1", ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(TimeSpan.FromSeconds(60), req.MinIdle);
    }

    [TestMethod]
    public async Task EnqueueRetryAsync_ThirdRetryUses120s()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        var result = await queue.EnqueueRetryAsync("agent-1", 2, ct);
        Assert.IsTrue(result);

        var req = await queue.GetWakeRequestAsync("agent-1", ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(TimeSpan.FromSeconds(120), req.MinIdle);
    }

    [TestMethod]
    public async Task EnqueueRetryAsync_ExceedsMaxRetries_ReturnsFalse()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        var result = await queue.EnqueueRetryAsync("agent-1", 3, ct); // 3 = MaxRetryCount
        Assert.IsFalse(result);
        Assert.AreEqual(0, await queue.CountAsync(ct));
    }

    [TestMethod]
    public async Task EnqueueRetryAsync_BeyondMaxRetries_ReturnsFalse()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        var result = await queue.EnqueueRetryAsync("agent-1", 5, ct);
        Assert.IsFalse(result);
    }

    // ── ClearAsync ──

    [TestMethod]
    public async Task ClearAsync_RemovesAgentFromQueue()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnqueueAsync("agent-1", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), ct);
        Assert.AreEqual(1, await queue.CountAsync(ct));

        await queue.ClearAsync("agent-1", ct);
        Assert.AreEqual(0, await queue.CountAsync(ct));
    }

    [TestMethod]
    public async Task ClearAsync_NonExistentAgent_NoError()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.ClearAsync("ghost-agent", ct);
        Assert.AreEqual(0, await queue.CountAsync(ct));
    }

    // ── NotifyUserActivityAsync ──

    [TestMethod]
    public async Task NotifyUserActivityAsync_RemovesAgent()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnqueueAsync("agent-1", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), ct);
        await queue.NotifyUserActivityAsync("agent-1", ct);

        Assert.AreEqual(0, await queue.CountAsync(ct));
    }

    // ── RemoveAsync ──

    [TestMethod]
    public async Task RemoveAsync_RemovesAgent()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;

        await queue.EnqueueAsync("agent-1", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), ct);
        await queue.EnqueueAsync("agent-2", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), ct);
        Assert.AreEqual(2, await queue.CountAsync(ct));

        await queue.RemoveAsync("agent-1", ct);
        Assert.AreEqual(1, await queue.CountAsync(ct));
        Assert.IsFalse(await queue.IsInQueueAsync("agent-1", ct));
        Assert.IsTrue(await queue.IsInQueueAsync("agent-2", ct));
    }

    // ── IsInQueueAsync / GetWakeRequestAsync ──

    [TestMethod]
    public async Task IsInQueueAsync_ReturnsFalseForUnknownAgent()
    {
        var queue = CreateQueue();
        Assert.IsFalse(await queue.IsInQueueAsync("unknown", CancellationToken.None));
    }

    [TestMethod]
    public async Task GetWakeRequestAsync_ReturnsNullForUnknownAgent()
    {
        var queue = CreateQueue();
        Assert.IsNull(await queue.GetWakeRequestAsync("unknown", CancellationToken.None));
    }

    // ── R7: Skip re-enqueue (prevent silent drop from wake queue) ──

    [TestMethod]
    public async Task DequeueThenReEnqueue_PreservesCustomMaxIdle()
    {
        // Simulates the fix: after TryDequeueAsync removes an agent,
        // calling EnqueueAsync re-adds it with the same MaxIdle preserved.
        var queue = CreateQueue();
        var ct = CancellationToken.None;
        var agentId = "agent-skip";
        var originalMin = TimeSpan.FromSeconds(60);
        var originalMax = TimeSpan.FromSeconds(300);

        await queue.EnqueueAsync(agentId, originalMin, originalMax, ct);
        Assert.IsTrue(await queue.IsInQueueAsync(agentId, ct));

        // Dequeue is not immediately ready (EarliestWakeAt = now+60s)
        var dequeued = await queue.TryDequeueAsync(ct);
        Assert.IsNull(dequeued, "Should not be ready before EarliestWakeAt");
        Assert.AreEqual(1, await queue.CountAsync(ct));

        // Now simulate removing (like ClearAsync) and re-enqueue with MinIdle clamped
        await queue.ClearAsync(agentId, ct);
        Assert.AreEqual(0, await queue.CountAsync(ct));

        // Re-enqueue with skipDelay (min 30s) and original MaxIdle
        var skipDelay = TimeSpan.FromSeconds(30);
        await queue.EnqueueAsync(agentId, skipDelay, originalMax, ct);
        Assert.AreEqual(1, await queue.CountAsync(ct));

        var req = await queue.GetWakeRequestAsync(agentId, ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(skipDelay, req.MinIdle, "MinIdle should be the skip delay");
        Assert.AreEqual(originalMax, req.MaxIdle, "MaxIdle should be preserved from original");
    }

    [TestMethod]
    public async Task ReEnqueueWithShortMinIdle_ClampsTo30Seconds()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;
        var agentId = "agent-short-min";
        var shortMin = TimeSpan.FromSeconds(10);
        var originalMax = TimeSpan.FromSeconds(60);
        var now = DateTime.UtcNow;

        // First enqueue with short min
        await queue.EnqueueAsync(agentId, shortMin, originalMax, ct);

        // Clear and re-enqueue with clamped skip delay
        await queue.ClearAsync(agentId, ct);
        var skipDelay = shortMin < TimeSpan.FromSeconds(30)
            ? TimeSpan.FromSeconds(30)
            : shortMin;
        await queue.EnqueueAsync(agentId, skipDelay, originalMax, ct);

        var req = await queue.GetWakeRequestAsync(agentId, ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(TimeSpan.FromSeconds(30), req.MinIdle, "MinIdle should be clamped to 30s");
        Assert.IsTrue(req.EarliestWakeAt >= now.Add(TimeSpan.FromSeconds(30)),
            "EarliestWakeAt should be at least 30s from now");

        // Immediately after re-enqueue, agent should NOT be dequeuable
        // (EarliestWakeAt is 30s in the future)
        var early = await queue.TryDequeueAsync(ct);
        Assert.IsNull(early, "Should not dequeue immediately after re-enqueue with 30s delay");
    }

    [TestMethod]
    public async Task ConsecutiveSkipCycles_PushEarliestWakeAtFurther()
    {
        // Anti-hot-loop: each skip cycle should push EarliestWakeAt and prevent immediate re-dequeue
        var queue = CreateQueue();
        var ct = CancellationToken.None;
        var agentId = "agent-hotloop";
        var shortMin = TimeSpan.FromSeconds(5);
        var customMax = TimeSpan.FromSeconds(300);

        // Enqueue with short min (would normally be ready in 5s)
        await queue.EnqueueAsync(agentId, shortMin, customMax, ct);

        // First skip cycle: clear + re-enqueue with clamped 30s
        await queue.ClearAsync(agentId, ct);
        var skipDelay1 = shortMin < TimeSpan.FromSeconds(30)
            ? TimeSpan.FromSeconds(30)
            : shortMin;
        await queue.EnqueueAsync(agentId, skipDelay1, customMax, ct);

        var req1 = await queue.GetWakeRequestAsync(agentId, ct);
        Assert.IsNotNull(req1);
        var firstEarliestWake = req1.EarliestWakeAt;

        // Verify not immediately dequeuable
        Assert.IsNull(await queue.TryDequeueAsync(ct));

        // Second skip cycle: clear + re-enqueue again
        await queue.ClearAsync(agentId, ct);
        var skipDelay2 = skipDelay1 < TimeSpan.FromSeconds(30)
            ? TimeSpan.FromSeconds(30)
            : skipDelay1;
        await queue.EnqueueAsync(agentId, skipDelay2, customMax, ct);

        var req2 = await queue.GetWakeRequestAsync(agentId, ct);
        Assert.IsNotNull(req2);
        Assert.IsTrue(req2.EarliestWakeAt >= firstEarliestWake,
            "Second re-enqueue should push EarliestWakeAt at least as far as first");

        // Still not dequeuable
        Assert.IsNull(await queue.TryDequeueAsync(ct));

        // Custom MaxIdle preserved through all cycles
        Assert.AreEqual(customMax, req2.MaxIdle);
    }

    [TestMethod]
    public async Task SkipReEnqueue_PreservesCustomAgentInQueue()
    {
        // Verifies that after skip-style re-enqueue, EnsureDefaultAsync does not override
        var queue = CreateQueue();
        var ct = CancellationToken.None;
        var agentId = "agent-custom-preserved";
        var customMin = TimeSpan.FromSeconds(120);
        var customMax = TimeSpan.FromSeconds(600);

        // Custom sleep registration
        await queue.EnqueueAsync(agentId, customMin, customMax, ct);

        // Simulate skip: clear and re-enqueue
        await queue.ClearAsync(agentId, ct);
        var skipDelay = customMin < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : customMin;
        await queue.EnqueueAsync(agentId, skipDelay, customMax, ct);

        // EnsureDefaultAsync should NOT override (agent is in queue)
        await queue.EnsureDefaultAsync(agentId, ct);

        var req = await queue.GetWakeRequestAsync(agentId, ct);
        Assert.IsNotNull(req);
        Assert.AreEqual(customMax, req.MaxIdle, "Custom MaxIdle should survive EnsureDefaultAsync");
    }

    // ── 并发安全 ──

    [TestMethod]
    public async Task ConcurrentEnqueue_MultipleAgents_ThreadSafe()
    {
        var queue = CreateQueue();
        var ct = CancellationToken.None;
        var agents = Enumerable.Range(0, 10).Select(i => $"agent-{i}").ToList();

        var tasks = agents.Select(a =>
            queue.EnqueueAsync(a, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), ct));
        await Task.WhenAll(tasks);

        Assert.AreEqual(10, await queue.CountAsync(ct));
    }
}
