using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Platform;

namespace PuddingAgent.Controllers;

/// <summary>浏览器图片请求不带 API 令牌。只提供随包目录中已启用的预置 PNG。</summary>
[ApiController]
[Route("assets/agent-avatars")]
public sealed class PresetAvatarController(IAgentAvatarCatalog catalog) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("/favicon.ico")]
    [HttpHead("/favicon.ico")]
    public IActionResult Favicon()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var icon = Path.Combine(root, "admin", "favicon.ico");
        if (!System.IO.File.Exists(icon)) icon = Path.Combine(root, "favicon.ico");
        if (!System.IO.File.Exists(icon)) return NotFound();
        Response.Headers.XContentTypeOptions = "nosniff";
        return PhysicalFile(icon, "image/x-icon");
    }

    [AllowAnonymous]
    [HttpGet("{fileName}")]
    [HttpHead("{fileName}")]
    public IActionResult Image(string fileName)
    {
        if (!fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            fileName.IndexOfAny(['/', '\\', ':']) >= 0 ||
            !catalog.List().Any(a => a.IsEnabled && a.FileName == fileName))
            return NotFound();

        var path = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "agent-avatars", fileName);
        if (!System.IO.File.Exists(path)) return NotFound();

        Response.Headers.CacheControl = "public, max-age=3600";
        Response.Headers.XContentTypeOptions = "nosniff";
        return PhysicalFile(path, "image/png");
    }
}
