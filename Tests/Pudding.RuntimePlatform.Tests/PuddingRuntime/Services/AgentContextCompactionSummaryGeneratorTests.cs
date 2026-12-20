using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Models;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class AgentContextCompactionSummaryGeneratorTests
{
    [TestMethod]
    public async Task GenerateSummaryAsync_UsesOnlyFrozenChunkWithoutReenteringAgent()
    {
        var invoker = new RecordingInvocation(reply: "<compact_summary>\n## 用户目标\n继续修复上下文压缩。\n</compact_summary>");
        var services = new ServiceCollection()
            .AddSingleton<ILlmInvocationService>(invoker)
            .AddSingleton<IAgentRuntimeProfileResolver>(new StubAgentRuntimeProfileResolver())
            .BuildServiceProvider();
        var generator = new AgentContextCompactionSummaryGenerator(
            services,
            new ContextCompactionOptions { SummaryGenerator = "agent", AgentSummaryTimeoutSeconds = 5 },
            NullLogger<AgentContextCompactionSummaryGenerator>.Instance,
            new StubLlmResolver());

        var summary = await generator.GenerateSummaryAsync(new ContextCompactionSummaryRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-1",
            AgentId: "agent-1",
            AgentTemplateId: "global:assistant-1",
            Messages:
            [
                new ContextCompactionMessage("m1", 1, "user", "请修复压缩摘要"),
                new ContextCompactionMessage("m2", 2, "agent", "我正在处理 ContextCompactionService.cs")
            ],
            Reason: "user command /compact"));

        Assert.AreEqual("<compact_summary>\n## 用户目标\n继续修复上下文压缩。\n</compact_summary>", summary);
        Assert.IsNotNull(invoker.LastRequest);
        Assert.AreEqual("session-1", invoker.LastRequest.SessionId);
        Assert.AreEqual("workspace-1", invoker.LastRequest.WorkspaceId);
        Assert.AreEqual("global:assistant-1", invoker.LastRequest.AgentTemplateId);
        Assert.AreEqual("agent-1", invoker.LastRequest.AgentInstanceId);
        Assert.AreEqual(LlmCallPurposes.Compaction, invoker.LastRequest.Purpose);
        Assert.AreEqual(0, invoker.LastRequest.Tools.Count);
        Assert.AreEqual(2, invoker.LastRequest.Messages.Count);
        Assert.AreEqual(ChatRole.System, invoker.LastRequest.Messages[0].Role);
        Assert.AreEqual(ChatRole.User, invoker.LastRequest.Messages[1].Role);
        StringAssert.Contains(invoker.LastRequest.Messages[1].Content, "请修复压缩摘要");
        StringAssert.Contains(invoker.LastRequest.Messages[1].Content, "ContextCompactionService.cs");
    }

    [TestMethod]
    public async Task GenerateSummaryAsync_ThrowsTimeout_WhenAgentDoesNotFinish()
    {
        var invoker = new RecordingInvocation(delayUntilCancelled: true);
        var services = new ServiceCollection()
            .AddSingleton<ILlmInvocationService>(invoker)
            .AddSingleton<IAgentRuntimeProfileResolver>(new StubAgentRuntimeProfileResolver())
            .BuildServiceProvider();
        var generator = new AgentContextCompactionSummaryGenerator(
            services,
            new ContextCompactionOptions { SummaryGenerator = "agent", AgentSummaryTimeoutSeconds = 1 },
            NullLogger<AgentContextCompactionSummaryGenerator>.Instance,
            new StubLlmResolver());

        await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            generator.GenerateSummaryAsync(new ContextCompactionSummaryRequest(
                WorkspaceId: "workspace-1",
                SessionId: "session-timeout",
                AgentId: "agent-1",
                AgentTemplateId: "agent-template-1",
                Messages:
                [
                    new ContextCompactionMessage("m1", 1, "user", "slow summary")
                ],
                Reason: "manual compact")));
    }

    [TestMethod]
    public async Task GenerateSummaryAsync_Throws_WhenModelReturnsError()
    {
        var invoker = new RecordingInvocation(error: "Agent LLM config is null.");
        var services = new ServiceCollection()
            .AddSingleton<ILlmInvocationService>(invoker)
            .AddSingleton<IAgentRuntimeProfileResolver>(new StubAgentRuntimeProfileResolver())
            .BuildServiceProvider();
        var generator = new AgentContextCompactionSummaryGenerator(
            services,
            new ContextCompactionOptions { SummaryGenerator = "agent", AgentSummaryTimeoutSeconds = 5 },
            NullLogger<AgentContextCompactionSummaryGenerator>.Instance,
            new StubLlmResolver());

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            generator.GenerateSummaryAsync(new ContextCompactionSummaryRequest(
                WorkspaceId: "workspace-1",
                SessionId: "session-error",
                AgentId: "agent-1",
                AgentTemplateId: "agent-template-1",
                Messages:
                [
                    new ContextCompactionMessage("m1", 1, "user", "summarize")
                ],
                Reason: "manual compact")));

        StringAssert.Contains(ex.Message, "Agent LLM config is null");
    }

    [TestMethod]
    public async Task GenerateSummaryAsync_ResolvesProfileAndConfigFromAgentWhenCallerPassesNeither()
    {
        var invoker = new RecordingInvocation(reply: "<compact_summary>ok</compact_summary>");
        var services = new ServiceCollection()
            .AddSingleton<ILlmInvocationService>(invoker)
            .AddSingleton<IAgentRuntimeProfileResolver>(new StubAgentRuntimeProfileResolver("stub-provider", "stub-model"))
            .BuildServiceProvider();

        var generator = new AgentContextCompactionSummaryGenerator(
            services,
            new ContextCompactionOptions { SummaryGenerator = "agent", AgentSummaryTimeoutSeconds = 5 },
            NullLogger<AgentContextCompactionSummaryGenerator>.Instance,
            new StubLlmResolver());

        // 真实调用方（SessionCompactTool / ContextWindowManager）都不传 LlmConfig，只带 AgentId。
        await generator.GenerateSummaryAsync(new ContextCompactionSummaryRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-1",
            AgentId: "agent-1",
            Messages: [new ContextCompactionMessage("m1", 1, "user", "请压缩")],
            Reason: "user command /compact"));

        Assert.IsNotNull(invoker.LastRequest);
        Assert.IsNotNull(invoker.LastRequest!.Profile,
            "缺少 LlmConfig 时必须从 Agent 运行时档案解出 profile，否则下游 RequireInvocationProfile 抛错");
        Assert.AreEqual("stub-provider", invoker.LastRequest.Profile!.ProviderId);
        Assert.AreEqual("stub-model", invoker.LastRequest.Profile!.ModelId);
        Assert.IsNotNull(invoker.LastRequest.ConfigOverride,
            "下游在 LlmConfig 为空时会抛『Agent LLM config is null』，所以它也必须回退到档案");
    }

    [TestMethod]
    public async Task GenerateSummaryAsync_ResolvesScopedProfileResolverFromScopedProvider()
    {
        var invoker = new RecordingInvocation(reply: "<compact_summary>ok</compact_summary>");
        // 生产 DI：IAgentRuntimeProfileResolver 是 scoped，而生成器注册为 singleton（只拿到根 provider）。
        // 修复前在根 provider 上 GetService<IAgentRuntimeProfileResolver>() 会抛
        // InvalidOperationException「Cannot resolve scoped service ... from root provider」。
        var services = new ServiceCollection()
            .AddSingleton<ILlmInvocationService>(invoker)
            .AddScoped<IAgentRuntimeProfileResolver>(_ => new StubAgentRuntimeProfileResolver("scoped-provider", "scoped-model"))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var generator = new AgentContextCompactionSummaryGenerator(
            services,
            new ContextCompactionOptions { SummaryGenerator = "agent", AgentSummaryTimeoutSeconds = 5 },
            NullLogger<AgentContextCompactionSummaryGenerator>.Instance,
            new StubLlmResolver());

        var summary = await generator.GenerateSummaryAsync(new ContextCompactionSummaryRequest(
            WorkspaceId: "workspace-1",
            SessionId: "session-scoped",
            AgentId: "agent-1",
            Messages: [new ContextCompactionMessage("m1", 1, "user", "请压缩")],
            Reason: "user command /compact"));

        Assert.AreEqual("<compact_summary>ok</compact_summary>", summary);
        Assert.IsNotNull(invoker.LastRequest?.Profile);
        Assert.AreEqual("stub-provider", invoker.LastRequest!.Profile!.ProviderId);
        Assert.AreEqual("scoped-model", invoker.LastRequest.Profile!.ModelId);
    }

    [TestMethod]
    public async Task TruncatedReplyIsNotCommittedAsACompleteSummary()
    {
        var invoker = new RecordingInvocation(reply: "partial", finishReason: "length");
        using var services = new ServiceCollection().AddSingleton<ILlmInvocationService>(invoker).BuildServiceProvider();
        var generator = new AgentContextCompactionSummaryGenerator(services, new ContextCompactionOptions(),
            NullLogger<AgentContextCompactionSummaryGenerator>.Instance, new StubLlmResolver());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => generator.GenerateSummaryAsync(
            new ContextCompactionSummaryRequest("w", "s", "a", [new("1", 1, "user", "source")], "manual",
                LlmConfig: new LlmConfig { ModelId = "explicit" })));
        Assert.AreEqual("explicit", invoker.LastRequest!.Profile.ModelId);
    }

    private sealed class RecordingInvocation(string? reply = null, string? error = null,
        bool delayUntilCancelled = false, string? finishReason = "stop") : ILlmInvocationService
    {
        public LlmInvocationRequest? LastRequest { get; private set; }

        public async Task<LlmInvocationResult> InvokeAsync(LlmInvocationRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            if (delayUntilCancelled) await Task.Delay(Timeout.Infinite, ct);
            return new LlmInvocationResult { Success = error is null, ReplyText = reply, Error = error, FinishReason = finishReason };
        }

        public IAsyncEnumerable<StreamDelta> InvokeStreamAsync(LlmInvocationRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
