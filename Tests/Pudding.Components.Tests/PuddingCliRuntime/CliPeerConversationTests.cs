using System.Text.Json;
using PuddingCliRuntime;

namespace PuddingCliRuntimeTests;

[TestClass]
[TestCategory("Component.PuddingCliRuntime")]
[TestCategory("Domain.Foundation")]
public sealed class CliPeerConversationTests
{
    private sealed class Mailbox : ICliPeerMailbox
    {
        public readonly List<(string, string)> Messages = [];
        public Task<CliPeerContext> ReadAsync(CancellationToken ct) =>
            Task.FromResult(new CliPeerContext([new("b", "同事", "dsh")], []));
        public Task SendAsync(string id, string text, CancellationToken ct)
        {
            Messages.Add((id, text));
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task OnlyACompleteActionForThisTurnAndContactIsDelivered()
    {
        var mailbox = new Mailbox();
        var chat = new CliPeerConversation(await mailbox.ReadAsync(default), "accepted");
        var key = ExternalToolRuntimeBridge.Key("studio-dm/accepted");
        StringAssert.Contains(chat.Prepare("列出联系人"), key);
        string Action(string to, string ticket) => JsonSerializer.Serialize(new { studioDm = ticket, to, text = "你好🍮" });
        foreach (var plain in new[] { "普通回复", Action("b", "previous"), "引用：" + Action("b", key) })
            Assert.AreEqual(plain, await chat.DeliverAsync(plain, mailbox, default));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => chat.DeliverAsync(Action("outside", key), mailbox, default));
        Assert.IsEmpty(mailbox.Messages);
        await chat.DeliverAsync("```json\r\n" + Action("b", key) + "\r\n```", mailbox, default);
        Assert.AreEqual(("b", "你好🍮"), mailbox.Messages.Single());
    }
}
