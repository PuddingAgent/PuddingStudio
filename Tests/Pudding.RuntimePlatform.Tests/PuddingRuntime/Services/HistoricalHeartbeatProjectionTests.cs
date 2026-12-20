using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public class HistoricalHeartbeatProjectionTests
{
    private static ChatMessage Beat(string id, string rule = "A", string limits = "safe") =>
        new(ChatRole.User, JsonSerializer.Serialize(new
        {
            schema = "pudding-message", message_type = "heartbeat", message_id = id, created_at = id,
            from = new { kind = "system" }, constraints = limits,
            context = new { text = "── 系统心跳 ──\n" + rule + new string('x', 500) },
            metadata = new { source = "heartbeat", agent_id = "bot", idle_duration_seconds = id }
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        { SourceMessageId = "canonical-" + id, SourceContentHash = "hash-" + id };

    private static ChatMessageRow Row(ChatMessage msg, string session = "s", string? meta = null) =>
        new() { SessionId = session, MessageId = msg.SourceMessageId!, Role = "user", Content = msg.Content!,
            MetadataJson = meta ?? """{"source":"heartbeat","message_fabric_from_kind":"system"}""" };

    [TestMethod]
    public void KeepsLatestPerRuleAndConstraintAndPreservesProvenance()
    {
        var original = Beat("1");
        List<ChatMessage> messages = [original, new(ChatRole.Assistant, "ok"), Beat("2"), Beat("3","B"),
            Beat("4"), Beat("5","A","new"), Beat("6","A","new")];
        var rows = messages.Where(m => m.Role == ChatRole.User).Select(m => Row(m)).ToList();
        var mapped = new Dictionary<ChatMessage, ChatMessage>();
        Assert.AreEqual(2, HistoricalHeartbeatProjection.Apply(messages, rows, "s", mapped.Add));
        Assert.AreSame(messages[0], mapped[original]);
        Assert.AreEqual(original.SourceContentHash, messages[0].SourceContentHash);
        Assert.AreEqual(original.Content, rows[0].Content);
        StringAssert.Contains(messages[0].Content!, "历史自动心跳");
        foreach (var i in new[] { 2, 3, 4, 6 }) StringAssert.Contains(messages[i].Content!, "── 系统心跳 ──");
        Assert.AreEqual("ok", messages[1].Content);
    }

    [TestMethod]
    public void NeverTrustsTextOrAttachmentsOrAmbiguousIdentities()
    {
        var a = Beat("a");
        var b = Beat("b");
        foreach (var row in new[] { Row(a, "other"), Row(a, meta: "{}"), Row(a, meta: "{"),
                     Row(a, meta: """{"source":"heartbeat","message_fabric_from_kind":"user"}"""),
                     Row(a with { Content = "edited" }) })
            Assert.AreEqual(0, HistoricalHeartbeatProjection.Apply([a, b], [row, Row(b)], "s"));
        Assert.AreEqual(0, HistoricalHeartbeatProjection.Apply([a, b], [Row(a), Row(a), Row(b)], "s"));
        Assert.AreEqual(0, HistoricalHeartbeatProjection.Apply([a with { VisualArtifactIds = ["file"] }, b],
            [Row(a), Row(b)], "s"));
    }
}
