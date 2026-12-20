using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingAgentHub.Contracts;
using PuddingHubShim;
using System.Text.Json;

namespace PuddingHubShimTests;

[TestClass]
[TestCategory("Component.PuddingHubShim")]
[TestCategory("Domain.Governance")]
public class HubCommandAdapterTests
{
    [TestMethod]
    [DataRow(true, true, true, true, HubChannel.Mcp)]
    [DataRow(false, true, true, true, HubChannel.Skill)]
    [DataRow(false, true, false, true, HubChannel.Terminal)]
    [DataRow(false, false, true, true, HubChannel.Terminal)]
    public void NegotiatesOnlyUsableChannels(bool mcp, bool skill, bool command, bool terminal, HubChannel expected)
    {
        Assert.AreEqual(expected, new HubMountCapabilities(mcp, skill, command, terminal).Preferred);
    }

    [TestMethod]
    public void MissingScopedCommandDoesNotAdvertiseSkillMessaging() =>
        Assert.IsNull(new HubMountCapabilities(false, true, false, false).Preferred);

    [TestMethod]
    [DataRow("""{"operationId":"op","to":"B","text":"hi","from":"C"}""")]
    [DataRow("""{"operationId":"op","to":"B","text":"hi","workspaceId":"other"}""")]
    [DataRow("""{"operationId":"op","to":"B","text":"hi","hopCount":0}""")]
    [DataRow("""{"operationId":"op","to":"A","to":"B","text":"hi"}""")]
    [DataRow("""{"to":"B","text":"hi"}""")]
    [DataRow("""{"operationId":"op","to":null,"text":"hi"}""")]
    [DataRow("null")]
    [DataRow("not-json")]
    public void RejectsForgedOrMalformedCommandsBeforeDispatch(string input)
    {
        var endpoint = new RecordingEndpoint();
        var adapter = new HubCommandAdapter(endpoint);
        var error = Assert.ThrowsExactly<HubException>(() => adapter.Invoke("hub_send_message", input));
        Assert.AreEqual(HubError.InvalidRequest, error.Code);
        Assert.AreEqual(0, endpoint.SendCount);
    }

    [TestMethod]
    public void SerializesEndpointResultsAndHandlesInboxDefaults()
    {
        var endpoint = new RecordingEndpoint();
        var adapter = new HubCommandAdapter(endpoint);
        var sent = adapter.Invoke("hub_send_message", """{"operationId":"op","to":"B","text":"你好 👋"}""");
        Assert.AreEqual("peer", sent.GetProperty("contentOrigin").GetString());
        Assert.AreEqual("A", sent.GetProperty("from").GetProperty("agentId").GetString());
        Assert.AreEqual("你好 👋", sent.GetProperty("text").GetString());
        adapter.Invoke("hub_read_inbox", "{}");
        Assert.AreEqual(50, endpoint.Limit);
        adapter.Invoke("hub_read_inbox", """{"limit":2}""");
        Assert.AreEqual(2, endpoint.Limit);
        adapter.Invoke("hub_ack", """{"messageId":"id"}""");
        Assert.AreEqual("id", endpoint.Acknowledged);
        Assert.AreEqual(0, adapter.Invoke("hub_list_peers", "{}").GetArrayLength());
        Assert.AreEqual("team", adapter.Invoke("hub_whoami", "{}").GetProperty("mode").GetString());
    }

    [TestMethod]
    public void DeniedOperationsPropagateWithoutFallbackOrDuplicateSend()
    {
        var endpoint = new RecordingEndpoint { Deny = true };
        var adapter = new HubCommandAdapter(endpoint);
        var error = Assert.ThrowsExactly<HubException>(() =>
            adapter.Invoke("hub_send_message", """{"operationId":"op","to":"B","text":"hi"}"""));
        Assert.AreEqual(HubError.Forbidden, error.Code);
        Assert.AreEqual(1, endpoint.SendCount);
    }

    [TestMethod]
    public void UnknownCommandAndExtraReadArgumentsAreRejected()
    {
        var adapter = new HubCommandAdapter(new RecordingEndpoint());
        foreach (var call in new[] { ("hub_list_peers", """{"workspace":"elsewhere"}"""),
            ("hub_read_inbox", """{"limit":"5"}"""), ("other", "{}"), ("hub_whoami", "[]") })
            Assert.ThrowsExactly<HubException>(() => adapter.Invoke(call.Item1, call.Item2));
    }

    [TestMethod]
    public void HandoffAndAskUseVersionedWireShapeAcrossAdapters()
    {
        const string json = """
            {"schema":"pudding.handoff/1","status":"needs_review","summary":"ready","artifacts":[],
             "verification":[{"command":"dotnet test","result":"pass","evidence":"passed"}],"blockers":[],
             "next":{"suggestedRole":"reviewer","note":"inspect"}}
            """;
        var handoff = JsonSerializer.Deserialize<HubHandoff>(json, HubWire.Json)!;
        Assert.AreEqual(HubHandoffStatus.NeedsReview, handoff.Status);
        Assert.AreEqual("passed", handoff.Verification.Single().Evidence);
        Assert.AreEqual("needs_review", JsonSerializer.SerializeToElement(handoff, HubWire.Json).GetProperty("status").GetString());
        var ask = new HubAsk("q", "t", new("w", "owner", "A"), "coordinator", "Which file?",
            ["x", "y"], HubAskMode.Suspend, "root", "cause");
        var roundTrip = JsonSerializer.Deserialize<HubAsk>(JsonSerializer.Serialize(ask, HubWire.Json), HubWire.Json)!;
        Assert.AreEqual(ask.Mode, roundTrip.Mode);
        CollectionAssert.AreEqual(ask.Options.ToArray(), roundTrip.Options.ToArray());
    }

    private sealed class RecordingEndpoint : IHubTurnEndpoint
    {
        private readonly HubPrincipal agent = new("w", "actor", "A");
        public bool Deny { get; init; }
        public int SendCount { get; private set; }
        public int Limit { get; private set; }
        public string? Acknowledged { get; private set; }
        public HubScope WhoAmI() => new(agent, "session", "turn", 1, HubMode.Team, "worker", "work",
            HubPermissions.Send, ["B"], DateTimeOffset.UnixEpoch, 1, 2);
        public IReadOnlyList<HubPeer> ListPeers() => [];
        public HubMessage Send(HubSendRequest request)
        {
            SendCount++;
            if (Deny) throw new HubException(HubError.Forbidden);
            return new("id", agent, agent with { AgentId = request.To }, request.Text, "turn",
                "root", "turn", 1, DateTimeOffset.UnixEpoch);
        }
        public IReadOnlyList<HubMessage> ReadInbox(int limit) { Limit = limit; return []; }
        public void Acknowledge(string messageId) => Acknowledged = messageId;
    }
}
