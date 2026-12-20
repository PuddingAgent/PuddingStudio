using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class MessageToolsTests
{
    [TestMethod]
    public async Task SendMessageTool_Sends_Direct_Agent_Message_Through_Fabric()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "agent:agent-b",
            ["content"] = "你好",
            ["priority"] = "5",
            ["room_id"] = "room-default",
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(1, fabric.Sent.Count);
        var envelope = fabric.Sent[0];
        Assert.AreEqual(MessageEndpointKinds.Agent, envelope.From.Kind);
        Assert.AreEqual("agent-a", envelope.From.Id);
        Assert.AreEqual("default", envelope.From.WorkspaceId);
        Assert.AreEqual("session-1", envelope.ConversationId);
        Assert.AreEqual("room-default", envelope.RoomId);
        Assert.AreEqual(MessageAudiences.Direct, envelope.Audience);
        Assert.AreEqual(MessageVisibilities.Public, envelope.Visibility);
        Assert.AreEqual("你好", envelope.Content);
        Assert.AreEqual(5, envelope.Priority);
        Assert.AreEqual("inform", envelope.Metadata["intent"]);
        Assert.AreEqual("false", envelope.Metadata["requires_response"]);
        Assert.AreEqual(MessageEndpointKinds.Agent, envelope.To[0].Kind);
        Assert.AreEqual("agent-b", envelope.To[0].Id);
        StringAssert.Contains(result.Output, "m-recorded");
    }

    [TestMethod]
    public async Task SendMessageTool_Resolves_Parent_Alias_Using_ExecutionIdentity()
    {
        // 子代理回信：to=agent:parent 由系统解析成父代理地址，模型永远不需要知道具体 id。
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-parent-alias",
            ArgumentsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["to"] = "agent:parent",
                ["content"] = "blocked: need your decision",
            }),
            Context = new ToolExecutionContext
            {
                AgentInstanceId = "sub-session-1",
                WorkspaceId = "default",
                SessionId = "sub-session-1",
                ExecutionIdentity = new RuntimeExecutionIdentity
                {
                    Kind = RuntimeExecutionKind.SubAgent,
                    ConversationId = "parent-session",
                    RunId = "run-child",
                    TraceId = null,
                    ParentRunId = "run-parent",
                    ParentAgentId = "parent-agent-7",
                },
            },
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(1, fabric.Sent.Count);
        Assert.AreEqual(MessageEndpointKinds.Agent, fabric.Sent[0].To[0].Kind);
        Assert.AreEqual("parent-agent-7", fabric.Sent[0].To[0].Id);
    }

    [TestMethod]
    public async Task SendMessageTool_Rejects_Parent_Alias_Without_Parent_Address()
    {
        // 父地址未知时如实失败，不回退到“发给任意 agent”或“发给父会话”：
        // 投错主体的消息没人能发现，报错至少能被上层看到。
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-parent-alias-missing",
            ArgumentsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["to"] = "agent:parent",
                ["content"] = "hello",
            }),
            Context = new ToolExecutionContext
            {
                AgentInstanceId = "agent-a",
                WorkspaceId = "default",
                SessionId = "session-1",
            },
        });

        Assert.IsFalse(result.Success);
        Assert.IsEmpty(fabric.Sent);
        StringAssert.Contains(result.Error, "父代理地址");
    }

    [TestMethod]
    public async Task SendMessageTool_Stops_Parent_Replies_After_The_Per_Run_Quota()
    {
        // 父代理真正付出的是它自己的上下文窗口，而这个代价不出现在子代理的账单上，
        // 所以超额必须在发出前拦住，不能靠子代理自觉。
        var fabric = new RecordingMessageSystem();
        var ledger = new PuddingCode.SubAgents.SubAgentParentReportLedger();
        ledger.GetOrCreate("run-child", DateTimeOffset.UtcNow, maxMessages: 2, minInterval: TimeSpan.Zero);
        var tool = new SendMessageTool(CreateScopeFactory(fabric), ledger);

        var first = await ExecuteParentReplyAsync(tool, "run-child", "step 1 done");
        var second = await ExecuteParentReplyAsync(tool, "run-child", "step 2 done");
        var third = await ExecuteParentReplyAsync(tool, "run-child", "step 3 done");

        Assert.IsTrue(first.Success, first.Error);
        Assert.IsTrue(second.Success, second.Error);
        Assert.IsFalse(third.Success);
        StringAssert.Contains(third.Error, "quota exhausted");
        Assert.AreEqual(2, fabric.Sent.Count);
        Assert.AreEqual("parent-agent-7", fabric.Sent[0].To[0].Id);
    }

    [TestMethod]
    public async Task SendMessageTool_Rejects_Parent_Reply_Inside_The_Minimum_Interval()
    {
        var fabric = new RecordingMessageSystem();
        var ledger = new PuddingCode.SubAgents.SubAgentParentReportLedger();
        ledger.GetOrCreate("run-child", DateTimeOffset.UtcNow, maxMessages: 5, minInterval: TimeSpan.FromSeconds(20));
        var tool = new SendMessageTool(CreateScopeFactory(fabric), ledger);

        var first = await ExecuteParentReplyAsync(tool, "run-child", "a");
        var second = await ExecuteParentReplyAsync(tool, "run-child", "b");

        Assert.IsTrue(first.Success, first.Error);
        Assert.IsFalse(second.Success);
        StringAssert.Contains(second.Error, "minimum is 20s");
        Assert.AreEqual(1, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task SendMessageTool_Keeps_Parent_Reply_Quota_Per_Run()
    {
        // 额度按 run 记账：换个 run 就该拿到自己的额度，否则两个子代理互相挤占，
        // 后启动的那个会在没发过任何消息的情况下被判超额。
        var fabric = new RecordingMessageSystem();
        var ledger = new PuddingCode.SubAgents.SubAgentParentReportLedger();
        ledger.GetOrCreate("run-a", DateTimeOffset.UtcNow, maxMessages: 1, minInterval: TimeSpan.Zero);
        ledger.GetOrCreate("run-b", DateTimeOffset.UtcNow, maxMessages: 1, minInterval: TimeSpan.Zero);
        var tool = new SendMessageTool(CreateScopeFactory(fabric), ledger);

        var fromA = await ExecuteParentReplyAsync(tool, "run-a", "a");
        var fromB = await ExecuteParentReplyAsync(tool, "run-b", "b");

        Assert.IsTrue(fromA.Success, fromA.Error);
        Assert.IsTrue(fromB.Success, fromB.Error);
        Assert.AreEqual(2, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task SendMessageTool_Rejects_Parent_Reply_Without_RunId()
    {
        // 缺 RunId 会让所有子代理共用一份额度，等于把按 run 记账静默换成全局记账。
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await ExecuteParentReplyAsync(tool, string.Empty, "hello");

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "RunId");
        Assert.IsEmpty(fabric.Sent);
    }

    [TestMethod]
    public async Task SendMessageTool_Enforces_Default_Reply_Interval_Without_Injected_Ledger()
    {
        // 生产里 DI 不给账本（`new SendMessageTool(scopeFactory)`），所以护栏必须靠工具
        // 自建的那份默认账本 + 默认参数（8 条 / 20 秒）生效。
        // 已有用例要么显式注入账本、要么显式给参数，这条专测默认路径。
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var first = await ExecuteParentReplyAsync(tool, "run-default", "a");
        var second = await ExecuteParentReplyAsync(tool, "run-default", "b");

        Assert.IsTrue(first.Success, first.Error);
        Assert.IsFalse(second.Success, "the default interval must refuse an immediate second reply");
        StringAssert.Contains(second.Error, "minimum is 20s");
        Assert.AreEqual(1, fabric.Sent.Count);
    }

    private static Task<ToolExecutionResult> ExecuteParentReplyAsync(
        SendMessageTool tool,
        string runId,
        string content) =>
        tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-parent-reply",
            ArgumentsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["to"] = "agent:parent",
                ["content"] = content,
            }),
            Context = new ToolExecutionContext
            {
                AgentInstanceId = "sub-session-1",
                WorkspaceId = "default",
                SessionId = "sub-session-1",
                ExecutionIdentity = new RuntimeExecutionIdentity
                {
                    Kind = RuntimeExecutionKind.SubAgent,
                    ConversationId = "parent-session",
                    RunId = runId,
                    TraceId = null,
                    ParentRunId = "run-parent",
                    ParentAgentId = "parent-agent-7",
                },
            },
        });

    [TestMethod]
    public async Task SendMessageTool_Ask_RequestsOneExecutableResponse()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "agent:agent-b",
            ["content"] = "review this",
            ["intent"] = "request_review",
        });

        Assert.IsTrue(result.Success, result.Error);
        var metadata = fabric.Sent.Single().Metadata;
        Assert.AreEqual("request_review", metadata["intent"]);
        Assert.AreEqual("true", metadata["requires_response"]);
    }

    [TestMethod]
    public async Task SendMessageTool_RejectsUnknownIntent()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "agent:agent-b",
            ["content"] = "loop forever",
            ["intent"] = "ping_pong",
        });

        Assert.IsFalse(result.Success);
        Assert.IsEmpty(fabric.Sent);
        StringAssert.Contains(result.Error, "intent must be one of");
    }

    [TestMethod]
    public async Task SendMessageTool_Allows_PrivateVisibilityOverride()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "agent:agent-b",
            ["content"] = "private diagnostic",
            ["visibility"] = MessageVisibilities.Private,
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(MessageVisibilities.Private, fabric.Sent[0].Visibility);
    }

    [TestMethod]
    public async Task SendMessageTool_Routes_User_Target_To_Feishu_When_GatewayRouteExists()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader()));

        var result = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "user:owner",
                ["content"] = "飞书回信",
            },
            withIdentity: true);

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(1, fabric.Sent.Count);
        var envelope = fabric.Sent[0];
        Assert.AreEqual(MessageEndpointKinds.Connector, envelope.To[0].Kind);
        Assert.AreEqual("feishu-main", envelope.To[0].Id);
        Assert.AreEqual(MessageContentTypes.Text, envelope.ContentType);
        Assert.AreEqual("飞书回信", envelope.Content);
        Assert.AreEqual("om_1", envelope.ReplyToMessageId);
        Assert.AreEqual("session-1", envelope.ConversationId);
        Assert.AreEqual("oc_conv_1", envelope.Metadata[MessageGatewayMetadata.ExternalConversationId]);
        Assert.AreEqual("om_1", envelope.Metadata[MessageGatewayMetadata.ExternalMessageId]);
        Assert.AreEqual("true", envelope.Metadata[MessageGatewayMetadata.IsProjection]);
        StringAssert.Contains(result.Output, "feishu");
    }

    [TestMethod]
    public async Task SendMessageTool_Routes_Connector_Target_To_Feishu_When_GatewayRouteExists()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader()));

        var result = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "connector:feishu-main",
                ["content"] = "connector 回信",
            },
            withIdentity: true);

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(1, fabric.Sent.Count);
        Assert.AreEqual(MessageEndpointKinds.Connector, fabric.Sent[0].To[0].Kind);
        Assert.AreEqual("feishu-main", fabric.Sent[0].To[0].Id);
        StringAssert.Contains(result.Output, "connector:feishu-main");
    }

    [TestMethod]
    public async Task SendMessageTool_Rejects_Mismatched_Connector_Target()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader()));

        var result = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "connector:other-connector",
                ["content"] = "错误连接器",
            },
            withIdentity: true);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "受信任飞书连接器");
        Assert.AreEqual(0, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task SendMessageTool_Default_Uses_Only_Configured_Recipient_Without_Command_History()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, recipients: DefaultRecipients()));

        // 无 ExecutionIdentity / CommandId（如心跳/网页端）→ 主动投递到唯一配置收件人。
        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "user:owner",
            ["content"] = "hello",
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual(1, fabric.Sent.Count);
        Assert.AreEqual(MessageEndpointKinds.Connector, fabric.Sent[0].To[0].Kind);
        Assert.AreEqual("feishu:channel-a", fabric.Sent[0].To[0].Id);
    }

    [TestMethod]
    public async Task SendMessageTool_Proactive_Delivery_Uses_Fresh_MessageId_And_No_ReplyAnchor()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, recipients: DefaultRecipients()));

        // 无 ExecutionIdentity（心跳/网页端）→ 主动投递；连续两次调用必须各自成新消息。
        var first = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "user:owner",
            ["content"] = "hello",
        });
        var second = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "user:owner",
            ["content"] = "hello again",
        });

        Assert.IsTrue(first.Success, first.Error);
        Assert.IsTrue(second.Success, second.Error);
        Assert.AreEqual(2, fabric.Sent.Count);

        // 主动投递：每次生成新 MessageId（不得被 MessageFabric 按 MessageId 去重跳过）。
        var firstEnvelope = fabric.Sent[0];
        var secondEnvelope = fabric.Sent[1];
        Assert.AreNotEqual(firstEnvelope.MessageId, secondEnvelope.MessageId);
        Assert.AreEqual(firstEnvelope.MessageId, firstEnvelope.Metadata[MessageGatewayMetadata.IdempotencyKey]);
        Assert.AreEqual(secondEnvelope.MessageId, secondEnvelope.Metadata[MessageGatewayMetadata.IdempotencyKey]);

        // 主动投递：非回复（无回复锚点），且移除入站消息 id 元数据，
        // 避免 ConnectorDeliveryDispatcher 复制为 message_id 后走 ReplyTextAsync 回复旧消息。
        Assert.IsNull(firstEnvelope.ReplyToMessageId);
        Assert.IsNull(secondEnvelope.ReplyToMessageId);
        Assert.IsFalse(firstEnvelope.Metadata.ContainsKey(MessageGatewayMetadata.ExternalMessageId));

        // 返回 JSON：isReply=false，externalMessageId 不得再返回入站 id。
        using var firstJson = JsonDocument.Parse(first.Output);
        var firstRoot = firstJson.RootElement;
        Assert.IsFalse(firstRoot.GetProperty("isReply").GetBoolean());
        Assert.IsTrue(
            !firstRoot.TryGetProperty("externalMessageId", out var externalMessageId)
            || externalMessageId.ValueKind == JsonValueKind.Null);
    }

    [TestMethod]
    public async Task SendMessageTool_Reply_Path_Keeps_Idempotent_MessageId_And_ReplyAnchor()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader()));

        var first = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "user:owner",
                ["content"] = "回信一",
            },
            withIdentity: true);
        var second = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "user:owner",
                ["content"] = "回信二",
            },
            withIdentity: true);

        Assert.IsTrue(first.Success, first.Error);
        Assert.IsTrue(second.Success, second.Error);
        Assert.AreEqual(2, fabric.Sent.Count);

        // 回信：同一 commandId → StableId 幂等（MessageId 相同，防止重复回信）。
        Assert.AreEqual(fabric.Sent[0].MessageId, fabric.Sent[1].MessageId);
        // 回信：入站 id 作为回复锚点，元数据保留 ExternalMessageId。
        Assert.AreEqual("om_1", fabric.Sent[0].ReplyToMessageId);
        Assert.AreEqual("om_1", fabric.Sent[1].ReplyToMessageId);
        Assert.AreEqual("om_1", fabric.Sent[0].Metadata[MessageGatewayMetadata.ExternalMessageId]);

        // 返回 JSON：isReply=true，externalMessageId 返回回复锚点。
        using var firstJson = JsonDocument.Parse(first.Output);
        var firstRoot = firstJson.RootElement;
        Assert.IsTrue(firstRoot.GetProperty("isReply").GetBoolean());
        Assert.AreEqual("om_1", firstRoot.GetProperty("externalMessageId").GetString());
    }

    [TestMethod]
    public async Task SendMessageTool_Returns_Error_When_No_Configured_Recipients()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, recipients: new RecordingRecipientDirectory([])));

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "user:owner",
            ["content"] = "hello",
        });

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "白名单收件人");
        Assert.AreEqual(0, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task SendMessageTool_Rejects_Broadcast_Target()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader()));

        var result = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "@all",
                ["content"] = "broadcast",
            },
            withIdentity: true);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "广播目标暂不支持");
        Assert.AreEqual(0, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task SendMessageTool_Returns_Error_When_Route_Reader_Not_Configured()
    {
        var fabric = new RecordingMessageSystem();
        // 作用域中没有 IGatewayCommandRouteReader（例如 Runtime 单测容器）。
        var tool = new SendMessageTool(CreateScopeFactory(fabric));

        var result = await ExecuteAsync(
            tool,
            new Dictionary<string, string>
            {
                ["to"] = "user:owner",
                ["content"] = "hello",
            },
            withIdentity: true);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "收件人目录未配置");
        Assert.AreEqual(0, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task ListAgentsTool_ReturnsRosterFromProvider()
    {
        var provider = new RecordingAgentRosterProvider([
            new AgentRosterItem(
                "agent-b",
                "Audit Agent",
                "agent:agent-b",
                "idle",
                true,
                ["review"],
                null,
                "负责审计交付物"),
        ]);
        var tool = new ListAgentsTool(provider);

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["room_id"] = "room-default",
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("default", provider.LastWorkspaceId);
        Assert.AreEqual("room-default", provider.LastRoomId);
        Assert.IsTrue(provider.LastIncludeBusy);
        Assert.IsFalse(provider.LastIncludeFrozen);
        StringAssert.Contains(result.Output, "agent:agent-b");
        StringAssert.Contains(result.Output, "Audit Agent");
        using var doc = JsonDocument.Parse(result.Output);
        Assert.AreEqual(
            "负责审计交付物",
            doc.RootElement.GetProperty("agents")[0].GetProperty("description").GetString());
    }

    [TestMethod]
    public async Task ReceiveMessagesTool_Queries_Current_Agent_Inbox()
    {
        var inbox = new RecordingMessageInbox([
            new MessageInboxItem
            {
                DeliveryId = "d1",
                MessageId = "m1",
                WorkspaceId = "default",
                RoomId = "room-default",
                From = new MessageAddress { Kind = MessageEndpointKinds.User, Id = "owner" },
                Target = new MessageAddress { Kind = MessageEndpointKinds.Agent, Id = "agent-a" },
                Content = "hello agent",
                Status = MessageDeliveryStatuses.Queued,
                Priority = 1,
                CreatedAt = 100,
            },
        ]);
        var tool = new ReceiveMessagesTool(inbox);

        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["room_id"] = "room-default",
            ["limit"] = "5",
        });

        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(inbox.LastQuery);
        Assert.AreEqual(MessageEndpointKinds.Agent, inbox.LastQuery.Endpoint.Kind);
        Assert.AreEqual("agent-a", inbox.LastQuery.Endpoint.Id);
        Assert.AreEqual("default", inbox.LastQuery.WorkspaceId);
        Assert.AreEqual("room-default", inbox.LastQuery.RoomId);
        Assert.AreEqual(5, inbox.LastQuery.Limit);
        Assert.IsFalse(inbox.LastQuery.IncludeDelivered);
        StringAssert.Contains(result.Output, "hello agent");
    }

    [TestMethod]
    public async Task ReceiveMessagesTool_Acks_Returned_Deliveries_When_Requested()
    {
        var inbox = new RecordingMessageInbox([
            new MessageInboxItem
            {
                DeliveryId = "d1",
                MessageId = "m1",
                WorkspaceId = "default",
                From = new MessageAddress { Kind = MessageEndpointKinds.User, Id = "owner" },
                Target = new MessageAddress { Kind = MessageEndpointKinds.Agent, Id = "agent-a" },
                Content = "ack me",
                Status = MessageDeliveryStatuses.Queued,
                Priority = 1,
                CreatedAt = 100,
            },
        ]);
        var tool = new ReceiveMessagesTool(inbox);

        var result = await ExecuteAsync(tool, new Dictionary<string, object?>
        {
            ["ack"] = true,
        });

        Assert.IsTrue(result.Success, result.Error);
        CollectionAssert.AreEqual(new[] { "d1" }, inbox.Acked.ToArray());
    }

    [TestMethod]
    public async Task Explicit_Recipient_Overrides_Current_Inbound_Route()
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader(), DefaultRecipients()));
        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "user:ou_recipient", ["content"] = "指定用户",
        }, withIdentity: true);
        Assert.IsTrue(result.Success, result.Error);
        var sent = fabric.Sent.Single();
        Assert.AreEqual("ou_recipient", sent.Metadata[MessageGatewayMetadata.ReceiveId]);
        Assert.AreEqual("open_id", sent.Metadata[MessageGatewayMetadata.ReceiveIdType]);
        Assert.AreEqual("feishu:channel-a", sent.To.Single().Id);
        Assert.IsFalse(sent.Metadata.ContainsKey(MessageGatewayMetadata.ExternalMessageId));
        Assert.IsFalse(sent.Metadata.ContainsKey(MessageGatewayMetadata.ExternalConversationId));
        Assert.IsNull(sent.ReplyToMessageId);
    }

    [TestMethod]
    [DataRow("user:ou_unlisted")]
    [DataRow("user:")]
    [DataRow("unknown:ou_recipient")]
    [DataRow("user:ou_recipient,agent:agent-b")]
    [DataRow("user:ou_recipient,user:ou_other")]
    public async Task Invalid_Or_Unlisted_Target_Never_Falls_Back_To_Inbound_User(string to)
    {
        var fabric = new RecordingMessageSystem();
        var tool = new SendMessageTool(CreateScopeFactory(fabric, FeishuRouteReader(), DefaultRecipients()));
        var result = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = to, ["content"] = "hello",
        }, withIdentity: true);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, fabric.Sent.Count);
    }

    [TestMethod]
    public async Task Multiple_Recipients_Require_Selection_And_Channel_Disambiguation()
    {
        var fabric = new RecordingMessageSystem();
        var recipients = new RecordingRecipientDirectory([
            new("channel-a", "A", "ou_first"), new("channel-a", "A", "ou_second"),
            new("channel-b", "B", "ou_second"),
        ]);
        var tool = new SendMessageTool(CreateScopeFactory(fabric, recipients: recipients));
        foreach (var address in new[] { "user:owner", "user:ou_second" })
        {
            var ambiguous = await ExecuteAsync(tool, new Dictionary<string, string>
            {
                ["to"] = address, ["content"] = "hello",
            });
            Assert.IsFalse(ambiguous.Success);
            StringAssert.Contains(ambiguous.Error, "多个");
        }
        Assert.AreEqual(0, fabric.Sent.Count);
        var selected = await ExecuteAsync(tool, new Dictionary<string, string>
        {
            ["to"] = "user:ou_second", ["content"] = "hello", ["channel_id"] = "channel-b",
        });
        Assert.IsTrue(selected.Success, selected.Error);
        Assert.AreEqual("feishu:channel-b", fabric.Sent.Single().To.Single().Id);
        Assert.AreEqual("ou_second", fabric.Sent.Single().Metadata[MessageGatewayMetadata.ReceiveId]);
    }

    [TestMethod]
    public async Task List_Recipients_And_Delegated_Send_Use_Configuration_Agent()
    {
        var fabric = new RecordingMessageSystem();
        var recipients = DefaultRecipients();
        var factory = CreateScopeFactory(fabric, recipients: recipients);
        var context = new ToolExecutionContext
        {
            AgentInstanceId = "sub-session", ConfigurationAgentInstanceId = "agent-a",
            WorkspaceId = "default", SessionId = "sub-session",
        };
        var listed = await new ListFeishuRecipientsTool(factory).ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "list-1", ArgumentsJson = "{}", Context = context,
        });
        Assert.IsTrue(listed.Success, listed.Error);
        using var json = JsonDocument.Parse(listed.Output);
        Assert.AreEqual("user:ou_recipient", json.RootElement.GetProperty("defaultRecipient").GetProperty("address").GetString());
        Assert.AreEqual("agent-a", recipients.LastAgentId);
        var sent = await new SendMessageTool(factory).ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "send-1", ArgumentsJson = "{\"to\":\"user:owner\",\"content\":\"hello\"}", Context = context,
        });
        Assert.IsTrue(sent.Success, sent.Error);
        Assert.AreEqual("agent-a", recipients.LastAgentId);
        Assert.AreEqual("default", recipients.LastWorkspaceId);
        Assert.AreEqual("agent-a", fabric.Sent.Single().From.Id);
    }

    private static RecordingRecipientDirectory DefaultRecipients() =>
        new([new("channel-a", "Configured channel", "ou_recipient")]);

    private sealed class RecordingRecipientDirectory(IReadOnlyList<FeishuRecipient> recipients)
        : IFeishuRecipientDirectory
    {
        public string? LastAgentId { get; private set; }
        public string? LastWorkspaceId { get; private set; }
        public Task<IReadOnlyList<FeishuRecipient>> ListAsync(string workspaceId, string agentInstanceId, CancellationToken ct = default)
        {
            LastAgentId = agentInstanceId;
            LastWorkspaceId = workspaceId;
            return Task.FromResult(recipients);
        }
    }

    private sealed class RecordingMessageSystem : IMessageSystem
    {
        public List<MessageEnvelope> Sent { get; } = [];

        public Task<MessageSendResult> SendAsync(MessageEnvelope envelope, CancellationToken ct = default)
        {
            Sent.Add(envelope);
            return Task.FromResult(new MessageSendResult
            {
                MessageId = "m-recorded",
                RoomId = envelope.RoomId,
                DeliveryIds = ["d-recorded"],
            });
        }
    }

    private static IServiceScopeFactory CreateScopeFactory(
        IMessageSystem messageSystem,
        IGatewayCommandRouteReader? routeReader = null,
        IFeishuRecipientDirectory? recipients = null)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(messageSystem);
        if (routeReader is not null)
            services.AddSingleton(routeReader);
        if (recipients is not null)
            services.AddSingleton(recipients);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static Task<ToolExecutionResult> ExecuteAsync(
        IPuddingTool tool,
        IReadOnlyDictionary<string, string> parameters,
        bool withIdentity = false) =>
        ExecuteAsync(tool, parameters.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value), withIdentity);

    private static Task<ToolExecutionResult> ExecuteAsync(
        IPuddingTool tool,
        IReadOnlyDictionary<string, object?> parameters,
        bool withIdentity = false) =>
        tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-1",
            ArgumentsJson = JsonSerializer.Serialize(parameters),
            Context = new ToolExecutionContext
            {
                AgentInstanceId = "agent-a",
                WorkspaceId = "default",
                SessionId = "session-1",
                ExecutionIdentity = withIdentity
                    ? new RuntimeExecutionIdentity
                    {
                        Kind = RuntimeExecutionKind.ConversationTurn,
                        ConversationId = "session-1",
                        TurnId = "turn-1",
                        CommandId = "cmd-1",
                        RunId = "run-1",
                        ToolCallId = "call-1",
                        TraceId = null,
                    }
                    : null,
            },
        });

    private static IGatewayCommandRouteReader FeishuRouteReader()
        => new RecordingGatewayRouteReader(new GatewayCommandRoute
        {
            CommandId = "cmd-1",
            WorkspaceId = "default",
            ConversationId = "session-1",
            AgentInstanceId = "agent-a",
            TurnId = "turn-1",
            IsGatewayIngress = true,
            ChannelType = "feishu",
            ConnectorId = "feishu-main",
            ExternalConversationId = "oc_conv_1",
            ExternalMessageId = "om_1",
            Metadata = new Dictionary<string, string>
            {
                [MessageGatewayMetadata.IsGatewayIngress] = "true",
                [MessageGatewayMetadata.ChannelType] = "feishu",
                [MessageGatewayMetadata.ConnectorId] = "feishu-main",
                [MessageGatewayMetadata.ExternalConversationId] = "oc_conv_1",
                [MessageGatewayMetadata.ExternalMessageId] = "om_1",
            },
        });

    private sealed class RecordingMessageInbox(IReadOnlyList<MessageInboxItem> items) : IMessageInbox
    {
        public MessageInboxQuery? LastQuery { get; private set; }
        public List<string> Acked { get; } = [];

        public Task<IReadOnlyList<MessageInboxItem>> ListAsync(MessageInboxQuery query, CancellationToken ct = default)
        {
            LastQuery = query;
            return Task.FromResult(items);
        }

        public Task<IReadOnlyList<MessageDeliveryTarget>> ListPendingTargetsAsync(
            string targetKind,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MessageDeliveryTarget>>([]);

        public Task AckAsync(string deliveryId, CancellationToken ct = default)
        {
            Acked.Add(deliveryId);
            return Task.CompletedTask;
        }

        public Task<MessageInboxItem?> ClaimNextAsync(MessageClaimRequest request, CancellationToken ct = default) =>
            Task.FromResult<MessageInboxItem?>(null);

        public Task<IReadOnlyList<MessageInboxItem>> ClaimBatchAsync(
            MessageClaimRequest request,
            int maxBatch,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MessageInboxItem>>([]);

        public Task<bool> RenewLeaseAsync(
            string deliveryId,
            string executionId,
            TimeSpan leaseDuration,
            CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task AckAsync(string deliveryId, string executionId, CancellationToken ct = default) =>
            AckAsync(deliveryId, ct);

        public Task RetryAsync(string deliveryId, string executionId, string error, DateTimeOffset availableAt, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DeferAsync(string deliveryId, string executionId, string error, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DeadLetterAsync(string deliveryId, string executionId, string error, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class RecordingGatewayRouteReader(
        GatewayCommandRoute? route) : IGatewayCommandRouteReader
    {
        public string? LastCommandId { get; private set; }
        public string? LastAgentInstanceId { get; private set; }
        public string? LastWorkspaceId { get; private set; }

        public Task<GatewayCommandRoute?> GetAsync(
            string commandId,
            CancellationToken ct = default)
        {
            LastCommandId = commandId;
            return Task.FromResult(route);
        }

    }

    private sealed class RecordingAgentRosterProvider(IReadOnlyList<AgentRosterItem> items) : IAgentRosterProvider
    {
        public string? LastWorkspaceId { get; private set; }
        public string? LastRoomId { get; private set; }
        public bool LastIncludeBusy { get; private set; }
        public bool LastIncludeFrozen { get; private set; }

        public Task<IReadOnlyList<AgentRosterItem>> ListAgentsAsync(
            string workspaceId,
            string roomId,
            bool includeBusy,
            bool includeFrozen,
            CancellationToken ct)
        {
            LastWorkspaceId = workspaceId;
            LastRoomId = roomId;
            LastIncludeBusy = includeBusy;
            LastIncludeFrozen = includeFrozen;
            return Task.FromResult(items);
        }
    }
}
