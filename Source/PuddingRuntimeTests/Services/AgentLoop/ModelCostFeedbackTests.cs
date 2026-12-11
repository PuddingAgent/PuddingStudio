using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingRuntime.Services.AgentLoop;

namespace PuddingRuntimeTests.Services.AgentLoop;

[TestClass]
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
    public async Task PrefixAndCanonicalMessagesStayStableAcrossParallelToolResultsAndRetry()
    {
        var f = await Open(1000);
        var snapshot = new ContextUsageSnapshot { UsedTokens = 280 };
        List<ChatMessage> messages = [new(ChatRole.System, "static"), new(ChatRole.User, "hello")];
        var first = f.Prepare(messages, [], null, snapshot, Request);
        Assert.AreSame(messages[0], first[0]);
        Assert.AreEqual("hello\n[ctx 28%]", first[1].Content);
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
        Assert.AreEqual("hello\n[ctx 1.8kt]", first[0].Content);
        f.CompleteRound(TimeSpan.FromMilliseconds(53), new() { PromptTokens = 40 }, () => 12);
        messages.Add(new(ChatRole.User, "next"));
        StringAssert.Contains(f.Prepare(messages, [], null, s, Request)[1].Content, "[llm 53ms ~52t]");
        Assert.AreSame(messages, (await Open(1800)).Prepare(messages, [], null, s, Request));
        var other = await Open(null);
        Assert.IsFalse(other.Prepare(messages, [], null, null, Request)[1].Content!.Contains("llm"));
    }
}
