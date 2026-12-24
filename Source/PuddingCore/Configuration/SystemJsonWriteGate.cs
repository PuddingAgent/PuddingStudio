namespace PuddingCode.Configuration;

/// <summary>
/// Serializes system.json read-modify-write operations across services in this process.
/// Read the current file inside the callback and return its complete replacement text.
/// Parsing, validation and formatting belong to the caller. Never nest updates.
/// </summary>
public static class SystemJsonWriteGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly AsyncLocal<bool> InsideUpdate = new();

    public static async Task UpdateAsync(
        string path,
        Func<CancellationToken, Task<string>> readModifyAsync,
        CancellationToken ct = default)
    {
        if (InsideUpdate.Value)
            throw new InvalidOperationException("不能在 system.json 更新回调内再次调用更新。");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            InsideUpdate.Value = true;
            var content = await readModifyAsync(ct).ConfigureAwait(false);
            // Unique sibling, bounded Windows sharing retries and cleanup on failure.
            await AtomicFileWriter.WriteAsync(path, content, ct).ConfigureAwait(false);
        }
        finally
        {
            InsideUpdate.Value = false;
            Gate.Release();
        }
    }
}
