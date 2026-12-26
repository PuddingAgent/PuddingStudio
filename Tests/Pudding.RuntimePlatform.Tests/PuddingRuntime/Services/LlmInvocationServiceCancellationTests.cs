using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Models;
using PuddingCode.Core;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class LlmInvocationServiceCancellationTests
{
    [TestMethod]
    public async Task InvokeAsync_PreservesRecoverableVisionErrorAndFriendlyMessage()
    {
        var error = new VisionPipelineException(VisionErrorCodes.RequestLimitExceeded, "internal diagnostic",
            userMessage: "图片超限，仍可继续发送文字消息。");
        var service = new LlmInvocationService(new ThrowingRuntimeLlmClient(error), NullLogger<LlmInvocationService>.Instance);
        var result = await service.InvokeAsync(CreateRequest());
        Assert.IsFalse(result.Success);
        Assert.IsTrue(result.IsVisionError);
        Assert.AreEqual(error.Code, result.ErrorCode);
        Assert.AreEqual(error.UserMessage, result.Error);
    }

    [TestMethod]
    [DataRow(429, "rate_limited")]
    [DataRow(402, "insufficient_balance")]
    [DataRow(500, null)]
    public async Task InvokeAsync_UsesTransportStatusForStageAdmission(int status, string? expected)
    {
        var error = new HttpRequestException("failure", null, (System.Net.HttpStatusCode)status);
        var service = new LlmInvocationService(new ThrowingRuntimeLlmClient(error), NullLogger<LlmInvocationService>.Instance);
        Assert.AreEqual(expected, (await service.InvokeAsync(CreateRequest())).ErrorCode);
    }

    [TestMethod]
    public async Task InvokeAsync_SeparatesProviderTimeoutFromCallerCancellation()
    {
        var service = new LlmInvocationService(new ThrowingRuntimeLlmClient(new TimeoutException()),
            NullLogger<LlmInvocationService>.Instance);
        Assert.AreEqual("provider_timeout", (await service.InvokeAsync(CreateRequest())).ErrorCode);
    }

    [TestMethod]
    public async Task InvokeAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = new LlmInvocationService(
            new ThrowingRuntimeLlmClient(new OperationCanceledException(cts.Token)),
            NullLogger<LlmInvocationService>.Instance);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => service.InvokeAsync(CreateRequest(), cts.Token));
    }

    [TestMethod]
    public async Task InvokeAsync_ConvertsProviderFailureToFailedResult()
    {
        var service = new LlmInvocationService(
            new ThrowingRuntimeLlmClient(new InvalidOperationException("provider unavailable")),
            NullLogger<LlmInvocationService>.Instance);

        var result = await service.InvokeAsync(CreateRequest());

        Assert.IsFalse(result.Success);
        Assert.AreEqual("provider unavailable", result.Error);
    }

    private static LlmInvocationRequest CreateRequest() => new()
    {
        WorkspaceId = "workspace",
        SessionId = "session",
        AgentInstanceId = "agent",
        AgentTemplateId = "template",
        Profile = new LlmInvocationProfile
        {
            ProviderId = "provider",
            ProfileId = "profile",
            ModelId = "model",
        },
        Messages = [new ChatMessage(ChatRole.User, "hello")],
    };

    private sealed class ThrowingRuntimeLlmClient(Exception error) : IRuntimeLlmClient
    {
        public Task<LlmResponse> ChatAsync(
            string workspaceId,
            string sessionId,
            string agentTemplateId,
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmConfig? llmConfig = null,
            CancellationToken ct = default)
            => Task.FromException<LlmResponse>(error);

        public async IAsyncEnumerable<StreamDelta> ChatStreamAsync(
            string workspaceId,
            string sessionId,
            string agentTemplateId,
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmConfig? llmConfig = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
