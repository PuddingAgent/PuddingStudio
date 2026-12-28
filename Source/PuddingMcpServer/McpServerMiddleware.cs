using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer;

/// <summary>
/// HTTP transport for the MCP Streamable HTTP endpoint (POST/GET/DELETE <c>/mcp</c>) and the local
/// JSON fallback (<c>POST /api/local-hub/v1/tools/&lt;toolName&gt;</c>).
/// Handles Host/Origin validation, bearer token authentication, JSON-RPC dispatch and progress streaming.
/// </summary>
public sealed class McpServerMiddleware
{
    private readonly System.Net.IPNetwork[] _allowedNetworks;
    private readonly McpAuthFailureLimiter _failures = new(TimeProvider.System);
    private readonly RequestDelegate _next;
    private readonly McpServerRuntime _runtime;
    private readonly CancellationToken _stopping;
    private readonly ILogger<McpServerMiddleware>? _logger;

    public McpServerMiddleware(RequestDelegate next, McpServerRuntime runtime, IHostApplicationLifetime? lifetime = null,
        ILogger<McpServerMiddleware>? logger = null)
    {
        _logger = logger;
        _stopping = lifetime?.ApplicationStopping ?? default;
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _allowedNetworks = runtime.Options.AllowedCidrs.Select(System.Net.IPNetwork.Parse).ToArray();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        var options = _runtime.Options;
        var isMcpEndpoint = path.Equals(options.McpPath, StringComparison.Ordinal);
        var localToolsPrefix = options.LocalHubBasePath.TrimEnd('/') + "/tools/";
        var isLocalToolEndpoint = path.StartsWith(localToolsPrefix, StringComparison.Ordinal);

        if (!isMcpEndpoint && !isLocalToolEndpoint)
        {
            if (_next is not null)
            {
                await _next(context);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            }

            return;
        }

        var remote = context.Connection.RemoteIpAddress;
        var networkMcp = isMcpEndpoint && options.BindAddress == McpServerOptions.AnyBindAddress;
        if (remote?.IsIPv4MappedToIPv6 == true) remote = remote.MapToIPv4();
        if (networkMcp && (remote is null ||
            _allowedNetworks.Length > 0 && !_allowedNetworks.Any(range => range.Contains(remote))))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "source_denied", "Source address is not allowed.");
            return;
        }
        if (!networkMcp && remote is not null && !IPAddress.IsLoopback(remote))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "local_only",
                "This endpoint requires a loopback connection.");
            return;
        }

        if (!McpHostGuard.IsAllowedHost(context.Request.Host.Value, networkMcp ? context.Connection.LocalIpAddress : null))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "invalid_host",
                "Host must match the listening interface.");
            return;
        }

        var origins = context.Request.Headers.Origin;
        if (origins.Count > 1 || (origins.Count == 1 && !McpHostGuard.IsAllowedOrigin(origins[0])))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "invalid_origin",
                "Origin header must be a local origin.");
            return;
        }

        McpAuthFailureLimiter.SourceBudget? budget = null;
        if (networkMcp && !_failures.TryStart(remote!, out budget))
        {
            context.Response.Headers.RetryAfter = "60";
            await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests, "rate_limited", "Too many authentication failures.");
            return;
        }

        ExternalAgentPrincipal? principal;
        try
        {
            principal = await AuthenticateAsync(context);
        }
        finally
        {
            if (budget is not null && context.Response.StatusCode != StatusCodes.Status401Unauthorized)
                _failures.Release(budget);
        }
        if (principal is null)
        {
            return;
        }

        if (isMcpEndpoint)
        {
            await HandleMcpAsync(context, principal);
        }
        else
        {
            await HandleLocalToolAsync(context, principal, path[localToolsPrefix.Length..]);
        }
    }

    private async Task<ExternalAgentPrincipal?> AuthenticateAsync(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization;
        const string scheme = "Bearer ";
        if (authorization.Count != 1 ||
            authorization[0] is not { } header ||
            !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            await RejectUnauthorizedAsync(context);
            return null;
        }

        var token = header[scheme.Length..].Trim();
        if (token.Length == 0)
        {
            await RejectUnauthorizedAsync(context);
            return null;
        }

        McpAuthResult result;
        try
        {
            result = await _runtime.AuthenticateAsync(token, context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogFailure(context, "authentication", exception);
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "authentication_unavailable",
                "Authentication could not be completed.");
            return null;
        }

        if (!result.Succeeded || result.Principal is null)
        {
            await RejectUnauthorizedAsync(context);
            return null;
        }

        return result.Principal;
    }

    // Request data and exception messages can contain credentials.
    private void LogFailure(HttpContext context, string stage, Exception exception) =>
        _logger?.LogError("MCP {Stage} failed ({ExceptionType}, {HResult}), trace {TraceId}",
            stage, exception.GetType().Name, exception.HResult, context.TraceIdentifier);

    private static async Task RejectUnauthorizedAsync(HttpContext context)
    {
        context.Response.Headers["WWW-Authenticate"] = "Bearer";
        await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "invalid_token",
            "A valid bearer token is required.");
    }

    private async Task HandleMcpAsync(HttpContext context, ExternalAgentPrincipal principal)
    {
        var method = context.Request.Method;
        if (HttpMethods.IsPost(method))
        {
            await HandleMcpPostAsync(context, principal);
            return;
        }

        if (HttpMethods.IsGet(method))
        {
            await HandleMcpGetAsync(context, principal);
            return;
        }

        if (HttpMethods.IsDelete(method))
        {
            await HandleMcpDeleteAsync(context, principal);
            return;
        }

        context.Response.Headers["Allow"] = "POST, GET, DELETE";
        await WriteErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "method_not_allowed",
            "Use POST, GET or DELETE on the MCP endpoint.");
    }

    private async Task HandleMcpPostAsync(HttpContext context, ExternalAgentPrincipal principal)
    {
        var body = await ReadBodyAsync(context, _runtime.Options.MaxRequestBodyBytes);
        if (body is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Request body exceeds the configured limit.");
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null, McpJsonRpcErrors.ParseError,
                "Parse error.");
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null,
                    McpJsonRpcErrors.InvalidRequest, "Invalid Request.");
                return;
            }

            if (!McpJsonRpcProtocol.TryParseRequest(root, out var request, out var parseError))
            {
                await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null,
                    McpJsonRpcErrors.InvalidRequest, parseError);
                return;
            }

            var allowFrom = request.Method == "tools/call" && request.Params is { } parameters &&
                parameters.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                AllowsFromFilter(name.GetString()!);
            if (McpJsonRpcProtocol.TryFindIdentityField(root, allowFrom ? ["params", "arguments", "from"] : [], out var field))
            {
                await RejectIdentityFieldAsync(context, field, jsonRpc: true, request.Id);
                return;
            }

            switch (request.Method)
            {
                case "initialize":
                    await HandleInitializeAsync(context, principal, request);
                    return;
                case "notifications/initialized":
                    context.Response.StatusCode = StatusCodes.Status202Accepted;
                    return;
                case "ping":
                    await HandlePingAsync(context, request);
                    return;
                case "tools/list":
                    await HandleToolsListAsync(context, principal, request);
                    return;
                case "tools/call":
                    await HandleToolsCallAsync(context, principal, request);
                    return;
                default:
                    if (request.IsNotification)
                    {
                        context.Response.StatusCode = StatusCodes.Status202Accepted;
                        return;
                    }

                    await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                        McpJsonRpcErrors.MethodNotFound, $"Method not found: {request.Method}");
                    return;
            }
        }
    }

    private async Task HandleInitializeAsync(HttpContext context, ExternalAgentPrincipal principal, McpJsonRpcRequest request)
    {
        if (request.IsNotification)
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null,
                McpJsonRpcErrors.InvalidRequest, "initialize must be sent as a request with an id.");
            return;
        }

        var session = _runtime.Sessions.Create(principal);
        if (session is null)
        {
            if (principal.Revoked.IsCancellationRequested)
                await RejectUnauthorizedAsync(context);
            else
                await WriteJsonRpcErrorAsync(context, StatusCodes.Status429TooManyRequests, request.Id,
                    McpJsonRpcErrors.SessionLimit, "Session limit reached. Close an unused session and retry.");
            return;
        }
        context.Response.Headers["Mcp-Session-Id"] = session.Id;

        var protocolVersion = _runtime.Options.ProtocolVersion;
        if (request.Params is { ValueKind: JsonValueKind.Object } parameters &&
            parameters.TryGetProperty("protocolVersion", out var requestedVersion) &&
            requestedVersion.ValueKind == JsonValueKind.String &&
            requestedVersion.GetString() is { Length: > 0 } version &&
            _runtime.Options.SupportedProtocolVersions.Contains(version, StringComparer.Ordinal))
        {
            protocolVersion = version;
        }

        var result = new Dictionary<string, object?>
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["tools"] = new Dictionary<string, object?> { ["listChanged"] = false }
            },
            ["serverInfo"] = new Dictionary<string, object?>
            {
                ["name"] = _runtime.Options.ServerName,
                ["version"] = _runtime.Options.ServerVersion
            }
        };

        await WriteJsonRpcResultAsync(context, request.Id, result);
    }

    private async Task HandlePingAsync(HttpContext context, McpJsonRpcRequest request)
    {
        if (request.IsNotification)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        await WriteJsonRpcResultAsync(context, request.Id, new Dictionary<string, object?>());
    }

    private async Task HandleToolsListAsync(HttpContext context, ExternalAgentPrincipal principal, McpJsonRpcRequest request)
    {
        var session = await ResolveSessionAsync(context, principal, request.Id);
        if (session is null)
        {
            return;
        }

        if (request.IsNotification)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        var tools = _runtime.ListTools(principal)
            .Select(descriptor => (object)new Dictionary<string, object?>
            {
                ["name"] = descriptor.Name,
                ["description"] = descriptor.Description,
                ["inputSchema"] = McpJsonRpcProtocol.ParseSchema(descriptor.InputSchemaJson)
            })
            .ToArray();

        await WriteJsonRpcResultAsync(context, request.Id, new Dictionary<string, object?> { ["tools"] = tools });
        _ = session;
    }

    private async Task HandleToolsCallAsync(HttpContext context, ExternalAgentPrincipal principal, McpJsonRpcRequest request)
    {
        var session = await ResolveSessionAsync(context, principal, request.Id);
        if (session is null)
        {
            return;
        }

        if (request.IsNotification)
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        if (request.Params is not { ValueKind: JsonValueKind.Object } parameters)
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                McpJsonRpcErrors.InvalidParams, "tools/call requires a params object.");
            return;
        }

        var toolName = parameters.TryGetProperty("name", out var nameElement) &&
                       nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(toolName))
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                McpJsonRpcErrors.InvalidParams, "tools/call requires a tool name.");
            return;
        }

        JsonElement arguments;
        if (parameters.TryGetProperty("arguments", out var argumentsElement) &&
            argumentsElement.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (argumentsElement.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                    McpJsonRpcErrors.InvalidParams, "arguments must be a JSON object.");
                return;
            }

            arguments = argumentsElement.Clone();
        }
        else
        {
            using var empty = JsonDocument.Parse("{}");
            arguments = empty.RootElement.Clone();
        }

        JsonElement? progressToken = null;
        if (parameters.TryGetProperty("_meta", out var meta) &&
            meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("progressToken", out var tokenElement) &&
            tokenElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            progressToken = tokenElement.Clone();
        }

        if (!_runtime.TryGetHandler(toolName, out var handler))
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                McpJsonRpcErrors.InvalidParams, $"Unknown tool: {toolName}");
            return;
        }

        if (!McpToolAuthorization.IsAllowed(principal, handler.Descriptor))
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                McpJsonRpcErrors.ToolNotPermitted, $"Tool not permitted: {toolName}");
            return;
        }

        var reporter = new SessionProgressReporter(session, progressToken);
        using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
        var heartbeat = progressToken is null
            ? null
            : RunHeartbeatAsync(reporter, callCancellation.Token);

        McpToolResult toolResult;
        try
        {
            toolResult = await McpServerRuntime.InvokeAsync(handler, principal, arguments, reporter, callCancellation.Token);
        }
        catch (McpToolInputException exception)
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                McpJsonRpcErrors.InvalidParams, exception.Message);
            return;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            LogFailure(context, "tools/call", exception);
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status200OK, request.Id,
                McpJsonRpcErrors.InternalError, "Tool execution failed.");
            return;
        }
        finally
        {
            await callCancellation.CancelAsync();
            if (heartbeat is not null)
            {
                try
                {
                    await heartbeat;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        if (principal.Revoked.IsCancellationRequested)
        {
            await RejectUnauthorizedAsync(context);
            return;
        }

        var content = toolResult.Content.IsDefault
            ? Array.Empty<object>()
            : toolResult.Content
                .Select(item => (object)new Dictionary<string, object?>
                {
                    ["type"] = item.Type,
                    ["text"] = item.Text
                })
                .ToArray();

        await WriteJsonRpcResultAsync(context, request.Id, new Dictionary<string, object?>
        {
            ["content"] = content,
            ["isError"] = toolResult.IsError
        });
    }

    private async Task RunHeartbeatAsync(IMcpProgressReporter reporter, CancellationToken cancellationToken)
    {
        var interval = _runtime.Options.ProgressHeartbeatInterval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }

        var counter = 0;
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                counter++;
                await reporter.ReportAsync(counter, null, "heartbeat", cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleMcpGetAsync(HttpContext context, ExternalAgentPrincipal principal)
    {
        var session = await ResolveSessionAsync(context, principal);
        if (session is null)
        {
            return;
        }

        if (!session.TrySubscribe(out var channel))
        {
            await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests, "stream_limit",
                "Close an unused progress stream and retry.");
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        using var stream = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, principal.Revoked, _stopping);
        try
        {
            await context.Response.WriteAsync(": connected\n\n", stream.Token);
            await context.Response.Body.FlushAsync(stream.Token);

            await foreach (var payload in channel.Reader.ReadAllAsync(stream.Token))
            {
                await context.Response.WriteAsync($"event: message\ndata: {payload}\n\n", stream.Token);
                await context.Response.Body.FlushAsync(stream.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            session.Unsubscribe(channel);
        }
    }

    private async Task HandleMcpDeleteAsync(HttpContext context, ExternalAgentPrincipal principal)
    {
        var session = await ResolveSessionAsync(context, principal);
        if (session is null)
        {
            return;
        }

        _runtime.Sessions.Remove(session.Id, principal);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleLocalToolAsync(HttpContext context, ExternalAgentPrincipal principal, string toolSegment)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers["Allow"] = "POST";
            await WriteErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "method_not_allowed", "Use POST.");
            return;
        }

        var toolName = Uri.UnescapeDataString(toolSegment);
        if (string.IsNullOrWhiteSpace(toolName) || toolName.Contains('/'))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "unknown_tool", "Tool not found.");
            return;
        }

        var body = await ReadBodyAsync(context, _runtime.Options.MaxRequestBodyBytes);
        if (body is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Request body exceeds the configured limit.");
            return;
        }

        JsonElement arguments;
        if (body.Length == 0 || body.All(b => b is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t'))
        {
            using var empty = JsonDocument.Parse("{}");
            arguments = empty.RootElement.Clone();
        }
        else
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_json",
                    "Request body must be valid JSON.");
                return;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request",
                        "Request body must be a JSON object.");
                    return;
                }

                if (McpJsonRpcProtocol.TryFindIdentityField(root, AllowsFromFilter(toolName) ? ["from"] : [], out var field))
                {
                    await RejectIdentityFieldAsync(context, field, jsonRpc: false);
                    return;
                }

                arguments = root.Clone();
            }
        }

        if (!_runtime.TryGetHandler(toolName, out var handler))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "unknown_tool", "Tool not found.");
            return;
        }

        if (!McpToolAuthorization.IsAllowed(principal, handler.Descriptor))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "tool_not_permitted",
                "Tool not permitted for the bound agent.");
            return;
        }

        try
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
            var result = await McpServerRuntime.InvokeAsync(handler, principal, arguments, NullProgressReporter.Instance, call.Token);
            if (principal.Revoked.IsCancellationRequested)
            {
                await RejectUnauthorizedAsync(context);
                return;
            }

            var content = result.Content.IsDefault
                ? Array.Empty<object>()
                : result.Content
                    .Select(item => (object)new Dictionary<string, object?>
                    {
                        ["type"] = item.Type,
                        ["text"] = item.Text
                    })
                    .ToArray();

            await WriteJsonAsync(context, StatusCodes.Status200OK, new Dictionary<string, object?>
            {
                ["ok"] = true, // Transport completed. Tool failures are reported separately in isError.
                ["tool"] = toolName,
                ["isError"] = result.IsError,
                ["content"] = content
            });
        }
        catch (McpToolInputException exception)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_arguments", exception.Message);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogFailure(context, "local tool", exception);
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "tool_execution_failed",
                "Tool execution failed.");
        }
    }

    private async Task<McpSession?> ResolveSessionAsync(HttpContext context, ExternalAgentPrincipal principal, JsonElement? id = null)
    {
        var values = context.Request.Headers["Mcp-Session-Id"];
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, id,
                McpJsonRpcErrors.InvalidRequest, "Mcp-Session-Id header is required.");
            return null;
        }

        if (!_runtime.Sessions.TryGet(values[0]!.Trim(), principal, out var session))
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status404NotFound, id,
                McpJsonRpcErrors.SessionNotFound, "MCP session not found or expired.");
            return null;
        }

        return session;
    }

    private bool AllowsFromFilter(string name) =>
        _runtime.TryGetHandler(name, out var handler) && handler.Descriptor.AllowsFromFilter;

    private static Task RejectIdentityFieldAsync(HttpContext context, string field, bool jsonRpc, JsonElement? id = null)
    {
        const string code = "identity_field_rejected";
        var message = $"Identity field '{field}' is server-bound and not accepted.";
        if (!jsonRpc) return WriteErrorAsync(context, StatusCodes.Status400BadRequest, code, message);

        // JSON-RPC requires a numeric code. Expose the common reason in error.data.
        return WriteJsonAsync(context, StatusCodes.Status400BadRequest, new
        {
            jsonrpc = "2.0", id,
            error = new { code = McpJsonRpcErrors.InvalidRequest, message, data = new { code } }
        });
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpContext context, int maxBytes)
    {
        if (context.Request.ContentLength is { } declared && declared > maxBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task WriteJsonRpcResultAsync(HttpContext context, JsonElement? id, object result)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };
        await WriteJsonAsync(context, StatusCodes.Status200OK, payload);
    }

    private static Task WriteJsonRpcErrorAsync(HttpContext context, int statusCode, JsonElement? id, int code, string message)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new Dictionary<string, object?>
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return WriteJsonAsync(context, statusCode, payload);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message) =>
        WriteJsonAsync(context, statusCode, new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["error"] = new Dictionary<string, object?>
            {
                ["code"] = code,
                ["message"] = message
            }
        });

    private static async Task WriteJsonAsync(HttpContext context, int statusCode, object payload)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload), context.RequestAborted);
    }
}
