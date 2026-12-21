using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Diagnostics;

namespace PuddingWebApiTests;

/// <summary>
/// Regression for 2026-12-19 22:38 (errorId a5bfbaa1c971): the browser refresh aborted
/// the HTTP /compact request and the RequestAborted token cancelled the in-flight
/// summary generation (compaction.preparation_failed). Compact must use the host
/// application stopping token instead of the request token.
/// </summary>
[TestClass]
[TestCategory("Component.PuddingWebApi")]
public sealed class SessionEventsControllerCompactTokenTests
{
    [TestMethod]
    public async Task Compact_UsesHostApplicationStoppingToken_InsteadOfRequestAbortedToken()
    {
        var lifetime = new FakeHostApplicationLifetime();
        var handler = new CapturingCompactionHandler();

        var controller = new SessionEventsController(
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            handler, lifetime, NullLogger<SessionEventsController>.Instance, null!);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, "compact-token-test")], "test")),
            },
        };

        // 模拟浏览器刷新/SSE 重连：HTTP 请求的 CancellationToken 已取消。
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();

        var action = await controller.Compact(
            "session-compact-token",
            new CompactSessionRequest("default", "agent-1", null, "manual compact", "cid-token-test"),
            aborted.Token);

        Assert.IsInstanceOfType<OkObjectResult>(action.Result);
        Assert.IsTrue(handler.Called, "handler 未被调用");
        Assert.AreEqual(
            lifetime.ApplicationStopping,
            handler.LastToken,
            "Compact 必须传宿主停机 token，而不是 HTTP 请求的 RequestAborted token");
        Assert.IsFalse(handler.LastToken.IsCancellationRequested);
    }

    private sealed class CapturingCompactionHandler : IRequestCompactionHandler
    {
        public bool Called { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public Task<CompactionResult> HandleAsync(RequestCompactionCommand command, CancellationToken ct)
        {
            Called = true;
            LastToken = ct;
            return Task.FromResult(new CompactionResult(command.CompactionId, null!, command.ConversationId, null));
        }
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }
}
