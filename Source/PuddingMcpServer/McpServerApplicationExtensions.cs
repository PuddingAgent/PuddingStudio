using Microsoft.AspNetCore.Builder;

namespace PuddingMcpServer;

/// <summary>Host integration helpers. PuddingHost assembly is intentionally untouched by this component.</summary>
public static class McpServerApplicationExtensions
{
    /// <summary>Registers the MCP endpoint (<c>/mcp</c>) and local JSON tool fallback on the pipeline.</summary>
    public static IApplicationBuilder UseMcpServer(this IApplicationBuilder app, McpServerRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(runtime);
        return app.UseMiddleware<McpServerMiddleware>(runtime);
    }
}
