using PuddingCode.Platform;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public class ChannelToolInvocationTests
{
    [TestMethod]
    [DataRow("slack", "shell", false)]
    [DataRow("feishu", "plugin_load", false)]
    [DataRow("web-chat", "terminal_start", false)]
    [DataRow("dingtalk", "file_write", false)]
    [DataRow("dingtalk", "mpcal_record_feedback", true)]
    [DataRow("slack", "mpcal_record_feedback", false)]
    [DataRow("slack", "slack_lookup_member", true)]
    public void SenderAuthorizationIsCheckedAtInvocation(string channel, string tool, bool allowed)
    {
        var origin = new MessageOrigin { FromKind = "user", FromId = "sender", MessageType = "chat",
            ChannelType = channel, IsUnboundChannelSender = true };
        Assert.AreEqual(!allowed, AgentExecutionService.DenyGuestToolCall(origin, tool, out var denial));
        if (!allowed) Assert.IsFalse(denial.Success);
        Assert.IsFalse(AgentExecutionService.DenyGuestToolCall(origin with { IsUnboundChannelSender = false }, tool, out _));
    }

    [TestMethod]
    public void GuestToolDenial_WebChat_IncludesAgentAndActionableFixPath()
    {
        const string agentId = "default.global_general-assistant.8b304bc207b54c84b91fdc5cfab7d2ff";
        var origin = new MessageOrigin
        {
            FromKind = "user",
            FromId = "web-user",
            MessageType = "web.chat",
            ChannelType = "web-chat",
            IsUnboundChannelSender = true,
        };

        Assert.IsTrue(AgentExecutionService.DenyGuestToolCall(origin, "search_tools", out var denial, agentId));
        Assert.IsFalse(denial.Success);
        Assert.AreEqual(1, denial.ExitCode);
        StringAssert.Contains(denial.Error, agentId);
        StringAssert.Contains(denial.Error, "search_tools");
        StringAssert.Contains(denial.Error, "受限");
        StringAssert.Contains(denial.Error, "工作区 → 渠道管理 → 渠道信任 → Chat 页面");
        StringAssert.Contains(denial.Error, "信任已登录且可写此工作区的用户");
        Assert.IsFalse(denial.Error.Contains("此操作需要已绑定的用户身份。", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("dingtalk", "dingtalk.chat", "钉钉群聊", "仅信任已绑定的成员")]
    [DataRow("dingtalk-group", "chat", "钉钉群聊", "仅信任已绑定的成员")]
    [DataRow("feishu", "feishu.chat", "飞书", "私聊")]
    [DataRow("slack", "slack.chat", "Slack", "仅信任已绑定的成员")]
    [DataRow("webhook", "webhook.chat", "webhook", "工作区 → 渠道管理 → 渠道信任")]
    public void GuestToolDenial_ExternalChannels_ProvideChannelSpecificFixPath(
        string channelType,
        string messageType,
        string expectedChannelHint,
        string expectedExtraHint)
    {
        const string agentId = "default.assistant.1234";
        var origin = new MessageOrigin
        {
            FromKind = "user",
            FromId = "ext-user",
            MessageType = messageType,
            ChannelType = channelType,
            IsUnboundChannelSender = true,
        };

        Assert.IsTrue(AgentExecutionService.DenyGuestToolCall(origin, "shell", out var denial, agentId));
        Assert.IsFalse(denial.Success);
        StringAssert.Contains(denial.Error, agentId);
        StringAssert.Contains(denial.Error, "受限");
        StringAssert.Contains(denial.Error, expectedChannelHint);
        StringAssert.Contains(denial.Error, expectedExtraHint);
        StringAssert.Contains(denial.Error, "工作区 → 渠道管理 → 渠道信任");
    }

    [TestMethod]
    public void GuestToolDenial_WithoutAgentId_FallsBackToCurrentAgentLabel()
    {
        var origin = new MessageOrigin
        {
            FromKind = "user",
            FromId = "web-user",
            MessageType = "web.chat",
            ChannelType = "web-chat",
            IsUnboundChannelSender = true,
        };

        Assert.IsTrue(AgentExecutionService.DenyGuestToolCall(origin, "search_tools", out var denial));
        StringAssert.Contains(denial.Error, "当前 Agent");
        StringAssert.Contains(denial.Error, "Chat 页面");
    }
}
