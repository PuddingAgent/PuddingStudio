using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Observability;
using PuddingCode.Platform;

namespace PuddingPlatform.Services.AgentChat;

public sealed record ChatExecutionOptions(
    int MaxConcurrency = ChatExecutionOptions.DefaultMaxConcurrency,
    int RecoveryBackoffSeconds = 12)
{
    /// <summary>
    /// Default global concurrent chat turns across workspaces/agents.
    /// CLI-integrated agents routinely run multi-minute autonomous turns, so a
    /// low cap (previously 3) starves unrelated agents and workspaces.
    /// </summary>
    public const int DefaultMaxConcurrency = 12;

    public PuddingCode.Runtime.CommandRecovery? CreateRecovery(ExecutionLease lease) =>
        lease.AttemptCount == 1
            ? new(lease.CommandId, lease.RunId, TimeSpan.FromSeconds(Math.Clamp(RecoveryBackoffSeconds, 10, 15)))
            : null;
}

/// <summary>
/// ADR-059: Chat Execution Worker v5 — passes real ExecutionLease to Coordinator.
/// No longer extracts lease.Command; Coordinator receives the full Lease from Worker.
/// Per-conversation SessionLock is retained as optimization; DB active-run constraint
/// is the correctness source.
/// </summary>
public sealed class ChatExecutionWorker : BackgroundService
{
    private const int IdlePollDelayMs = 2_000;
    public const string WorkerId = "chat-execution-worker";

    private readonly IExecutionLeaseStore _leaseStore;
    private readonly IExecutionJournal _journal;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ChatExecutionWorker> _logger;
    private readonly int _maxConcurrency;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new();

    public ChatExecutionWorker(
        IExecutionLeaseStore leaseStore,
        IExecutionJournal journal,
        IServiceScopeFactory scopeFactory,
        ILogger<ChatExecutionWorker> logger,
        ChatExecutionOptions options)
    {
        _leaseStore = leaseStore;
        _journal = journal;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _maxConcurrency = Math.Max(1, options.MaxConcurrency);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[ChatWorker] Started v5 maxConcurrency={Max}", _maxConcurrency);

        var running = new ConcurrentDictionary<string, Task>();
        var duration = TimeSpan.FromMinutes(2);
        var saturated = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var entry in running.Where(x => x.Value.IsCompleted).ToArray())
                {
                    if (!running.TryRemove(entry.Key, out var completedTask))
                        continue;

                    try
                    {
                        await completedTask;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex,
                            "[ChatWorker] Observed unexpected task escape command={CommandId}",
                            entry.Key);
                    }
                }

                while (running.Count < _maxConcurrency)
                {
                    var lease = await _leaseStore.TryAcquireAsync(
                        WorkerId, duration, stoppingToken);
                    if (lease is null) break;

                    var task = ProcessWithSessionLockAsync(lease, stoppingToken);
                    running.TryAdd(lease.CommandId, task);
                }

                if (running.Count >= _maxConcurrency)
                {
                    if (!saturated)
                    {
                        saturated = true;
                        _logger.LogWarning(
                            "[ChatWorker] Concurrency limit reached active={Active} max={Max}; additional pending turns will queue until a slot frees",
                            running.Count, _maxConcurrency);
                    }
                }
                else if (saturated)
                {
                    saturated = false;
                    _logger.LogInformation(
                        "[ChatWorker] Concurrency pressure cleared active={Active} max={Max}",
                        running.Count, _maxConcurrency);
                }

                await Task.Delay(IdlePollDelayMs, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[ChatWorker] Poll error");
                await Task.Delay(IdlePollDelayMs, stoppingToken);
            }
        }

        _logger.LogInformation("[ChatWorker] Stopping, {Count} running", running.Count);
        await Task.WhenAll(running.Values);
        _logger.LogInformation("[ChatWorker] Stopped");
    }

    private async Task ProcessWithSessionLockAsync(
        ExecutionLease lease, CancellationToken stoppingToken)
    {
        var sessionLock = _sessionLocks.GetOrAdd(
            lease.ConversationId, _ => new SemaphoreSlim(1, 1));
        await sessionLock.WaitAsync(stoppingToken);
        try
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var coordinator = scope.ServiceProvider
                    .GetRequiredService<IExecutionRunCoordinator>();

                // RuntimeTraceContext scope — 使 coordinator 执行期间 RuntimeTraceContextAccessor.Current 可用。
                // trace 稳定透传 lease.TraceId；历史命令（步骤1之前生成、无 trace_id）由 CreateNew 生成新 trace。
                var trace = lease.TraceId is { Length: > 0 }
                    ? new RuntimeTraceContext
                    {
                        TraceId = lease.TraceId,
                        CorrelationId = lease.TraceId,
                        SessionId = lease.ConversationId,
                        WorkspaceId = lease.WorkspaceId,
                        ExecutionId = lease.RunId,
                    }
                    : RuntimeTraceContext.CreateNew(
                        sessionId: lease.ConversationId,
                        workspaceId: lease.WorkspaceId,
                        executionId: lease.RunId);
                using var traceScope = RuntimeTraceContextAccessor.Scope(trace);

                // Pass real Lease through — Coordinator must NOT recreate it
                var outcome = await coordinator.ExecuteAsync(lease, stoppingToken);
                _logger.LogInformation(
                    "[ChatWorker] Run finished run={RunId} kind={Kind} seq={Seq}",
                    outcome.RunId, outcome.Terminal.Kind, outcome.TerminalSequence);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Worker 关停打断了协调器执行且未提交 Turn 终态：中止回退（可重试）。
                await _leaseStore.ReleaseAsync(lease, RunStatus.LeaseLost, CancellationToken.None);
            }
            catch (Exception ex)
            {
                var errorId = Guid.NewGuid().ToString("N")[..12];
                _logger.LogError(ex,
                    "[ChatWorker] Execution escaped coordinator run={RunId} command={CommandId} errorId={ErrorId}",
                    lease.RunId, lease.CommandId, errorId);

                try
                {
                    await _journal.TryCommitInfrastructureFailureAsync(
                        lease,
                        TurnTerminal.Failure(
                            "execution_infrastructure_error",
                            $"Execution infrastructure failed. errorId={errorId}"),
                        [],
                        CancellationToken.None);
                }
                catch (Exception commitEx)
                {
                    _logger.LogCritical(commitEx,
                        "[ChatWorker] Failed to close escaped run={RunId} command={CommandId} errorId={ErrorId}",
                        lease.RunId, lease.CommandId, errorId);
                }
            }
        }
        finally
        {
            sessionLock.Release();
        }
    }
}
