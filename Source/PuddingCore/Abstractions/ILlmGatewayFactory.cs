using PuddingCode.Core;
using PuddingCode.Platform.Options;

namespace PuddingCode.Abstractions;

/// <summary>调用方选择协议和网络出口，适配器为每次调用创建独立的网关。</summary>
public interface ILlmGatewayFactory
{
    ILlmGateway CreateOpenAi(HttpClient client, LlmOptions options, ProviderCompatConfig? compat,
        LlmGatewayMedia? media = null);

    ILlmGateway CreateResponses(HttpClient client, LlmOptions options, LlmGatewayMedia? media = null,
        Func<HttpClient>? createFilesClient = null, IFileRefStore? fileRefStore = null, string? providerId = null);

    ILlmGateway CreateAnthropic(HttpClient client, LlmOptions options, LlmGatewayMedia? media = null);
}

/// <summary>按本次冻结路由筛选后的媒体能力。纯文本调用无需提供。</summary>
public sealed record LlmGatewayMedia(
    string WorkspaceId,
    VisionRequestPolicy? VisionPolicy,
    IVisualArtifactResolver? VisualArtifactResolver,
    IAudioArtifactResolver? AudioArtifactResolver);
