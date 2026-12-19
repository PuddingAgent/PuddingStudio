using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
public sealed class AgentContextCompactionSummaryGeneratorTests
{
    [TestMethod]
    public async Task GenerateSummaryAsync_DispatchesCompactionPromptToCurrentAgent()
    {
        var dispatcher = new RecordingDispatcher([
            ServerSentEventFrame.Json(SseEventTypes.Done, new
            {
                reply = "<compact_summary>\n## 用户目标\n继续修复上下文压缩。\n</compact_summary>"
            })
        ]);
        var services = new ServiceCollection()
            .AddSingleton<IRuntimeAgentDispatcher>(dispatcher)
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
        Assert.IsNotNull(dispatcher.LastRequest);
        Assert.AreEqual("session-1", dispatcher.LastRequest.SessionId);
        Assert.AreEqual("workspace-1", dispatcher.LastRequest.WorkspaceId);
        Assert.AreEqual("global:assistant-1", dispatcher.LastRequest.AgentTemplateId);
        Assert.AreEqual("agent-1", dispatcher.LastRequest.AgentInstanceId);
        Assert.AreEqual(1, dispatcher.LastRequest.MaxRounds);
        Assert.IsTrue(dispatcher.LastRequest.SuppressContextAutoCompaction);
        StringAssert.Contains(dispatcher.LastRequest.MessageText, "请修复压缩摘要");
        StringAssert.Contains(dispatcher.LastRequest.MessageText, "ContextCompactionService.cs");
    }

    [TestMethod]
    public async Task GenerateSummaryAsync_ThrowsTimeout_WhenAgentDoesNotFinish()
    {
        var dispatcher = new RecordingDispatcher(delayUntilCancelled: true);
        var services = new ServiceCollection()
            .AddSingleton<IRuntimeAgentDispatcher>(dispatcher)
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
    public async Task GenerateSummaryAsync_Throws_WhenAgentStreamReturnsError()
    {
        var dispatcher = new RecordingDispatcher([
            ServerSentEventFrame.Json(SseEventTypes.Error, new
            {
                message = "Agent LLM config is null."
            })
        ]);
        var services = new ServiceCollection()
            .AddSingleton<IRuntimeAgentDispatcher>(dispatcher)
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
        var dispatcher = new RecordingDispatcher([
            ServerSentEventFrame.Json(SseEventTypes.Done, new
            {
                reply = "<compact_summary>ok</compact_summary>"
            })
        ]);
        var services = new ServiceCollection()
            .AddSingleton<IRuntimeAgentDispatcher>(dispatcher)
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

        Assert.IsNotNull(dispatcher.LastRequest);
        Assert.IsNotNull(dispatcher.LastRequest!.LlmProfile,
            "缺少 LlmConfig 时必须从 Agent 运行时档案解出 profile，否则下游 RequireInvocationProfile 抛错");
        Assert.AreEqual("stub-provider", dispatcher.LastRequest.LlmProfile!.ProviderId);
        Assert.AreEqual("stub-model", dispatcher.LastRequest.LlmProfile!.ModelId);
        Assert.IsNotNull(dispatcher.LastRequest.LlmConfig,
            "下游在 LlmConfig 为空时会抛『Agent LLM config is null』，所以它也必须回退到档案");
    }

    [TestMethod]
    public async Task GenerateSummaryAsync_ResolvesScopedProfileResolverFromScopedProvider()
    {
        var dispatcher = new RecordingDispatcher([
            ServerSentEventFrame.Json(SseEventTypes.Done, new
            {
                reply = "<compact_summary>ok</compact_summary>"
            })
        ]);
        // 生产 DI：IAgentRuntimeProfileResolver 是 scoped，而生成器注册为 singleton（只拿到根 provider）。
        // 修复前在根 provider 上 GetService<IAgentRuntimeProfileResolver>() 会抛
        // InvalidOperationException「Cannot resolve scoped service ... from root provider」。
        var services = new ServiceCollection()
            .AddSingleton<IRuntimeAgentDispatcher>(dispatcher)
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
        Assert.IsNotNull(dispatcher.LastRequest?.LlmProfile);
        Assert.AreEqual("stub-provider", dispatcher.LastRequest!.LlmProfile!.ProviderId);
        Assert.AreEqual("scoped-model", dispatcher.LastRequest.LlmProfile!.ModelId);
    }

    private sealed class RecordingDispatcher : IRuntimeAgentDispatcher
    {
        private readonly IReadOnlyList<ServerSentEventFrame> _frames;
        private readonly bool _delayUntilCancelled;

        public RecordingDispatcher(
            IReadOnlyList<ServerSentEventFrame>? frames = null,
            bool delayUntilCancelled = false)
        {
            _frames = frames ?? [];
            _delayUntilCancelled = delayUntilCancelled;
        }

        public RuntimeDispatchRequest? LastRequest { get; private set; }

        public Task<RuntimeDispatchResult> DispatchAsync(RuntimeDispatchRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ServerSentEventFrame> DispatchStreamAsync(
            RuntimeDispatchRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            LastRequest = request;
            if (_delayUntilCancelled)
            {
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
                yield break;
            }

            foreach (var frame in _frames)
                yield return frame;
        }
    }
}
