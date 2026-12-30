using PuddingGateway.Llm;
using PlatformOptions = PuddingCode.Platform.Options.LlmOptions;

namespace PuddingCoreTests;

[TestClass]
[TestCategory("Component.PuddingGateway")]
public sealed class LlmGatewayFactoryTests
{
    [TestMethod]
    public void ProtocolsAndHttpClients_BelongToGateway_ContractsStayInCore()
    {
        var core = typeof(ILlmGateway).Assembly;
        Assert.AreEqual("PuddingCore", core.GetName().Name);
        Assert.AreSame(core, typeof(ILlmGatewayFactory).Assembly);
        Assert.AreSame(core, typeof(IDeepSeekFilesUploader).Assembly);
        var gateway = typeof(LlmGatewayFactory).Assembly;
        Assert.AreEqual("PuddingGateway", gateway.GetName().Name);
        foreach (var type in new[] { typeof(OpenAiLlmGateway), typeof(ResponsesLlmGateway),
                     typeof(AnthropicMessagesLlmGateway), typeof(DeepSeekFilesApiClient),
                     typeof(DashScopeVisualReasoningProvider) })
            Assert.AreSame(gateway, type.Assembly, type.Name);
    }

    [TestMethod]
    public void Factory_BindsRoutePerCall_WithoutLeakingMediaOrFileUploadsIntoText()
    {
        using var client = new HttpClient();
        using var files = new HttpClient();
        var options = new PlatformOptions("https://model.test/v1", "test", "model");
        ILlmGatewayFactory factory = new LlmGatewayFactory();
        var policy = new VisionRequestPolicy { MaxImagesPerRequest = 2 };
        var media = new LlmGatewayMedia("workspace", policy, null, null);
        var compat = new ProviderCompatConfig { RequiresStringContent = true };

        var openAi = (OpenAiLlmGateway)factory.CreateOpenAi(client, options, compat, media);
        Assert.AreSame(compat, openAi.Compat);
        Assert.AreSame(policy, openAi.VisionPolicy);
        Assert.AreEqual("workspace", openAi.WorkspaceId);

        var anthropic = (AnthropicMessagesLlmGateway)factory.CreateAnthropic(client, options, media);
        Assert.AreSame(policy, anthropic.VisionPolicy);
        Assert.AreEqual("workspace", anthropic.WorkspaceId);

        var responses = (ResponsesLlmGateway)factory.CreateResponses(client, options, media,
            () => files, providerId: "provider");
        Assert.AreSame(policy, responses.VisionPolicy);
        Assert.AreEqual("workspace", responses.WorkspaceId);
        Assert.IsInstanceOfType<DeepSeekFilesApiClient>(responses.DeepSeekFilesUploader);
        Assert.AreEqual("provider", responses.ProviderId);
        Assert.AreEqual("default", responses.CredentialEpoch);

        var text = (ResponsesLlmGateway)factory.CreateResponses(client, options);
        Assert.IsNull(text.DeepSeekFilesUploader);
        Assert.IsNull(text.ProviderId);
        Assert.IsNull(text.WorkspaceId);
        Assert.IsNull(text.VisionPolicy);
    }
}
