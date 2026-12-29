using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingAgent.Connectors;
using PuddingCode.Platform;
using PuddingHost.Controllers;
using Xunit;

namespace PuddingHost.Tests.Hosting;

public sealed class WebhookConnectorOutboundTests
{
    [Theory]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://127.0.0.1:8200/v1")]
    [InlineData("http://localhost:18080/__fake_llm/v1")]
    [InlineData("https://198.18.1.44/")]
    [InlineData("http://169.254.169.254")]
    [InlineData("https://example.org:8199")]
    public async Task UnsafeTargetsRejectedBeforeSendingOrSaving(string url)
    {
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        var connector = new WebhookConnector(new ConfigurationBuilder().Build(), factory.Object,
            NullLogger<WebhookConnector>.Instance);
        await connector.SendAsync(new ConnectorMessage { Target = url, Content = "{}" });
        factory.VerifyNoOtherCalls();

        var controller = new HomeAssistantAdminController(null!, null!, NullLogger<HomeAssistantAdminController>.Instance);
        var result = await controller.Upsert("agent", "ha", new(url, null, null), default);
        Assert.Equal(400, Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(result.Result).StatusCode);
    }
}
