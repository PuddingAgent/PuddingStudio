using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer.Tests;

internal static class TestTokens
{
    public const string Full = "pdm_full_token";
    public const string Reduced = "pdm_reduced_token";
    public const string Disabled = "pdm_disabled_token";
}

internal sealed class TestTokenAuthenticator : IMcpTokenAuthenticator
{
    private readonly Dictionary<string, ExternalAgentPrincipal> _principals = new(StringComparer.Ordinal);

    public TestTokenAuthenticator()
    {
        _principals[TestTokens.Full] = new ExternalAgentPrincipal
        {
            AgentId = "wb-assistant",
            WorkspaceId = "default",
            ActorId = "wb-assistant",
            AllowedPermissions = McpPermissionGroups.All.ToImmutableHashSet(StringComparer.Ordinal)
        };
        _principals[TestTokens.Reduced] = new ExternalAgentPrincipal
        {
            AgentId = "wb-readonly",
            WorkspaceId = "default",
            AllowedPermissions = ImmutableHashSet.Create(
                StringComparer.Ordinal, McpPermissionGroups.Identity, McpPermissionGroups.PeerMessaging)
        };
        _principals[TestTokens.Disabled] = new ExternalAgentPrincipal
        {
            AgentId = "wb-disabled",
            WorkspaceId = "default",
            Enabled = false,
            AllowedPermissions = McpPermissionGroups.All.ToImmutableHashSet(StringComparer.Ordinal)
        };
    }

    public ValueTask<McpAuthResult> AuthenticateAsync(string accessToken, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_principals.TryGetValue(accessToken, out var principal)
            ? McpAuthResult.Success(principal)
            : McpAuthResult.Failure("invalid_token"));
}

internal sealed class DelegateTool : IMcpServerToolHandler
{
    private readonly Func<McpToolInvocationContext, JsonElement, IMcpProgressReporter, CancellationToken, Task<McpToolResult>> _invoke;

    public DelegateTool(
        McpToolDescriptor descriptor,
        Func<McpToolInvocationContext, JsonElement, IMcpProgressReporter, CancellationToken, Task<McpToolResult>> invoke)
    {
        Descriptor = descriptor;
        _invoke = invoke;
    }

    public McpToolDescriptor Descriptor { get; }

    public Task<McpToolResult> InvokeAsync(
        McpToolInvocationContext context,
        JsonElement arguments,
        IMcpProgressReporter progress,
        CancellationToken cancellationToken) =>
        _invoke(context, arguments, progress, cancellationToken);
}

internal static class TestTools
{
    public const string Echo = "hub_echo";
    public const string WhoAmI = "hub_whoami";
    public const string WaitInbox = "hub_wait_inbox";
    public const string TaskCreate = "hub_task_create";
    public const string Fail = "hub_fail";
    public const string Slow = "hub_slow";

    private const string EmptySchema = """{"type":"object","properties":{}}""";

    public static IEnumerable<IMcpServerToolHandler> CreateAll()
    {
        yield return new DelegateTool(
            new McpToolDescriptor
            {
                Name = Echo,
                Description = "Echo the supplied text.",
                RequiredPermission = McpPermissionGroups.Identity,
                InputSchemaJson = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}"""
            },
            (_, arguments, _, _) => Task.FromResult(McpToolResult.Text("echo:" + RequireText(arguments))));

        yield return new DelegateTool(
            new McpToolDescriptor
            {
                Name = WhoAmI,
                Description = "Return the bound agent identity.",
                RequiredPermission = McpPermissionGroups.Identity,
                InputSchemaJson = EmptySchema
            },
            (context, _, _, _) => Task.FromResult(McpToolResult.Text(JsonSerializer.Serialize(new
            {
                agentId = context.AgentId,
                workspaceId = context.WorkspaceId
            }))));

        yield return new DelegateTool(
            new McpToolDescriptor
            {
                Name = WaitInbox,
                Description = "Wait for inbox messages while reporting progress.",
                RequiredPermission = McpPermissionGroups.PeerMessaging,
                InputSchemaJson = EmptySchema
            },
            async (_, _, progress, cancellationToken) =>
            {
                await progress.ReportAsync(1, 2, "waiting for peer", cancellationToken);
                await Task.Delay(15, cancellationToken);
                await progress.ReportAsync(2, 2, "reply ready", cancellationToken);
                return McpToolResult.Text("inbox-ready");
            });

        yield return new DelegateTool(
            new McpToolDescriptor
            {
                Name = TaskCreate,
                Description = "Create a task card (requires task manage permission).",
                RequiredPermission = McpPermissionGroups.TaskManage,
                InputSchemaJson = """{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}"""
            },
            (_, arguments, _, _) =>
            {
                if (!arguments.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String)
                {
                    throw new McpToolInputException("Argument 'title' is required.");
                }

                return Task.FromResult(McpToolResult.Text("created:" + title.GetString()));
            });

        yield return new DelegateTool(
            new McpToolDescriptor
            {
                Name = Fail,
                Description = "Returns a tool-level error result.",
                RequiredPermission = McpPermissionGroups.Identity,
                InputSchemaJson = EmptySchema
            },
            (_, _, _, _) => Task.FromResult(McpToolResult.Error("tool-level failure")));

        yield return new DelegateTool(
            new McpToolDescriptor
            {
                Name = Slow,
                Description = "Sleeps for the requested number of milliseconds.",
                RequiredPermission = McpPermissionGroups.PeerMessaging,
                InputSchemaJson = """{"type":"object","properties":{"delayMs":{"type":"integer"}},"required":["delayMs"]}"""
            },
            async (_, arguments, _, cancellationToken) =>
            {
                var delay = arguments.TryGetProperty("delayMs", out var value) && value.TryGetInt32(out var ms)
                    ? ms
                    : 100;
                await Task.Delay(delay, cancellationToken);
                return McpToolResult.Text("slept:" + delay);
            });
    }

    private static string RequireText(JsonElement arguments) =>
        arguments.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new McpToolInputException("Argument 'text' is required.");
}

[TestClass]
public static class McpServerTestEnvironment
{
    private static McpServerHost? _host;

    public static HttpClient Client { get; private set; } = null!;

    public static McpServerRuntime Runtime { get; private set; } = null!;

    [AssemblyInitialize]
    public static async Task Initialize(TestContext context)
    {
        Runtime = CreateRuntime(TimeSpan.Zero);
        _host = await McpServerHost.StartAsync(Runtime);
        Client = new HttpClient { BaseAddress = _host.BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
    }

    [AssemblyCleanup]
    public static async Task Cleanup()
    {
        Client?.Dispose();
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    public static McpServerRuntime CreateRuntime(TimeSpan heartbeatInterval)
    {
        var options = new McpServerOptions
        {
            Port = 0,
            ProgressHeartbeatInterval = heartbeatInterval,
            SessionIdleTimeout = TimeSpan.FromHours(1)
        };
        return new McpServerRuntime(options, new TestTokenAuthenticator(), TestTools.CreateAll());
    }
}

internal static class McpHttp
{
    public static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        string? token = null,
        string? sessionId = null,
        string? origin = null,
        string? host = null,
        string? jsonBody = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        if (sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (host is not null)
        {
            request.Headers.Host = host;
        }

        return request;
    }

    public static async Task<(HttpResponseMessage Response, string Body)> SendAsync(HttpRequestMessage request)
    {
        var response = await McpServerTestEnvironment.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response, body);
    }

    public static Task<(HttpResponseMessage Response, string Body)> PostMcpAsync(
        string json,
        string? token,
        string? sessionId = null,
        string? origin = null,
        string? host = null) =>
        SendAsync(CreateRequest(HttpMethod.Post, "/mcp", token, sessionId, origin, host, json));

    public static Task<(HttpResponseMessage Response, string Body)> PostLocalToolAsync(
        string toolName,
        string json,
        string? token,
        string? origin = null) =>
        SendAsync(CreateRequest(HttpMethod.Post, "/api/local-hub/v1/tools/" + toolName, token, origin: origin, jsonBody: json));

    public static async Task<string> InitializeSessionAsync(string token = TestTokens.Full, HttpClient? client = null)
    {
        client ??= McpServerTestEnvironment.Client;
        var initialize = CreateRequest(
            HttpMethod.Post,
            "/mcp",
            token,
            jsonBody: """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}}""");
        var response = await client.SendAsync(initialize);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "initialize must succeed.");
        Assert.IsTrue(response.Headers.TryGetValues("Mcp-Session-Id", out var values), "initialize must return Mcp-Session-Id.");
        var sessionId = values!.First();

        var initialized = CreateRequest(
            HttpMethod.Post,
            "/mcp",
            token,
            sessionId,
            jsonBody: """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var ack = await client.SendAsync(initialized);
        Assert.AreEqual(HttpStatusCode.Accepted, ack.StatusCode, "notifications/initialized must return 202.");
        return sessionId;
    }

    public static string CallToolJson(string toolName, string argumentsJson = "{}", string? progressToken = null, string id = "\"call-1\"")
    {
        var meta = progressToken is null ? string.Empty : $",\"_meta\":{{\"progressToken\":{JsonSerializer.Serialize(progressToken)}}}";
        return $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":{JsonSerializer.Serialize(toolName)},\"arguments\":{argumentsJson}{meta}}}}}";
    }
}

internal sealed class SseClient : IAsyncDisposable
{
    private const string ConnectedMarker = "__connected__";
    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Channel<string> _data = Channel.CreateUnbounded<string>();
    private readonly Task _pump;

    private SseClient(HttpResponseMessage response)
    {
        _response = response;
        _pump = Task.Run(PumpAsync);
    }

    public static async Task<SseClient> ConnectAsync(string token, string sessionId, HttpClient? client = null)
    {
        client ??= McpServerTestEnvironment.Client;
        var request = McpHttp.CreateRequest(HttpMethod.Get, "/mcp", token, sessionId);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var sse = new SseClient(response);
        await sse.WaitForDataAsync(item => item == ConnectedMarker, timeoutMs: 5000, includeMarker: true);
        return sse;
    }

    private async Task PumpAsync()
    {
        try
        {
            await using var stream = await _response.Content.ReadAsStreamAsync(_cancellation.Token);
            using var reader = new StreamReader(stream);
            while (!_cancellation.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cancellation.Token);
                if (line is null)
                {
                    break;
                }

                if (line == ": connected")
                {
                    _data.Writer.TryWrite(ConnectedMarker);
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    _data.Writer.TryWrite(line["data:".Length..].Trim());
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _data.Writer.TryComplete();
        }
    }

    public async Task<string> WaitForDataAsync(Func<string, bool> predicate, int timeoutMs = 5000, bool includeMarker = false)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        try
        {
            while (true)
            {
                var item = await _data.Reader.ReadAsync(timeout.Token);
                if (item == ConnectedMarker)
                {
                    if (includeMarker)
                    {
                        return item;
                    }

                    continue;
                }

                if (predicate(item))
                {
                    return item;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"Timed out after {timeoutMs}ms waiting for SSE data.");
            throw;
        }
    }

    public async Task WaitForClosedAsync(TimeSpan timeout)
    {
        using var timeoutCancellation = new CancellationTokenSource(timeout);
        try
        {
            while (await _data.Reader.WaitToReadAsync(timeoutCancellation.Token))
            {
                _data.Reader.TryRead(out _);
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"Timed out after {timeout} waiting for the SSE stream to close.");
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync();
        _response.Dispose();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException)
        {
        }

        _cancellation.Dispose();
    }
}
