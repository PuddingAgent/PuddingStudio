using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Platform;

namespace PuddingMemoryEngine.Services;

/// <summary>
/// LLM 调用封装器：提供带超时的 LLM 调用。
/// 从 SubconsciousOrchestrator 提取，消除上帝类（审计 P0 #5）。
/// </summary>
public sealed class SubconsciousLlmInvoker
{
    /// <summary>
    /// 未显式指定超时时的默认预算（15 秒）。
    /// 调用方按 stage 的输入体量可显式放宽（见 <see cref="AutoDreamService.DefaultPlanTimeout"/>）。
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly IMemoryLlmClient _memoryLlmClient;
    private readonly ILogger _logger;

    public SubconsciousLlmInvoker(IMemoryLlmClient memoryLlmClient, ILogger logger)
    {
        _memoryLlmClient = memoryLlmClient;
        _logger = logger;
    }

    /// <summary>
    /// 带超时的 LLM Chat 调用；超时返回 null 并记日志，调用方自行取消则原样抛出。
    /// </summary>
    /// <param name="timeout">为空时使用 <see cref="DefaultTimeout"/>。</param>
    public async Task<string?> ChatWithTimeoutAsync(
        string systemPrompt,
        string userPrompt,
        MemoryLlmConfig memoryLlmConfig,
        string stage,
        int? round,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            return await _memoryLlmClient.ChatWithConfigAsync(
                systemPrompt,
                userPrompt,
                memoryLlmConfig,
                tools: null,
                ct: timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "[Subconscious][RecallAugmented] LLM timeout stage={Stage} round={Round} timeoutSeconds={TimeoutSeconds}",
                stage,
                round?.ToString() ?? "-",
                effectiveTimeout.TotalSeconds);
            return null;
        }
    }
}
