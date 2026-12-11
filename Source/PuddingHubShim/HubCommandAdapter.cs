using System.Text;
using System.Text.Json;
using PuddingAgentHub.Contracts;

namespace PuddingHubShim;

public enum HubChannel { Mcp, Skill, Terminal }

/// <summary>Negotiated at mount time. A rejected Hub operation is never retried on another channel.</summary>
public sealed record HubMountCapabilities(bool McpMounted, bool SkillLoaded, bool ScopedCommandAvailable, bool TerminalSupported)
{
    public HubChannel? Preferred => McpMounted ? HubChannel.Mcp :
        SkillLoaded && ScopedCommandAvailable ? HubChannel.Skill :
        TerminalSupported ? HubChannel.Terminal : null;
}

/// <summary>Transport-independent command surface for an already authenticated turn.</summary>
public sealed class HubCommandAdapter(IHubTurnEndpoint endpoint)
{
    public JsonElement Invoke(string command, string arguments)
    {
        if (arguments is null || Encoding.UTF8.GetByteCount(arguments) > 128_000)
            throw new HubException(HubError.InvalidRequest);
        try
        {
            return command switch
            {
                "hub_whoami" => NoArgs(arguments, endpoint.WhoAmI),
                "hub_list_peers" => NoArgs(arguments, endpoint.ListPeers),
                "hub_send_message" => Result(endpoint.Send(Parse<HubSendRequest>(arguments))),
                "hub_read_inbox" => Result(endpoint.ReadInbox(Parse<InboxArgs>(arguments).Limit)),
                "hub_ack" => Ack(Parse<AckArgs>(arguments)),
                _ => throw new HubException(HubError.InvalidRequest)
            };
        }
        catch (JsonException) { throw new HubException(HubError.InvalidRequest); }
    }

    private static T Parse<T>(string arguments) where T : class =>
        JsonSerializer.Deserialize<T>(arguments, HubWire.Json) ?? throw new HubException(HubError.InvalidRequest);

    private static JsonElement NoArgs<T>(string arguments, Func<T> read)
    {
        Parse<EmptyArgs>(arguments);
        return Result(read());
    }

    private JsonElement Ack(AckArgs request)
    {
        endpoint.Acknowledge(request.MessageId);
        return Result(new { acknowledged = true });
    }

    private static JsonElement Result<T>(T value) => JsonSerializer.SerializeToElement(value, HubWire.Json);
    private sealed record EmptyArgs;
    private sealed record InboxArgs(int Limit = 50);
    private sealed record AckArgs(string MessageId);
}
