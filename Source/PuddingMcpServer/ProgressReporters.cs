using System.Text.Json;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer;

/// <summary>Publishes notifications/progress for the current tool call to the session's SSE subscribers.</summary>
internal sealed class SessionProgressReporter : IMcpProgressReporter
{
    private readonly McpSession? _session;
    private readonly JsonElement? _progressToken;

    public SessionProgressReporter(McpSession? session, JsonElement? progressToken)
    {
        _session = session;
        _progressToken = progressToken;
    }

    public Task ReportAsync(double progress, double? total, string? message = null, CancellationToken cancellationToken = default)
    {
        if (_session is null || _progressToken is null)
        {
            return Task.CompletedTask;
        }

        var parameters = new Dictionary<string, object?>
        {
            ["progressToken"] = _progressToken.Value,
            ["progress"] = progress
        };

        if (total is not null)
        {
            parameters["total"] = total.Value;
        }

        if (!string.IsNullOrEmpty(message))
        {
            parameters["message"] = message;
        }

        var notification = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/progress",
            ["params"] = parameters
        };

        _session.Publish(JsonSerializer.Serialize(notification));
        return Task.CompletedTask;
    }
}

internal sealed class NullProgressReporter : IMcpProgressReporter
{
    public static NullProgressReporter Instance { get; } = new();

    public Task ReportAsync(double progress, double? total, string? message = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
