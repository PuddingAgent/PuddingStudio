using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingHost.Hosting;

namespace PuddingHost.Tests.Hosting;

public sealed class PuddingControllerAddressRewriteHandlerTests
{
    [Fact]
    public async Task DesktopChild_RewritesConfiguredControllerAddressToBoundLoopback()
    {
        var accessor = new PuddingServerAddressAccessor();
        accessor.SetBoundAddresses(["http://127.0.0.1:43127"]);
        var recorder = new RecordingHandler();
        using var client = CreateClient(PuddingHostMode.DesktopChild, accessor, recorder);

        using var response = await client.GetAsync("/api/session/workspace/default?limit=20");

        Assert.Equal(
            new Uri("http://127.0.0.1:43127/api/session/workspace/default?limit=20"),
            recorder.RequestUri);
    }

    [Fact]
    public async Task DesktopChild_DelegatesOnlyCurrentCaller_WithoutSharingCredentialsBetweenRequests()
    {
        var accessor = new PuddingServerAddressAccessor();
        accessor.SetBoundAddresses(["http://127.0.0.1:43127"]);
        var recorder = new RecordingHandler();
        var caller = new Mock<IHttpContextAccessor>();
        using var client = CreateClient(PuddingHostMode.DesktopChild, accessor, recorder, caller.Object);

        caller.SetupGet(x => x.HttpContext).Returns(SignedInContext());
        await client.GetAsync("/api/session/workspace/default");
        Assert.Equal("Bearer verified-user-token", recorder.Authorization);

        caller.SetupGet(x => x.HttpContext).Returns((HttpContext?)null);
        await client.GetAsync("/api/session/workspace/default");
        Assert.Null(recorder.Authorization);
    }

    [Theory]
    [InlineData("http://127.0.0.1:43128/api/session")]
    [InlineData("http://controller.example:43127/api/session")]
    [InlineData("https://127.0.0.1:43127/api/session")]
    public async Task Console_NeverDelegatesToAnotherOrigin(string uri)
    {
        var accessor = new PuddingServerAddressAccessor();
        accessor.SetBoundAddresses(["http://127.0.0.1:43127"]);
        var recorder = new RecordingHandler();
        var caller = new Mock<IHttpContextAccessor>();
        caller.SetupGet(x => x.HttpContext).Returns(SignedInContext());
        using var client = CreateClient(PuddingHostMode.Console, accessor, recorder, caller.Object);

        await client.GetAsync(uri);

        Assert.Null(recorder.Authorization);
    }

    [Fact]
    public async Task Console_KeepsConfiguredControllerAddress()
    {
        var accessor = new PuddingServerAddressAccessor();
        accessor.SetBoundAddresses(["http://127.0.0.1:43127"]);
        var recorder = new RecordingHandler();
        using var client = CreateClient(PuddingHostMode.Console, accessor, recorder);

        using var response = await client.GetAsync("/api/session");

        Assert.Equal(new Uri("http://localhost:5000/api/session"), recorder.RequestUri);
    }

    [Fact]
    public async Task DesktopChild_BeforeAddressCapture_FailsWithActionableMessage()
    {
        var recorder = new RecordingHandler();
        using var client = CreateClient(
            PuddingHostMode.DesktopChild,
            new PuddingServerAddressAccessor(),
            recorder);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetAsync("/api/session"));

        Assert.Contains("after the Host has started", exception.Message, StringComparison.Ordinal);
        Assert.Null(recorder.RequestUri);
    }

    private static HttpContext SignedInContext()
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;
        var principal = new ClaimsPrincipal(new ClaimsIdentity(scheme));
        var ticket = new AuthenticationTicket(principal, scheme);
        ticket.Properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = "verified-user-token" }]);
        var authentication = new Mock<IAuthenticationService>();
        authentication.Setup(x => x.AuthenticateAsync(It.IsAny<HttpContext>(), scheme))
            .ReturnsAsync(AuthenticateResult.Success(ticket));
        return new DefaultHttpContext
        {
            User = principal,
            RequestServices = new ServiceCollection().AddSingleton(authentication.Object).BuildServiceProvider(),
        };
    }

    private static HttpClient CreateClient(
        PuddingHostMode mode,
        IPuddingServerAddressAccessor accessor,
        HttpMessageHandler innerHandler,
        IHttpContextAccessor? caller = null)
    {
        var options = new PuddingHostOptions
        {
            Mode = mode,
            DataRoot = "C:\\pudding-test-data",
        };
        var handler = new PuddingControllerAddressRewriteHandler(
            options,
            accessor,
            caller ?? Mock.Of<IHttpContextAccessor>(),
            NullLogger<PuddingControllerAddressRewriteHandler>.Instance)
        {
            InnerHandler = innerHandler,
        };

        return new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost:5000"),
        };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
