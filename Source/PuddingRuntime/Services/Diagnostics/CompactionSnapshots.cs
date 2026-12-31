using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Platform;

namespace PuddingRuntime.Services.Diagnostics;

/// <summary>Local, verbatim conversation snapshots. Kept outside the redacted diagnostic journal.</summary>
public sealed partial class CompactionDiagnosticJournal : ICompactionHandoffJournal, ICompactionSnapshotReader
{
    private readonly string _snapshots = Path.Combine(paths.DiagnosticsLogsRoot, "compaction-snapshots");
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
    private volatile bool _mayHavePendingInput = true;
    private const int MaxSnapshotBytes = 32 * 1024 * 1024;
    private static string Digest(params string[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

    internal sealed record SnapshotId(string WorkspaceId, string SessionId, string CompactionId)
    {
        internal string Key => Digest(WorkspaceId, SessionId, CompactionId);
    }

    private sealed record SnapshotLine(string Schema, string WorkspaceId, string SessionId,
        string CompactionId, string Kind, DateTimeOffset AtUtc, JsonElement Detail);

    public async Task<IReadOnlyList<CompactionSnapshotStage>> ReadAsync(
        string workspaceId, string sessionId, string compactionId, CancellationToken ct)
    {
        var trace = new SnapshotId(workspaceId, sessionId, compactionId);
        var file = new FileInfo(Path.Combine(_snapshots, trace.Key + ".jsonl"));
        if (!file.Exists) return [];
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Directory!.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();

        // Read a bounded prefix without holding the runtime's write lock. A concurrent
        // append is visible on refresh only after its terminating newline is durable.
        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length > MaxSnapshotBytes) throw new InvalidDataException();
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct);
        var stages = new List<CompactionSnapshotStage>();
        for (var offset = 0; offset < bytes.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var end = Array.IndexOf(bytes, (byte)'\n', offset);
            if (end < 0) break;
            var row = JsonSerializer.Deserialize<SnapshotLine>(bytes.AsSpan(offset, end - offset), Json);
            if (row is not { Schema: "pudding.compaction-snapshot/1", Kind.Length: > 0, Detail.ValueKind: JsonValueKind.Object }
                || row.WorkspaceId != workspaceId || row.SessionId != sessionId || row.CompactionId != compactionId)
                throw new InvalidDataException();
            stages.Add(new(row.Kind, row.AtUtc, row.Detail));
            offset = end + 1;
        }
        return stages;
    }

    // The input here is the budgeted runtime request. Preserve original conversation text,
    // including literal examples and tool output. Do not serialize authentication or provider config.
    internal static object Messages(IReadOnlyList<ChatMessage> messages) => messages.Select((m, index) => new
    {
        index, role = m.Role.ToString(), providerRole = (m.IsContextSummary ? ChatRole.User : m.Role).ToString(),
        m.IsContextSummary,
        content = m.ContentBeforeInjection ?? m.Content, m.ContentParts,
        m.ToolName, m.ToolCallId, m.ToolCalls, m.VisualArtifactIds, m.AudioArtifactIds,
        m.SourceMessageId, m.SourceTurnId,
        reasoningChars = m.ReasoningContent?.Length ?? 0,
        continuationItems = m.ContinuationState?.OutputItemsJson.Count ?? 0,
    });

    public Task RecordHandoffAsync(RequestCompactionCommand request, string? nextSessionId,
        string phase, string? errorCode) =>
        RecordAsync(new(request.WorkspaceId, request.ConversationId, request.CompactionId),
            errorCode is null ? "handoff" : phase == "session_handoff" ? "handoff_failed" : "request_failed",
            new { nextSessionId, phase, errorCode, request.TraceId }, nextSessionId);

    internal Task RecordAsync(SnapshotId trace, string kind, object detail, string? nextSessionId = null)
        => WithSnapshotLockAsync(kind, async () =>
        {
            Directory.CreateDirectory(_snapshots);
            await WriteRecordAsync(trace, kind, detail);
            if (!string.IsNullOrWhiteSpace(nextSessionId))
            {
                // Durable receipt for the first eligible model request, including across a Core restart.
                var pending = Path.Combine(_snapshots, $"{trace.Key}.{Digest(trace.WorkspaceId, nextSessionId)}.pending");
                await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(trace));
                _mayHavePendingInput = true;
            }
            TrimSnapshots(trace.Key);
        });

    internal Task FirstInputAsync(string workspaceId, string sessionId, string? invocationId,
        string? modelId, IReadOnlyList<ChatMessage> messages, IReadOnlyList<LlmToolDefinition> tools)
        => !_mayHavePendingInput ? Task.CompletedTask : WithSnapshotLockAsync("first_input", async () =>
        {
            if (!Directory.Exists(_snapshots))
            {
                _mayHavePendingInput = false;
                return;
            }
            var target = Digest(workspaceId, sessionId);
            foreach (var file in Directory.GetFiles(_snapshots, $"*.{target}.pending"))
            {
                // Claim before appending so an interrupted write cannot mislabel a later turn
                // as the first input. A damaged receipt must not block other pending cases.
                var claimed = Path.ChangeExtension(file, ".claimed");
                try
                {
                    File.Move(file, claimed);
                    var trace = JsonSerializer.Deserialize<SnapshotId>(await File.ReadAllTextAsync(claimed));
                    if (trace is not null && Path.GetFileName(file) == $"{trace.Key}.{target}.pending")
                        await WriteRecordAsync(trace, "first_input", new
                        {
                            nextSessionId = sessionId, invocationId, modelId,
                            messages = Messages(messages), tools,
                        });
                    File.Delete(claimed);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("[CompactionSnapshot] First input capture failed errorType={ErrorType}", ex.GetType().Name);
                }
            }
            _mayHavePendingInput = Directory.EnumerateFiles(_snapshots, "*.pending").Any();
        });

    private async Task WriteRecordAsync(SnapshotId trace, string kind, object detail)
    {
        var path = Path.Combine(_snapshots, trace.Key + ".jsonl");
        string Line(string stage, object payload) => JsonSerializer.Serialize(new
        {
            schema = "pudding.compaction-snapshot/1", atUtc = DateTimeOffset.UtcNow,
            trace.WorkspaceId, trace.SessionId, trace.CompactionId, kind = stage, detail = payload,
        }, Json) + "\n";
        var line = Line(kind, detail);
        var size = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (size + Encoding.UTF8.GetByteCount(line) > MaxSnapshotBytes - TerminalReserveBytes)
            line = Line("capture_limit", new { omittedKind = kind, limitBytes = MaxSnapshotBytes });
        if (size + Encoding.UTF8.GetByteCount(line) <= MaxSnapshotBytes)
            await File.AppendAllTextAsync(path, line);
    }

    private void TrimSnapshots(string current)
    {
        var root = new DirectoryInfo(_snapshots);
        var keep = MaxCases - 1;
        foreach (var file in root.GetFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            var key = Path.GetFileNameWithoutExtension(file.Name);
            if (key == current || key.Length != 64 || !key.All(char.IsAsciiHexDigit)) continue;
            if (file.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-7) && keep-- > 0) continue;
            foreach (var pending in root.GetFiles(key + ".*.pending")) pending.Delete();
            foreach (var claimed in root.GetFiles(key + ".*.claimed")) claimed.Delete();
            file.Delete();
        }
    }

    private async Task WithSnapshotLockAsync(string kind, Func<Task> action)
    {
        await _snapshotGate.WaitAsync();
        try { await action(); }
        catch (Exception ex)
        {
            logger.LogWarning("[CompactionSnapshot] Write failed kind={Kind} errorType={ErrorType}", kind, ex.GetType().Name);
        }
        finally { _snapshotGate.Release(); }
    }
}
