using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Logging;

namespace PuddingHost.Hosting;

/// <summary>
/// Routes Desktop control-plane calls to Core and delegates the signed-in caller's
/// identity only to the HTTP listener captured by this host.
/// </summary>
public sealed class PuddingControllerAddressRewriteHandler(
    PuddingHostOptions hostOptions,
    IPuddingServerAddressAccessor serverAddressAccessor,
    IHttpContextAccessor httpContextAccessor,
    ILogger<PuddingControllerAddressRewriteHandler> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var boundAddress = serverAddressAccessor.BaseAddress;
        if (hostOptions.Mode is PuddingHostMode.Desktop or PuddingHostMode.DesktopChild)
        {
            if (boundAddress is null)
                throw new InvalidOperationException(
                    "Desktop Core address has not been captured. " +
                    "PlatformApiClient can only be used after the Host has started.");
            var originalAddress = request.RequestUri
                ?? throw new InvalidOperationException("PlatformApiClient request URI is missing.");
            request.RequestUri = new UriBuilder(boundAddress)
            {
                Path = originalAddress.AbsolutePath,
                Query = originalAddress.Query,
                Fragment = originalAddress.Fragment,
            }.Uri;

            logger.LogDebug(
                "[PlatformApi] Rewrote Desktop control-plane request {OriginalAddress} to {BoundAddress}",
                originalAddress,
                request.RequestUri);
        }

        // HttpClientFactory pools handlers across users. Never cache a token on the handler
        // or copy arbitrary incoming headers to a configured remote Controller.
        if (request.Headers.Authorization is null
            && boundAddress is { IsLoopback: true }
            && request.RequestUri is { } target
            && Uri.Compare(boundAddress, target, UriComponents.SchemeAndServer,
                UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0
            && httpContextAccessor.HttpContext is { User.Identity.IsAuthenticated: true } context)
        {
            var token = await context.GetTokenAsync(JwtBearerDefaults.AuthenticationScheme, "access_token");
            if (!string.IsNullOrEmpty(token))
                request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, token);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
