using PuddingCode.Abstractions;
using PuddingCode.Core;
using PuddingCode.Platform.Options;

namespace PuddingRuntime.Services.Llm;

/// <summary>Resolve the exact configured text protocol at bind time. The caller owns each request's client.</summary>
internal static class TextLlmGatewayRegistry
{
    internal delegate ILlmGateway Factory(HttpClient client, LlmOptions options, ProviderCompatConfig? compat);

    internal static Factory? Resolve(string protocol) => protocol switch
    {
        "openai" => static (client, options, compat) => new OpenAiLlmGateway(client, options) { Compat = compat },
        "responses" => static (client, options, _) => new ResponsesLlmGateway(client, options),
        "anthropic" => static (client, options, _) => new AnthropicMessagesLlmGateway(client, options),
        _ => null,
    };
}
