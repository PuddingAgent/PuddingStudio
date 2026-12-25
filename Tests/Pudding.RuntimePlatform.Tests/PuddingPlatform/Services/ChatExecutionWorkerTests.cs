using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatformTests.Services;

[TestClass, TestCategory("Component.PuddingPlatform")]
public sealed class ChatExecutionWorkerTests
{
    [TestMethod]
    public void DefaultOptions_AllowsMoreThanThreeConcurrentTurns()
    {
        var options = new ChatExecutionOptions();
        Assert.AreEqual(ChatExecutionOptions.DefaultMaxConcurrency, options.MaxConcurrency);
        Assert.IsGreaterThanOrEqualTo(12, options.MaxConcurrency);
    }

    [TestMethod]
    public async Task ExecuteAsync_RunsMoreThanThreeIndependentConversationsConcurrently()
    {
        const int concurrentTurns = 5;
        var started = new ConcurrentDictionary<string, bool>();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var leaseStore = new FakeLeaseStore(Enumerable.Range(1, concurrentTurns)
            .Select(i => new ExecutionLease(
                CommandId: $"cmd-{i}",
                WorkerId: ChatExecutionWorker.WorkerId,
                WorkspaceId: "ws-default",
                ConversationId: $"conv-{i}",
                TurnId: $"turn-{i}",
                RunId: $"run-{i}",
                FencingToken: i,
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(2))
            { TraceId = null }));

        var coordinator = new FakeCoordinator(async (lease, ct) =>
        {
            started[lease.ConversationId] = true;
            if (started.Count == concurrentTurns)
                allStarted.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new ExecutionRunOutcome(lease.CommandId, lease.TurnId, lease.RunId, TurnTerminal.Success("ok", null), 1, 1, 1, 1);
        });

        var services = new ServiceCollection();
        services.AddScoped<IExecutionRunCoordinator>(_ => coordinator);
        await using var provider = services.BuildServiceProvider();

        var worker = new ChatExecutionWorker(
            leaseStore,
            new FakeJournal(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChatExecutionWorker>.Instance,
            new ChatExecutionOptions());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        try
        {
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
            Assert.HasCount(concurrentTurns, started);
        }
        finally
        {
            release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_ClampsNonPositiveMaxConcurrencyToOne()
    {
        var executed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseStore = new FakeLeaseStore([
            new ExecutionLease("cmd-1", ChatExecutionWorker.WorkerId, "ws-default", "conv-1", "turn-1", "run-1", 1, DateTimeOffset.UtcNow.AddMinutes(2))
            { TraceId = null }
        ]);
        var coordinator = new FakeCoordinator((lease, _) =>
        {
            executed.TrySetResult(lease.CommandId);
            return Task.FromResult(new ExecutionRunOutcome(lease.CommandId, lease.TurnId, lease.RunId, TurnTerminal.Success("ok", null), 1, 1, 1, 1));
        });

        var services = new ServiceCollection();
        services.AddScoped<IExecutionRunCoordinator>(_ => coordinator);
        await using var provider = services.BuildServiceProvider();

        var worker = new ChatExecutionWorker(
            leaseStore,
            new FakeJournal(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChatExecutionWorker>.Instance,
            new ChatExecutionOptions(MaxConcurrency: 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts.Token);
        try
        {
            Assert.AreEqual("cmd-1", await executed.Task.WaitAsync(TimeSpan.FromSeconds(3), cts.Token));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class FakeLeaseStore(IEnumerable<ExecutionLease> leases) : IExecutionLeaseStore
    {
        private readonly ConcurrentQueue<ExecutionLease> _queue = new(leases);

        public Task<ExecutionLease?> TryAcquireAsync(string workerId, TimeSpan leaseDuration, CancellationToken ct) =>
            Task.FromResult(_queue.TryDequeue(out var lease) ? lease : null);

        public Task<bool> RenewAsync(ExecutionLease lease, TimeSpan leaseDuration, CancellationToken ct) =>
            Task.FromResult(true);

        public Task ReleaseAsync(ExecutionLease lease, RunStatus outcome, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class FakeCoordinator(Func<ExecutionLease, CancellationToken, Task<ExecutionRunOutcome>> handler)
        : IExecutionRunCoordinator
    {
        public Task<ExecutionRunOutcome> ExecuteAsync(ExecutionLease lease, CancellationToken ct) =>
            handler(lease, ct);
    }

    private sealed class FakeJournal : IExecutionJournal
    {
        private static readonly AppendResult Dummy = new(1, 1, 1);

        public Task<AppendResult> StartRunAsync(ExecutionLease lease, string snapshotId, NewConversationEvent startedEvent, CancellationToken ct) =>
            Task.FromResult(Dummy);

        public Task<AppendResult> AppendOutputAsync(ExecutionLease lease, IReadOnlyList<NewConversationEvent> events, CancellationToken ct) =>
            Task.FromResult(Dummy);

        public Task<AppendResult> CommitTerminalAsync(ExecutionLease lease, TurnTerminal terminal, IReadOnlyList<NewConversationEvent> pendingEvents, CancellationToken ct) =>
            Task.FromResult(Dummy);

        public Task<AppendResult?> TryCommitInfrastructureFailureAsync(ExecutionLease lease, TurnTerminal terminal, IReadOnlyList<NewConversationEvent> pendingEvents, CancellationToken ct) =>
            Task.FromResult<AppendResult?>(Dummy);

        public Task<ExecutionParkResult?> ParkForChildrenAsync(ExecutionLease lease, TurnTerminal deferredTerminal, IReadOnlyList<NewConversationEvent> pendingEvents, CancellationToken ct) =>
            Task.FromResult<ExecutionParkResult?>(null);

        public Task<ExecutionParkFinalizeResult?> TryFinalizeWaitingTurnAsync(string parentTurnId, CancellationToken ct) =>
            Task.FromResult<ExecutionParkFinalizeResult?>(null);
    }
}
