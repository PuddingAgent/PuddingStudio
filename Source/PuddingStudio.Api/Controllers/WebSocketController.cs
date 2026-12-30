using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingAgent.Connectors;

namespace PuddingAgent.Controllers;

/// <summary>
/// WebSocket 连接端点。
/// 路由：ws://host:5000/ws/connect
/// 在升级前验证请求来源和已认证的用户身份。
/// </summary>
[ApiController]
[Authorize]
public class WebSocketController : ControllerBase
{
    private readonly WebSocketConnector _wsConnector;
    private readonly ILogger<WebSocketController> _logger;

    public WebSocketController(WebSocketConnector wsConnector, ILogger<WebSocketController> logger)
    {
        _wsConnector = wsConnector;
        _logger = logger;
    }

    [Route("/ws/connect")]
    public async Task Connect()
    {
        if (Request.Headers.TryGetValue("Origin", out var origins)
            && (origins.Count != 1 || !IsSameOrigin(origins[0])))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var identity = User.Identity as ClaimsIdentity;
        var authenticatedUser = identity?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? identity?.FindFirst("sub")?.Value;
        if (identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(authenticatedUser))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            _logger.LogWarning("[WS:Endpoint] Not a WebSocket request, rejecting");
            HttpContext.Response.StatusCode = 400;
            return;
        }

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        var connectionId = $"ws-{Guid.NewGuid():N}"[..16];

        await _wsConnector.AcceptAsync(socket, connectionId, authenticatedUser, HttpContext.RequestAborted);
    }

    private bool IsSameOrigin(string? value)
    {
        var prefix = Request.Scheme + "://";
        if (value == null || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            value.AsSpan(prefix.Length).IndexOfAny("/\\@?#") >= 0 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var origin) || !origin.IsWellFormedOriginalString())
            return false;

        return Uri.TryCreate(prefix + Request.Host.ToUriComponent(), UriKind.Absolute, out var expected)
            && origin == expected;
    }
}
