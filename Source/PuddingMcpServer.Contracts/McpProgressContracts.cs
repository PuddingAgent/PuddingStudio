namespace PuddingMcpServer.Contracts;

/// <summary>Reports progress for the current tool invocation (delivered to the client as notifications/progress).</summary>
public interface IMcpProgressReporter
{
    Task ReportAsync(double progress, double? total, string? message = null, CancellationToken cancellationToken = default);
}
