using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntimeTests.Services.AgentLoop;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ModelCostFeedbackTests
{
    private static readonly RuntimeDispatchRequest Request = new()
        { SessionId = "s", WorkspaceId = "w", AgentTemplateId = "a", MessageText = "hello" };

    private static async Task<ModelCostFeedback> Open(int? limit)
    {
        var ctx = new AgentLoopContext { SessionId = "s", WorkspaceId = "w", AgentTemplateId = "a", AgentInstanceId = "i",
            UserMessage = "hello", MaxRounds = 3, EffectiveInputLimit = limit };
        await new ModelCostFeedbackHook(NullLogger<ModelCostFeedbackHook>.Instance).OnLoopStartAsync(ctx);
        return ctx.CostFeedback!;
    }

    [TestMethod]
    public async Task CheckpointRestoresWorkingStateWithoutChangingTheCanonicalHistory()
    {
        var f = await Open(934976);
        var original = new ChatMessage(ChatRole.User, "继续");
        List<ChatMessage> history = [new(ChatRole.System, "rules"),
            new(ChatRole.User, "<compacted-summary>decision</compacted-summary>"), original];
        var result = f.Prepare(history, [], null, null, Request);
        StringAssert.Contains(result[^1].Content, "压缩恢复");
        StringAssert.Contains(result[^1].Content, "下一步");
        Assert.AreEqual("继续", original.Content);
        f.CompleteRound(TimeSpan.FromSeconds(1), new() { TotalTokens = 20 }, () => 1);
        history.Add(new(ChatRole.User, "新消息"));
        var next = f.Prepare(history, [], null, null, Request);
        Assert.IsFalse(next[^1].Content!.Contains("压缩恢复"));
        StringAssert.Contains(next[^1].Content, "模型1s");
    }

    [TestMethod]
    public async Task PrefixAndCanonicalMessagesStayStableAcrossParallelToolResultsAndRetry()
    {
        var f = await Open(1000);
        var snapshot = new ContextUsageSnapshot { UsedTokens = 280 };
        List<ChatMessage> messages = [new(ChatRole.System, "static"), new(ChatRole.User, "hello")];
        var first = f.Prepare(messages, [], null, snapshot, Request);
        Assert.AreSame(messages[0], first[0]);
        StringAssert.StartsWith(first[1].Content, "hello\n[ctx 28%][约280/1kt 本轮累计");
        StringAssert.Contains(first[1].Content, "冷启 预置目标15kt");
        f.CompleteRound(TimeSpan.FromSeconds(3.2), new() { TotalTokens = 1800 }, () => throw new AssertFailedException());
        var a = new ChatMessage(ChatRole.Tool, "abcd", ToolCallId: "a");
        var b = new ChatMessage(ChatRole.Tool, "image", ToolCallId: "b", ContentParts: [new LlmImagePart("img")]);
        messages.Add(new(ChatRole.Assistant, "", ToolCalls: [new("a","read","{}"), new("b","view","{}")]));
        messages.AddRange([a, b]);
        f.RecordTool(a, TimeSpan.FromMilliseconds(320), null);
        f.RecordTool(b, TimeSpan.FromSeconds(1.4), new() { PromptTokens = 100, CompletionTokens = 42 });
        var second = f.Prepare(messages, [], null, snapshot, Request);
        Assert.AreEqual(first[1], second[1]);
        StringAssert.Contains(second[3].Content, $"[320ms +{ContextUsageSnapshotStore.CountTokens("abcd")}t]");
        StringAssert.Contains(second[4].Content, "[1.4s +0t child 142t] [llm 3.2s 1.8kt] [ctx ");
        StringAssert.Contains(second[4].Content, "模型3.2s");
        Assert.IsFalse(second[4].Content!.Contains("冷启"));
        Assert.AreSame(b.ContentParts![0], second[4].ContentParts![0]);
        StringAssert.Contains(((LlmTextPart)second[4].ContentParts![1]).Text, "child 142t");
        Assert.AreEqual(second[4].Content, f.Prepare(messages, [], null, snapshot, Request)[4].Content);
        Assert.AreEqual("hello", messages[1].Content);
        Assert.AreEqual("abcd", a.Content);
        Assert.HasCount(1, b.ContentParts);
    }

    [TestMethod]
    public async Task MissingCapacityAndUsageAreEstimatedAndFullWindowFailsOpen()
    {
        var f = await Open(int.MaxValue);
        var s = new ContextUsageSnapshot { UsedTokens = 1800 };
        List<ChatMessage> messages = [new(ChatRole.User, "hello")];
        var first = f.Prepare(messages, [], null, s, Request);
        StringAssert.StartsWith(first[0].Content, "hello\n[ctx 1.8kt][约1.8kt 本轮累计");
        f.CompleteRound(TimeSpan.FromMilliseconds(53), new() { PromptTokens = 40 }, () => 12);
        messages.Add(new(ChatRole.User, "next"));
        StringAssert.Contains(f.Prepare(messages, [], null, s, Request)[1].Content, "[llm 53ms ~52t]");
        Assert.AreSame(messages, (await Open(1800)).Prepare(messages, [], null, s, Request));
        var other = await Open(null);
        Assert.IsFalse(other.Prepare(messages, [], null, null, Request)[1].Content!.Contains("llm"));
    }
}
