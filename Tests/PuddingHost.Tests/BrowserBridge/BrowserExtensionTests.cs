using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingBrowser.Extension;
using PuddingCode.Runtime;
using PuddingCode.Tools;

namespace PuddingHost.Tests.BrowserBridge;

public sealed class BrowserExtensionTests
{
    private static ToolExecutionRequest Request(string args) => new()
    {
        ToolCallId = Guid.NewGuid().ToString("N"),
        ArgumentsJson = args,
        Context = new ToolExecutionContext
        {
            WorkspaceId = "workspace", SessionId = "session", AgentInstanceId = "agent",
            ExecutionIdentity = new RuntimeExecutionIdentity
            {
                Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = "conversation",
                RunId = Guid.NewGuid().ToString("N"), TraceId = null, VerifiedWebUserId = "account"
            }
        }
    };

    private static IPuddingTool Resolve(BrowserBridgeTestHost host)
    {
        var tool = host.Services.GetRequiredService<IPuddingToolRegistry>().GetTool("browser_extension");
        Assert.NotNull(tool);
        Assert.Equal(SubAgentExposure.MainAgentOnly, tool.Descriptor.SubAgentExposure);
        return tool;
    }

    [Theory]
    [InlineData("https://example.org", "127.0.0.1", false)]
    [InlineData(ExtensionBridge.Origin, "192.0.2.1", false)]
    [InlineData(ExtensionBridge.Origin, "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", false)]
    public async Task EndpointRejectsForeignOrProxiedRequests(string? origin, string remote, bool forwarded)
    {
        await using var host = await BrowserBridgeTestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1" + ExtensionBridge.Path);
        if (origin != null) request.Headers.Add("Origin", origin);
        request.Headers.Add("X-Test-Remote-IP", remote);
        if (forwarded) request.Headers.Add("X-Forwarded-For", "127.0.0.1");
        using var response = await host.HttpClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task OnlyMainConversationCanIssueAndUseAnInvitationAcrossTurns()
    {
        await using var host = await BrowserBridgeTestHost.StartAsync(useKestrel: true);
        var tool = Resolve(host);
        var pair = Request("""{"action":"pair"}""");
        var context = pair.Context;
        var identity = context.ExecutionIdentity!;
        foreach (var rejected in new[] { context with { ExecutionIdentity = null },
            context with { ExecutionIdentity = identity with { VerifiedWebUserId = null, TaskBoardUserId = "account" } },
            context with { ExecutionIdentity = identity with { TaskBoardRestricted = true } },
            context with { ExecutionIdentity = identity with { Kind = RuntimeExecutionKind.SubAgent, ParentRunId = "parent" } } })
            Assert.False((await tool.ExecuteAsync(pair with { Context = rejected })).Success);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var invitation = await tool.ExecuteAsync(pair, ct);
        Assert.True(invitation.Success, invitation.Error);
        var code = JsonSerializer.Deserialize<JsonElement>(invitation.Output).GetProperty("code").GetString()!.Split('.');
        Assert.Equal(host.HttpClient.BaseAddress!.Port.ToString(), code[0]);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", ExtensionBridge.Origin);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{code[0]}{ExtensionBridge.Path}"), ct);
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { ticket = code[1], write = true }),
            WebSocketMessageType.Text, true, ct);
        var bytes = new byte[1024];
        var hello = await socket.ReceiveAsync(bytes, ct);
        Assert.Equal(code[2], JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, hello.Count)).GetProperty("proof").GetString());
        var call = Request("""{"action":"click","expected_page_version":"v1","ref":"e1"}""");
        var foreign = call with { Context = call.Context with { SessionId = "another" } };
        Assert.False((await tool.ExecuteAsync(foreign, ct)).Success);
        var action = tool.ExecuteAsync(call, ct);
        var frame = await socket.ReceiveAsync(bytes, ct);
        var command = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, frame.Count));
        Assert.Equal("v1", command.GetProperty("command").GetProperty("expectedPageVersion").GetString());
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id = command.GetProperty("id"), value = new { dispatched = true } }),
            WebSocketMessageType.Text, true, ct);
        Assert.True((await action).Success);
        Assert.True((await tool.ExecuteAsync(Request("""{"action":"stop"}"""), ct)).Success);
        Assert.False((await tool.ExecuteAsync(call, ct)).Success);
    }

    private sealed class ChromiumFactAttribute : FactAttribute
    {
        public ChromiumFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PUDDING_EXTENSION_TEST_ROOT")))
                Skip = "Set PUDDING_EXTENSION_TEST_ROOT to the repository with Playwright Chromium installed.";
        }
    }

    // Only test stdio carries tool calls. The real endpoint exposes no test/agent HTTP API.
    [ChromiumFact, Trait("Category", "Live")]
    public async Task ChromiumSharesOnlyTheChosenTab()
    {
        await using var host = await BrowserBridgeTestHost.StartAsync(useKestrel: true);
        var tool = Resolve(host);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            ArgumentList = { "TestScripts/test-browser-extension.mjs" },
            WorkingDirectory = Environment.GetEnvironmentVariable("PUDDING_EXTENSION_TEST_ROOT")!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        })!;
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(ct) is { } args)
            {
                var result = await tool.ExecuteAsync(Request(args), ct);
                var response = result.Success ? result.Output : JsonSerializer.Serialize(new { error = result.Error });
                if (result.Success && response.Contains("\"pageVersion\"", StringComparison.Ordinal))
                {
                    // The Node driver checks inspect(raw). Re-serialization must also fit
                    // the 8 KiB inline context, including System.Text.Json escaping.
                    var envelope = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        status = "Ok", output = new[] { response }, truncated = false,
                        attempted = 1, started = 1, failed = 0
                    });
                    Assert.InRange(envelope.Length, 1, 8192);
                }
                await process.StandardInput.WriteLineAsync(response.AsMemory(), ct);
            }
            await process.WaitForExitAsync(ct);
            Assert.True(process.ExitCode == 0, await errors);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
