using PuddingCode.Abstractions;
using PuddingCode.Core;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Security;
using PuddingRealtimeAgent;

namespace PuddingHost.RealtimeDesktop;

/// <summary>
/// 创建绑定到冻结路由（首选 <c>deepseek-flash</c> + <c>responses</c>）的 <see cref="ResponsesLlmGateway"/>。
/// 禁止静默回退到其他云服务商（设计方案 §2）。
/// </summary>
public interface IRealtimeLlmGatewayFactory
{
    Task<ILlmGateway> CreateResponsesGatewayAsync(
        string workspaceId,
        LlmRouteSnapshot frozenRoute,
        CancellationToken ct = default);
}

/// <summary>基于统一 <see cref="ILlmConfigService"/> 与 <see cref="IHttpClientFactory"/> 的 Responses 网关工厂。</summary>
public sealed class ConfiguredResponsesLlmGatewayFactory : IRealtimeLlmGatewayFactory
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILlmConfigService _llmConfigService;
    private readonly IVisualArtifactResolver _visualArtifactResolver;
    private readonly IFileRefStore? _fileRefStore;
    private readonly IKeyVaultService? _keyVaultService;

    public ConfiguredResponsesLlmGatewayFactory(
        IHttpClientFactory httpClientFactory,
        ILlmConfigService llmConfigService,
        IVisualArtifactResolver visualArtifactResolver,
        IFileRefStore? fileRefStore = null,
        IKeyVaultService? keyVaultService = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _llmConfigService = llmConfigService ?? throw new ArgumentNullException(nameof(llmConfigService));
        _visualArtifactResolver = visualArtifactResolver ?? throw new ArgumentNullException(nameof(visualArtifactResolver));
        _fileRefStore = fileRefStore;
        _keyVaultService = keyVaultService;
    }

    public async Task<ILlmGateway> CreateResponsesGatewayAsync(
        string workspaceId,
        LlmRouteSnapshot frozenRoute,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frozenRoute);

        if (!string.Equals(frozenRoute.Protocol, "responses", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Realtime desktop planner requires protocol 'responses', got '{frozenRoute.Protocol ?? "<null>"}'.");
        }

        // Strict lookup on the frozen provider/model only: NEVER silently fall back to another cloud provider.
        var config = _llmConfigService.Resolve(frozenRoute.ProviderId, frozenRoute.ModelId)
            ?? throw new InvalidOperationException(
                $"Frozen LLM route '{frozenRoute.ProviderId}/{frozenRoute.ModelId}' is not configured or enabled. " +
                "Silent fallback to another cloud provider is forbidden.");

        if (string.IsNullOrWhiteSpace(config.Endpoint))
        {
            throw new InvalidOperationException(
                $"Frozen LLM route '{frozenRoute.ProviderId}/{frozenRoute.ModelId}' has no configured endpoint.");
        }

        var apiKey = await ResolveApiKeyAsync(config, ct);
        var llmOptions = new PuddingCode.Platform.Options.LlmOptions(
            config.Endpoint,
            apiKey,
            frozenRoute.ModelId,
            MaxTokens: 1024,
            ReasoningEffort: frozenRoute.ReasoningEffort);

        var network = ModelNetworkScope.Parse(config.NetworkScope);
        HttpClient CreateClient()
        {
            var client = _httpClientFactory.CreateClient(network.ClientName);
            client.Timeout = TimeSpan.FromSeconds(60);
            return client;
        }

        var gateway = new ResponsesLlmGateway(
            CreateClient(),
            llmOptions)
        {
            WorkspaceId = workspaceId,
            VisualArtifactResolver = frozenRoute.SupportsVision ? _visualArtifactResolver : null,
            VisionPolicy = frozenRoute.VisionPolicy,
            ProviderId = frozenRoute.ProviderId,
            CredentialEpoch = "default",
            FileRefStore = frozenRoute.SupportsVision ? _fileRefStore : null,
        };

        if (frozenRoute.SupportsVision && !string.IsNullOrWhiteSpace(apiKey))
        {
            gateway.DeepSeekFilesUploader = new DeepSeekFilesApiClient(
                CreateClient(),
                apiKey, filesEndpoint: gateway.FilesEndpoint);
        }

        return gateway;
    }

    private async Task<string> ResolveApiKeyAsync(LlmConfig config, CancellationToken ct)
    {
#pragma warning disable CS0618 // Fallback read for legacy config entries without KeyVaultId.
        var apiKey = config.ApiKey ?? string.Empty;
#pragma warning restore CS0618

        if (!string.IsNullOrWhiteSpace(config.KeyVaultId)
            && string.IsNullOrWhiteSpace(apiKey)
            && _keyVaultService is not null)
        {
            var secret = await _keyVaultService.GetSecretAsync(config.KeyVaultId, includePlainText: true, ct);
            if (!string.IsNullOrWhiteSpace(secret?.Value))
            {
                apiKey = secret.Value;
            }
            else
            {
                var placeholder = $"{{{{vault:{config.KeyVaultId}}}}}";
                var injected = await _keyVaultService.InjectAsync(placeholder, ct);
                if (!string.Equals(injected, placeholder, StringComparison.Ordinal))
                    apiKey = injected;
            }
        }

        if (!string.IsNullOrWhiteSpace(apiKey)
            && apiKey.Contains("{{vault:", StringComparison.OrdinalIgnoreCase)
            && _keyVaultService is not null)
        {
            apiKey = await PuddingSecretReferences.CredentialReference.ResolveAsync(
                apiKey,
                _keyVaultService.InjectAsync,
                ct);
        }

        return apiKey;
    }
}
