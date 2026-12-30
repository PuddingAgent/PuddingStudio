using PuddingCode.Platform;
using PuddingCode.Runtime;

namespace PuddingRuntime.Services;

internal sealed class TurnModelSettings(AgentTurnOrchestrator services)
{
    /// <summary>
    /// 解析 Runtime 有效 LLM 配置：
    /// - 优先使用上游已提供的 ApiKey（兼容旧链路）；
    /// - 当仅有 KeyVaultId 时，优先按 KeyVaultId 读取，再回退 {{vault:...}} 注入；
    /// - 当 ApiKey 是 {{vault:...}} 占位符时，调用 InjectAsync 解析。
    /// </summary>
    internal async Task<LlmConfig?> ResolveLlmConfigAsync(LlmConfig? config, CancellationToken ct)
    {
        if (config is null)
        {
            throw new InvalidOperationException(
                "Agent LLM config is null. The Agent instance manifest must explicitly configure " +
                "preferredProviderId and preferredModelId. No default or fallback model is selected.");
        }

        var apiKey = config.ApiKey;

        if (!string.IsNullOrWhiteSpace(config.KeyVaultId))
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                try
                {
                    var byId = await services._keyVaultService.GetSecretAsync(config.KeyVaultId, includePlainText: true, ct);
                    if (!string.IsNullOrWhiteSpace(byId?.Value))
                        apiKey = byId.Value;
                }
                catch (Exception ex)
                {
                    services._logger.LogWarning(
                        ex,
                        "[AgentExec] Resolve key by KeyVaultId failed keyVaultId={KeyVaultId}",
                        config.KeyVaultId);
                }

                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    var placeholder = $"{{{{vault:{config.KeyVaultId}}}}}";
                    var injected = await services._keyVaultService.InjectAsync(placeholder, ct);
                    if (!string.Equals(injected, placeholder, StringComparison.Ordinal))
                        apiKey = injected;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(apiKey)
            && apiKey.Contains("{{vault:", StringComparison.OrdinalIgnoreCase))
        {
            apiKey = await PuddingSecretReferences.CredentialReference.ResolveAsync(apiKey, services._keyVaultService.InjectAsync, ct);
        }

        if (string.Equals(apiKey, config.ApiKey, StringComparison.Ordinal))
            return config;

        return config with { ApiKey = apiKey };
    }

    internal static LlmInvocationProfile RequireInvocationProfile(RuntimeDispatchRequest request)
        => request.LlmProfile
            ?? throw new InvalidOperationException(
                $"Runtime dispatch for agent '{request.AgentInstanceId ?? "(unknown)"}' is missing LlmProfile. " +
                "The invocation boundary must resolve provider/profile/model before execution.");

    internal static LlmConfig? ApplyTurnModelSettings(
        RuntimeDispatchRequest request, AgentTemplateDefinition template, LlmConfig? effectiveLlmConfig)
    {
        // 思考强度：本轮手动档位（CallerLlmSnapshot）> 模板配置 > 已解析配置 > 产品默认 high。
        // 决策收口到 ReasoningEffortPolicy：非法值跳过而不抛错，避免一个拼错让整轮失败。
        var supportsReasoning = request.CallerLlmSnapshot?.CapabilityTags
            .Contains(ReasoningEffortPolicy.ReasoningCapabilityTag, StringComparer.OrdinalIgnoreCase) == true;
        var effortDecision = ReasoningEffortPolicy.Resolve(
            request.CallerLlmSnapshot?.ReasoningEffort,
            template.ReasoningEffort,
            effectiveLlmConfig?.ReasoningEffort,
            useProductDefault: supportsReasoning);
        if (effortDecision.Effort is not null)
            effectiveLlmConfig = (effectiveLlmConfig ?? new LlmConfig()) with { ReasoningEffort = effortDecision.Effort };

        // 单轮输出口径收敛：MaxOutputTokens 登记的是模型最大输出**能力**（deepseek-flash 393,216），
        // 而本轮真实申请的 max_tokens 与窗口预留必须共用同一个数；否则前台预留（64,000）与
        // 终态后维护/压缩判据（393,216）会各算一套有效窗口，同一次请求出现两套水位。
        if (effectiveLlmConfig is not null)
            effectiveLlmConfig = effectiveLlmConfig with
            {
                MaxOutputTokens = LlmReplyBudget.ResolveRequestTokens(effectiveLlmConfig.MaxOutputTokens),
            };
        return effectiveLlmConfig;
    }
}
