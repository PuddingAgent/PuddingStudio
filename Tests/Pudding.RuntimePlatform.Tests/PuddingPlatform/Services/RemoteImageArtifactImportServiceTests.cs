using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Diagnostics;
using PuddingPlatform.Services;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class RemoteImageArtifactImportServiceTests
{
    [TestMethod]
    public async Task ImportAsync_SniffsStoresAndReusesPublicImage()
    {
        var handler = new RecordingHandler(
            HttpStatusCode.OK,
            VisionTestImages.PngImage(32, 32),
            "text/plain");
        var service = CreateService(handler);

        var first = await service.ImportAsync(
            "default",
            "https://images.example/cat.png");
        var reused = await service.ImportAsync(
            "default",
            "https://images.example/cat.png");

        StringAssert.StartsWith(first.ArtifactId, "vision-");
        Assert.AreEqual("image/png", first.MimeType);
        Assert.IsTrue(Path.IsPathFullyQualified(first.LocalPath));
        Assert.IsTrue(File.Exists(first.LocalPath));
        Assert.IsFalse(first.Reused);
        Assert.IsTrue(reused.Reused);
        Assert.AreEqual(first.ArtifactId, reused.ArtifactId);
        Assert.AreEqual(1, handler.RequestCount);
    }

    [TestMethod]
    [DataRow("http://images.example/cat.png")]
    [DataRow("https://user@images.example/cat.png")]
    [DataRow("https://localhost/cat.png")]
    [DataRow("https://[::ffff:127.0.0.1]/cat.png")]
    [DataRow("https://10.0.0.1/cat.png")]
    [DataRow("https://169.254.169.254/cat.png")]
    [DataRow("https://198.18.1.2/cat.png")]
    [DataRow("https://images.example:8200/cat.png")]
    public async Task ImportAsync_RejectsRestrictedUrlsBeforeSending(string url)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, VisionTestImages.PngImage(32, 32), "image/png");
        var service = CreateService(handler);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.ImportAsync("default", url));
        Assert.AreEqual(0, handler.RequestCount);
    }

    [TestMethod]
    public async Task PublicNetworkHandler_EnforcesDirectHttpsWithoutCookiesOrRedirects()
    {
        using var handler = RemoteImageArtifactImportService.CreatePublicNetworkHandler();
        var guard = Assert.IsInstanceOfType<DelegatingHandler>(handler);
        var transport = Assert.IsInstanceOfType<SocketsHttpHandler>(guard.InnerHandler);
        Assert.IsFalse(transport.AllowAutoRedirect);
        Assert.IsFalse(transport.UseCookies);
        Assert.IsFalse(transport.UseProxy);
        Assert.IsNotNull(transport.ConnectCallback);
        Assert.IsNull(transport.SslOptions.RemoteCertificateValidationCallback);
        Assert.AreEqual(DecompressionMethods.All, transport.AutomaticDecompression);
        Assert.AreEqual(TimeSpan.FromSeconds(15), transport.ConnectTimeout);
        Assert.AreEqual(TimeSpan.FromMinutes(5), transport.PooledConnectionLifetime);

        using var client = new HttpClient(handler, disposeHandler: false);
        var error = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(
            () => client.GetAsync("http://images.example/cat.png"));
        Assert.AreEqual("public_https", error.PolicyName);
        Assert.AreEqual("https_required", error.RuleCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Found, null)]
    [DataRow(HttpStatusCode.OK, "https://images.example/other.png")]
    public async Task ImportAsync_RejectsRedirectEvenWithAnImageBody(HttpStatusCode status, string? finalUrl)
    {
        var handler = new RecordingHandler(status, VisionTestImages.PngImage(32, 32), "image/png", finalUrl);
        var service = CreateService(handler);

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => service.ImportAsync("default", "https://images.example/cat.png"));
        StringAssert.Contains(error.Message, "redirect");
        Assert.AreEqual(1, handler.RequestCount);
    }

    [TestMethod]
    public async Task ImportAsync_RejectsNonImageBytes()
    {
        var handler = new RecordingHandler(
            HttpStatusCode.OK,
            [1, 2, 3, 4],
            "image/png");
        var service = CreateService(handler);

        await Assert.ThrowsExactlyAsync<UnsupportedVisionArtifactMediaTypeException>(
            () => service.ImportAsync(
                "default",
                "https://images.example/not-image.png"));
    }

    private static RemoteImageArtifactImportService CreateService(
        HttpMessageHandler handler)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"pudding-remote-image-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var storage = new VisionArtifactStorageService(
            PuddingDataPaths.FromRoot(root),
            NullLogger<VisionArtifactStorageService>.Instance);
        return new RemoteImageArtifactImportService(
            new StaticHttpClientFactory(new HttpClient(handler)),
            storage,
            NullLogger<RemoteImageArtifactImportService>.Instance);
    }

    private sealed class StaticHttpClientFactory(HttpClient client)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RecordingHandler(
        HttpStatusCode statusCode,
        byte[] body,
        string contentType,
        string? finalUrl = null)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            if (finalUrl is not null)
                request.RequestUri = new Uri(finalUrl);
            var response = new HttpResponseMessage(statusCode)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(body),
            };
            if (statusCode == HttpStatusCode.Found)
                response.Headers.Location = new Uri("https://images.example/other.png");
            response.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            return Task.FromResult(response);
        }
    }
}
