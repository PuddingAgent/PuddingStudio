using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Platform;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class DirectMemoryLlmClientTests
{
    [TestMethod]
    public async Task ClassifyAsync_WhenMemoryLlmConfigMissing_ShouldThrowConfigurationError()
    {
        var client = new DirectMemoryLlmClient(
            new TestHttpClientFactory(),
            NullLogger<DirectMemoryLlmClient>.Instance);

        InvalidOperationException? ex = null;
        try
        {
            await client.ClassifyAsync("remember this");
        }
        catch (InvalidOperationException caught)
        {
            ex = caught;
        }

        Assert.IsNotNull(ex);
        StringAssert.Contains(ex.Message, "Memory LLM config is missing or incomplete");
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"choices\":null}")]
    [DataRow("{\"choices\":[]}")]
    [DataRow("{\"choices\":{}}")]
    [DataRow("{\"choices\":[null]}")]
    [DataRow("{\"choices\":[{\"message\":null}]}")]
    public async Task ChatAsync_InvalidChoice_ReportsMissingMessageWithAndWithoutTools(string json)
    {
        var client = CreateClient(json);
        foreach (var tools in new object[]?[] { [new object()], null })
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => client.ChatAsync("system", "user", tools));
            StringAssert.Contains(error.Message, "choices[0].message");
        }
    }

    [TestMethod]
    public async Task ChatAsync_ValidMessage_PreservesTextFallbackAndToolResponse()
    {
        const string raw = """{"choices":[{"message":{"content":null,"reasoning_content":"fallback","tool_calls":[]}}]}""";
        var client = CreateClient(raw);
        Assert.AreEqual("fallback", await client.ChatAsync("system", "user"));
        Assert.AreEqual(raw, await client.ChatAsync("system", "user", [new object()]));
    }

    private static DirectMemoryLlmClient CreateClient(string json) => new(
        new TestHttpClientFactory(json),
        NullLogger<DirectMemoryLlmClient>.Instance,
        new LlmConfig { Endpoint = "https://memory.invalid", ModelId = "test", ApiKey = "test" });

    private sealed class TestHttpClientFactory(string json = "{}") : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ResponseHandler(json));
    }

    private sealed class ResponseHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
