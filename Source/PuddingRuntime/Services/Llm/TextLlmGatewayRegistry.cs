using PuddingCode.Abstractions;
using PuddingCode.Platform.Options;

namespace PuddingRuntime.Services.Llm;

/// <summary>Resolve the exact configured text protocol at bind time. The caller owns each request's client.</summary>
internal static class TextLlmGatewayRegistry
{
    internal delegate ILlmGateway Factory(HttpClient client, LlmOptions options, ProviderCompatConfig? compat);

    internal static Factory? Resolve(string protocol, ILlmGatewayFactory gateways) => protocol switch
    {
        "openai" => (client, options, compat) => gateways.CreateOpenAi(client, options, compat),
        "responses" => (client, options, _) => gateways.CreateResponses(client, options),
        "anthropic" => (client, options, _) => gateways.CreateAnthropic(client, options),
        _ => null,
    };
}
