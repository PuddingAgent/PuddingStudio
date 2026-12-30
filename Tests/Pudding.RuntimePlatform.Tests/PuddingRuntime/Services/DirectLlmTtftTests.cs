using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingGateway.Llm;
using PuddingRuntime.Services;
using PuddingRuntimeTests.Services.TaskE2E;
using Resolver = PuddingRuntime.Services.LlmProfileResolver;

namespace PuddingRuntimeTests.Services;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingRuntime")]
public sealed class DirectLlmTtftTests
{
    private static readonly DirectLlmTransportOptions Enabled = new() { FallbackFastProfileId = "fast" };
    private static readonly LlmInvocationProfile Primary = new()
    {
        ProviderId = "p", ProfileId = "primary", ModelId = "slow"
    };

    private static PuddingFileLlmConfigService Registry() => new(new PuddingLlmProvidersConfig
    {
        Providers =
        [
            new() { ProviderId = "p", BaseUrl = "https://primary.test/v1", ApiKey = "fake-original",
                MaxRetries = 0, ResponseHeadersTimeoutSeconds = 1,
                Models = [new() { ModelId = "slow", Protocol = "openai" }] },
            new() { ProviderId = "q", BaseUrl = "https://alternate.test/v1", ApiKey = "fake-alternate",
                Models = [new() { ModelId = "quick", Protocol = "openai" }] }
        ],
        Profiles = new() { ["fast"] = new() { ProviderId = "q", ModelId = "quick" } }
    });

    private sealed class Handler : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Models { get; } = [];
        public bool TimeoutOnce { get; init; }
        public bool CredentialsMatched { get; private set; } = true;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Models.Add(json.RootElement.GetProperty("model").GetString()!);
            if (TimeoutOnce && Models.Count == 1) await Task.Delay(Timeout.Infinite, ct);
            var alternate = request.RequestUri!.Host == "alternate.test";
            CredentialsMatched &= request.Headers.Authorization?.Parameter == (alternate ? "fake-alternate" : "fake-original");
            if (json.RootElement.TryGetProperty("stream", out var stream) && stream.GetBoolean())
            {
                await Task.Delay(30, ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"This is the final response after recovery.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private static DirectLlmClient Client(Handler handler, ILlmConfigService configs, DirectLlmTransportOptions options)
        => new(handler, configs, NullLogger<DirectLlmClient>.Instance, new LlmGatewayFactory(), transportOptions: options);

    private static LlmInvocationService Facade(DirectLlmClient client, ILlmConfigService configs) =>
        new(client, NullLogger<LlmInvocationService>.Instance, new Resolver(NullLogger<Resolver>.Instance, configs));

    [TestMethod]
    public void SlidingP50_ExpiresAndIsolatesProviderAndModel()
    {
        using var handler = new Handler();
        var client = Client(handler, Registry(), Enabled);
        var now = DateTimeOffset.UnixEpoch;
        client.UtcNowOverride = () => now;
        Assert.AreEqual(15900d, client.ObserveTtft("p", "slow", 15900));
        now = now.AddSeconds(1);
        Assert.AreEqual(8000d, client.ObserveTtft("p", "slow", 100));
        Assert.IsNull(client.SelectFastProfile("subconscious", "p", "slow"));
        Assert.AreEqual(9000d, client.ObserveTtft("P", "slow", 9000));
        Assert.IsNull(client.SelectFastProfile("triage", "other", "slow"));
        Assert.IsNull(client.SelectFastProfile("triage", "p", "other"));
        Assert.AreEqual("quick", client.SelectFastProfile("triage", "p", "slow")?.ModelId);
        Assert.AreEqual("quick", client.SelectFastProfile(AgentLlmRoleIds.Reviewer, null, "slow")?.ModelId);
        now = now.AddSeconds(299);
        Assert.IsNull(client.SelectFastProfile("triage", "p", "slow"));
        now = now.AddSeconds(1);
        Assert.AreEqual(42d, client.ObserveTtft("p", "slow", 42));
    }

    [TestMethod]
    public void NoFallbackForPrimaryOrUnknownRoleOrMissingProfile()
    {
        using var handler = new Handler();
        foreach (var options in new[] { new DirectLlmTransportOptions(), Enabled with { FallbackFastProfileId = "unknown" }, Enabled })
        {
            var client = Client(handler, Registry(), options);
            client.ObserveTtft("p", "slow", 15000);
            Assert.IsNull(client.SelectFastProfile(AgentLlmRoleIds.Conscious, "p", "slow"));
            Assert.IsNull(client.SelectFastProfile("unlisted", "p", "slow"));
            if (options != Enabled) Assert.IsNull(client.SelectFastProfile("subconscious", "p", "slow"));
        }
        Assert.IsEmpty(handler.Models);
    }

    [TestMethod]
    public async Task StreamSample_RoutesOnlyStatelessAuxiliary_AndReplacesWholeProfile()
    {
        using var handler = new Handler();
        var configs = Registry();
        var client = Client(handler, configs, Enabled with { FastFallbackTtftThresholdMs = 1 });
        var facade = Facade(client, configs);
        var request = new LlmInvocationRequest
        {
            WorkspaceId = "ws", SessionId = "s", AgentInstanceId = "a", AgentTemplateId = "review",
            Profile = Primary, ConfigOverride = configs.Resolve("p", "slow"),
            Messages = [new(ChatRole.System, "instruction"), new(ChatRole.User, "question")]
        };
        await foreach (var _ in facade.InvokeStreamAsync(request)) { }
        var auxiliary = request with { Profile = Primary with { Role = AgentLlmRoleIds.Subconscious } };
        var result = await facade.InvokeAsync(auxiliary);
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("quick", result.ModelId);
        Assert.AreEqual("q", result.ProviderId);
        Assert.AreEqual("slow", (await facade.InvokeAsync(request)).ModelId);
        Assert.AreEqual("slow", (await facade.InvokeAsync(auxiliary with
        {
            Messages = [.. request.Messages, new(ChatRole.Assistant, "prior"), new(ChatRole.User, "followup")]
        })).ModelId);
        CollectionAssert.AreEqual(new[] { "slow", "quick", "slow", "slow" }, handler.Models);
        Assert.IsTrue(handler.CredentialsMatched);
    }

    [TestMethod]
    public async Task RealHeaderWatchdog_ResumesSameCommandOnce()
    {
        using var handler = new Handler { TimeoutOnce = true };
        var configs = Registry();
        var client = Client(handler, configs, Enabled);
        using var harness = new TaskE2EHarness(llmInvocationService: Facade(client, configs));
        await harness.InitializeAsync();
        var request = harness.CreateDispatchRequest("s", null) with
        {
            LlmProfile = Primary, LlmConfig = configs.Resolve("p", "slow"),
            ExecutionIdentity = new RuntimeExecutionIdentity
            {
                Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = "s",
                CommandId = "cmd", RunId = "run", TraceId = null,
                Recovery = new CommandRecovery("cmd", "run", TimeSpan.Zero)
            }
        };
        await foreach (var frame in harness.ExecutionService.ExecuteStreamAsync(request))
            Assert.AreNotEqual("error", frame.Event, frame.Data);
        Assert.IsTrue(request.ExecutionIdentity.Recovery.Claimed);
        CollectionAssert.AreEqual(new[] { "slow", "slow" }, handler.Models);
    }
}
