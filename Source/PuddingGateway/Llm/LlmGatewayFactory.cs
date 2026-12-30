using PuddingCode.Abstractions;
using PuddingCode.Core;
using PuddingCode.Platform.Options;

namespace PuddingGateway.Llm;

public sealed class LlmGatewayFactory : ILlmGatewayFactory
{
    public ILlmGateway CreateOpenAi(HttpClient client, LlmOptions options, ProviderCompatConfig? compat,
        LlmGatewayMedia? media = null)
        => new OpenAiLlmGateway(client, options)
        {
            Compat = compat,
            VisualArtifactResolver = media?.VisualArtifactResolver,
            AudioArtifactResolver = media?.AudioArtifactResolver,
            VisionPolicy = media?.VisionPolicy,
            WorkspaceId = media?.WorkspaceId,
        };

    public ILlmGateway CreateResponses(HttpClient client, LlmOptions options, LlmGatewayMedia? media = null,
        Func<HttpClient>? createFilesClient = null, IFileRefStore? fileRefStore = null, string? providerId = null)
    {
        var gateway = new ResponsesLlmGateway(client, options)
        {
            VisualArtifactResolver = media?.VisualArtifactResolver,
            AudioArtifactResolver = media?.AudioArtifactResolver,
            VisionPolicy = media?.VisionPolicy,
            WorkspaceId = media?.WorkspaceId,
        };
        if (createFilesClient is not null)
        {
            // ADR-077：文件与推理走同一服务商。未注册 store 时仍可上传即用。
            gateway.DeepSeekFilesUploader = new DeepSeekFilesApiClient(
                createFilesClient(), options.ApiKey, filesEndpoint: gateway.FilesEndpoint);
            gateway.FileRefStore = fileRefStore;
            gateway.ProviderId = providerId;
            gateway.CredentialEpoch = "default";
        }

        return gateway;
    }

    public ILlmGateway CreateAnthropic(HttpClient client, LlmOptions options, LlmGatewayMedia? media = null)
        => new AnthropicMessagesLlmGateway(client, options)
        {
            VisualArtifactResolver = media?.VisualArtifactResolver,
            VisionPolicy = media?.VisionPolicy,
            WorkspaceId = media?.WorkspaceId,
        };
}
