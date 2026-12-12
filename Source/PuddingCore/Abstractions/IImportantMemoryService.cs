namespace PuddingCode.Abstractions;

/// <summary>Selected pages in the current agent's library. Both identities are required.</summary>
public interface IImportantMemoryService
{
    public const int MaxLines = 100;
    public const int MaxChars = 1000;

    Task<string?> ReadAsync(string workspaceId, string agentInstanceId, CancellationToken ct = default);
    Task<ImportantMemoryWriteResult> WriteAsync(string workspaceId, string agentInstanceId, string content, CancellationToken ct = default);
}

public sealed record ImportantMemoryWriteResult
{
    public string? ChapterId { get; init; }
    public bool Success { get; init; }
    public int LineCount { get; init; }
    public int CharCount { get; init; }
    public int ByteCount { get; init; }
    public string? Error { get; init; }
}
