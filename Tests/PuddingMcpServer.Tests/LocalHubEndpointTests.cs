using System.Net;
using System.Text.Json;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class LocalHubEndpointTests
{
    [TestMethod]
    public async Task Echo_ReturnsJsonEnvelope()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(
            TestTools.Echo, """{"text":"local"}""", TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.IsTrue(root.GetProperty("ok").GetBoolean());
        Assert.AreEqual(TestTools.Echo, root.GetProperty("tool").GetString());
        Assert.IsFalse(root.GetProperty("isError").GetBoolean());
        Assert.AreEqual("echo:local", root.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task EmptyBody_IsTreatedAsEmptyObject()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(TestTools.WhoAmI, string.Empty, TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        StringAssert.Contains(document.RootElement.GetProperty("content")[0].GetProperty("text").GetString(), "wb-assistant");
    }

    [TestMethod]
    public async Task ForbiddenTool_Returns403()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(
            TestTools.TaskCreate, """{"title":"x"}""", TestTokens.Reduced);

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        Assert.IsFalse(document.RootElement.GetProperty("ok").GetBoolean());
    }

    [TestMethod]
    public async Task UnknownTool_Returns404()
    {
        var (response, _) = await McpHttp.PostLocalToolAsync("hub_unknown", "{}", TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task InvalidArguments_Returns400()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(
            TestTools.TaskCreate, "{}", TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        Assert.AreEqual("invalid_arguments", document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task IdentityFieldInBody_IsRejected()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(
            TestTools.TaskCreate, """{"title":"x","workspaceId":"other-workspace"}""", TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        Assert.AreEqual("identity_field_rejected",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task GetMethod_Returns405()
    {
        var request = McpHttp.CreateRequest(HttpMethod.Get, "/api/local-hub/v1/tools/" + TestTools.Echo, TestTokens.Full);
        var (response, _) = await McpHttp.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [TestMethod]
    public async Task ToolLevelError_SetsIsError()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(TestTools.Fail, "{}", TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        Assert.IsTrue(document.RootElement.GetProperty("isError").GetBoolean());
        Assert.AreEqual("tool-level failure", document.RootElement.GetProperty("content")[0].GetProperty("text").GetString());
    }
}
