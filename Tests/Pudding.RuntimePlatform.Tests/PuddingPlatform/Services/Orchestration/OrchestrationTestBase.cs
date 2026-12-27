using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Orchestration;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Orchestration;

namespace PuddingPlatformTests.Services.Orchestration;

public abstract class OrchestrationTestBase
{
    private PlatformTestDatabase _database = null!;
    protected PlatformDbContextFactory DbFactory => _database.Factory;
    protected MutableTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 8, 9, 12, 0, 0, TimeSpan.Zero));
    protected RecordingSignal Signal { get; } = new();
    protected SqliteAgentOrchestrationStore Store { get; private set; } = null!;

    [TestInitialize]
    public async Task InitializeStoreAsync()
    {
        _database = new PlatformTestDatabase(GetType().Name);
        await _database.InitializeAsync(db => AgentOrchestrationSchemaBootstrapper.EnsureCreatedAsync(db));
        Store = CreateStore();
    }

    [TestCleanup]
    public void CleanupStore() => _database?.Dispose();

    protected SqliteAgentOrchestrationStore CreateStore(IAgentOrchestrationCommittedEventSignal? eventSignal = null)
        => new(
            DbFactory,
            new AgentOrchestrationGraphCompiler(),
            eventSignal ?? Signal,
            Clock,
            NullLogger<SqliteAgentOrchestrationStore>.Instance);

    protected sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan duration) => _utcNow += duration;
    }

    protected sealed class RecordingSignal : IAgentOrchestrationCommittedEventSignal
    {
        public List<long> Heads { get; } = [];
        public ValueTask WaitForChangeAsync(string runId, long knownHead, CancellationToken ct)
            => ValueTask.CompletedTask;
        public void Signal(string runId, long committedThroughSequence)
            => Heads.Add(committedThroughSequence);
    }
}
