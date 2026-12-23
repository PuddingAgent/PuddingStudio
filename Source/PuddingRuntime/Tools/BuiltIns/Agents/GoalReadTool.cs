using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingCode.Goals;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// 读取调用方 Agent 私有的 goal.md 文件内容。
/// goal.md 是 Agent 主动心跳系统的目标载体，驱动每次心跳的思考方向。
/// 
/// 文件路径：{DataRoot}/agents/{agentInstanceId}/goal.md
/// 回退路径：{DataRoot}/workspaces/{workspaceId}/goal.md（当 agent_instance_id 未提供时）
/// </summary>
[Tool(
    id: "goal_read",
    name: "Goal read",
    description: "读私有 goal.md 与当前 GoalRun，心跳开始时核对目标。长附注默认摘录，full=true 读原文（超过 16KB 取尾部）。未设置返回 not_found。",
    category: ToolCategory.Orchestration,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    CatalogPath = "任务与工作流/目标", ShortDescription = "读私有goal.md")]
public sealed class GoalReadTool : PuddingToolBase<GoalReadArgs, GoalReadResult>
{
    /// <summary>goal.md 读取上限字节数（16 KB）。超过此上限只返回尾部内容。</summary>
    public const int ReadLimitBytes = 16 * 1024;

    /// <summary>goal.md 写入后告警阈值字节数（32 KB）。</summary>
    public const int WarnLimitBytes = 32 * 1024;

    private readonly PuddingDataPaths _paths;
    private readonly ILogger<GoalReadTool> _logger;
    private readonly IServiceScopeFactory? _scopeFactory;

    public GoalReadTool(
        PuddingDataPaths paths,
        ILogger<GoalReadTool> logger,
        IServiceScopeFactory? scopeFactory = null)
    {
        _paths = paths;
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    protected override async Task<GoalReadResult> ExecuteCoreAsync(
        GoalReadArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var agentInstanceId = context.AgentInstanceId ?? "";
        var workspaceId = context.WorkspaceId ?? "default";
        var note = ReadGoalFile(agentInstanceId, workspaceId);

        // 结构化 GoalRun 是状态的事实来源；goal.md 只是附注。
        // 取不到（未接线 / 无会话身份 / 无活动 Goal）时原样返回附注，不编造状态。
        var conversationId = context.ExecutionIdentity?.ConversationId;
        if (_scopeFactory is null || string.IsNullOrWhiteSpace(conversationId))
            return note;

        try
        {
            // 本工具是 Singleton，而 IGoalQueryService 是 Scoped：直接注入会在 DI 校验
            // （ValidateOnBuild）时抛「Cannot consume scoped service from singleton」并把宿主打死。
            // 因此只在读快照这一次调用内开一个作用域。
            using var scope = _scopeFactory.CreateScope();
            var goalQuery = scope.ServiceProvider.GetService<IGoalQueryService>();
            if (goalQuery is null)
                return note;

            var snapshot = await goalQuery.GetActiveAsync(workspaceId, conversationId, ct);
            if (snapshot is null)
                return note;

            return note with
            {
                GoalRun = FormatGoalRun(snapshot),
                GoalRunId = snapshot.GoalRunId,
                Phase = snapshot.Phase.ToString(),
                IterationsStarted = snapshot.IterationsStarted,
                MaxIterations = snapshot.MaxIterations,
                AggregateVersion = snapshot.AggregateVersion,
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[GoalRead] Failed to read goal run snapshot workspace={Workspace} conversation={Conversation}",
                workspaceId,
                conversationId);
            return note;
        }
    }

    /// <summary>
    /// 把 GoalRun 快照渲染成一段给模型看的文本。
    /// 必须把「谁是事实来源」写在第一行：当日已经出现过按 goal.md 里的过期条目做规划的事故。
    /// </summary>
    internal static string FormatGoalRun(GoalSnapshot snapshot)
    {
        var blocker = string.IsNullOrWhiteSpace(snapshot.BlockedMessage)
            ? (string.IsNullOrWhiteSpace(snapshot.BlockedCode) ? "-" : snapshot.BlockedCode)
            : $"{snapshot.BlockedCode}: {snapshot.BlockedMessage}";
        var next = string.IsNullOrWhiteSpace(snapshot.LastNextAction) ? "-" : snapshot.LastNextAction;
        return $"[goal_run · 权威] id={snapshot.GoalRunId} phase={snapshot.Phase} "
            + $"轮次={snapshot.IterationsStarted}/{snapshot.MaxIterations} "
            + $"revision={snapshot.AggregateVersion} blocker={blocker} next={next}\n"
            + "（goal.md 内容是人类可读附注，不是事实来源；状态、轮次、阻塞以上一行为准。）\n\n";
    }

    private GoalReadResult ReadGoalFile(string agentInstanceId, string workspaceId)
    {
        // 优先使用 Agent 私有路径
        if (!string.IsNullOrWhiteSpace(agentInstanceId))
        {
            var agentGoalPath = Path.Combine(_paths.AgentInstanceRoot(agentInstanceId), "goal.md");
            if (File.Exists(agentGoalPath))
            {
                try
                {
                    var archiveDir = Path.Combine(_paths.AgentInstanceMemoryRoot(agentInstanceId), "archives", "goal-md");
                    var archiveRelativeRoot = $"agents/{agentInstanceId}/memory/archives/goal-md";
                    var read = ReadWithSizeLimitAndArchive(agentGoalPath, archiveDir, archiveRelativeRoot, _logger);
                    _logger.LogDebug(
                        "[GoalRead] Read agent goal.md agent={Agent} size={Size} truncated={Truncated} archived={Archived}",
                        agentInstanceId, read.Content.Length, read.Truncated, read.Snapshot is not null);
                    return new GoalReadResult
                    {
                        Status = "ok",
                        AgentInstanceId = agentInstanceId,
                        Path = "agents/" + agentInstanceId + "/goal.md",
                        Content = read.Content,
                        Truncated = read.Truncated,
                        ArchivePath = read.Snapshot?.RelativePath,
                        ArchiveSha256 = read.Snapshot?.Sha256,
                    };
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[GoalRead] Failed to read agent goal.md agent={Agent}", agentInstanceId);
                    return new GoalReadResult
                    {
                        Status = "error",
                        Message = ex.Message,
                        AgentInstanceId = agentInstanceId,
                    };
                }
            }
        }

        // 回退：workspace 路径
        var wsGoalPath = Path.Combine(_paths.WorkspacesRoot, workspaceId, "goal.md");
        if (!File.Exists(wsGoalPath))
        {
            return new GoalReadResult
            {
                Status = "not_found",
                Message = "当前没有设置目标，请先设置一个目标。如果不需要目标，可以忽略此提醒。\n" +
                    $"目标文件路径: {_paths.AgentInstanceRoot(agentInstanceId)}\\goal.md",
                AgentInstanceId = agentInstanceId,
                WorkspaceId = workspaceId,
            };
        }

        try
        {
            var archiveDir = Path.Combine(_paths.WorkspaceRoot(workspaceId), "memory", "archives", "goal-md");
            var archiveRelativeRoot = $"workspaces/{workspaceId}/memory/archives/goal-md";
            var read = ReadWithSizeLimitAndArchive(wsGoalPath, archiveDir, archiveRelativeRoot, _logger);
            _logger.LogDebug(
                "[GoalRead] Read workspace goal.md workspace={Workspace} size={Size} truncated={Truncated} archived={Archived}",
                workspaceId, read.Content.Length, read.Truncated, read.Snapshot is not null);
            return new GoalReadResult
            {
                Status = "ok",
                WorkspaceId = workspaceId,
                Path = "workspaces/" + workspaceId + "/goal.md",
                Content = read.Content,
                Truncated = read.Truncated,
                ArchivePath = read.Snapshot?.RelativePath,
                ArchiveSha256 = read.Snapshot?.Sha256,
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GoalRead] Failed to read goal.md workspace={Workspace}", workspaceId);
            return new GoalReadResult
            {
                Status = "error",
                Message = ex.Message,
                WorkspaceId = workspaceId,
            };
        }
    }

    /// <summary>
    /// 读取文件，若超过 ReadLimitBytes 则只返回尾部内容并在前方附加告警头。
    /// 截断点尽量落在换行边界，不破坏 UTF-8 多字节序列。
    /// </summary>
    internal static (string Content, bool Truncated) ReadWithSizeLimit(string filePath)
    {
        var result = ReadWithSizeLimitAndArchive(filePath, archiveDirectory: null, relativeArchiveRoot: null, logger: null);
        return (result.Content, result.Truncated);
    }

    /// <summary>
    /// 读取文件；超过 ReadLimitBytes 时，如提供了 <paramref name="archiveDirectory"/>，
    /// 先向 <c>memory/archives/goal-md/</c> 做带时间戳的逐位快照并 append-only 记账（含 SHA-256），
    /// 再返回尾部内容与可直接复制的 <c>goal_update</c> 指引。
    /// 小于等于 ReadLimitBytes 的文件不触发归档。
    /// </summary>
    internal static GoalReadContentResult ReadWithSizeLimitAndArchive(
        string filePath,
        string? archiveDirectory,
        string? relativeArchiveRoot,
        ILogger? logger,
        DateTimeOffset? now = null)
    {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length <= ReadLimitBytes)
        {
            return new GoalReadContentResult(File.ReadAllText(filePath, Encoding.UTF8), false, null);
        }

        // 一次读取原文件全部字节，保证快照字节、SHA-256、总字节数与截断尾部同源一致。
        var rawBytes = ReadAllBytesShared(filePath);
        var totalBytes = rawBytes.LongLength;
        if (totalBytes <= ReadLimitBytes)
        {
            return new GoalReadContentResult(DecodeUtf8StripBom(rawBytes), false, null);
        }

        GoalArchiveSnapshotResult? snapshot = null;
        string? snapshotError = null;
        if (!string.IsNullOrWhiteSpace(archiveDirectory))
        {
            try
            {
                snapshot = GoalArchiveLedger.EnsureBitExactSnapshot(
                    filePath,
                    rawBytes,
                    archiveDirectory,
                    string.IsNullOrWhiteSpace(relativeArchiveRoot)
                        ? GoalArchiveLedger.DefaultRelativeArchiveRoot
                        : relativeArchiveRoot,
                    now);
            }
            catch (Exception ex)
            {
                snapshotError = ex.Message;
                logger?.LogWarning(
                    ex,
                    "[GoalRead] Failed to auto-archive oversized goal.md path={Path} archiveDir={ArchiveDir}",
                    filePath,
                    archiveDirectory);
            }
        }

        // 读取尾部 ReadLimitBytes 字节
        var tailOffset = rawBytes.Length - ReadLimitBytes;
        var start = tailOffset;

        // 跳过起始位置可能的残缺 UTF-8 字节（多字节字符的续字节以 10xxxxxx 开头）
        while (start < rawBytes.Length && (rawBytes[start] & 0xC0) == 0x80)
            start++;

        var tailContent = Encoding.UTF8.GetString(rawBytes, start, rawBytes.Length - start);

        // 尽量在第一个换行符之后开始，保留完整行
        var newlineIdx = tailContent.IndexOf('\n');
        if (newlineIdx >= 0 && newlineIdx < tailContent.Length - 1)
            tailContent = tailContent[(newlineIdx + 1)..];

        var warning = BuildOversizedWarning(totalBytes, snapshot, snapshotError);
        return new GoalReadContentResult(warning + tailContent, true, snapshot);
    }

    internal static string BuildOversizedWarning(
        long totalBytes,
        GoalArchiveSnapshotResult? snapshot,
        string? snapshotError)
    {
        var totalKB = totalBytes / 1024.0;
        var sb = new StringBuilder();
        sb.Append($"[goal.md 共 {totalKB:F1} KB，超过读取上限 {ReadLimitBytes / 1024.0:F0} KB，以下为文件最近内容。");
        if (snapshot is not null)
        {
            sb.Append($"已自动逐位快照至 {snapshot.RelativePath}（SHA256: {snapshot.Sha256}，账本: {snapshot.LedgerRelativePath}）。");
        }
        else if (!string.IsNullOrWhiteSpace(snapshotError))
        {
            sb.Append($"自动快照失败（{snapshotError}），请先手动备份。");
        }

        sb.Append("建议整理或归档历史内容到 memory/ 或记忆库，并用 goal_update 覆盖或裁剪写回");
        sb.Append("（如当前未加载 goal_update，请先调用 search_tools(query=\"goal_update\") 加载）。");
        sb.Append("可直接复制调用：");
        sb.Append("裁剪旧段 goal_update(archive_trim=true, keep_sections=3)；");
        sb.Append("覆盖写回 goal_update(content_base64=\"<UTF-8 内容的 Base64>\")；");
        sb.Append("追加模式传 append，如 goal_update(append=\"<新增记录>\")（三者至少传其一）。]\n\n");
        return sb.ToString();
    }

    private static byte[] ReadAllBytesShared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, int.MaxValue) : 0);
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string DecodeUtf8StripBom(byte[] bytes)
    {
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }
}

internal sealed record GoalReadContentResult(
    string Content,
    bool Truncated,
    GoalArchiveSnapshotResult? Snapshot);

internal sealed record GoalArchiveSnapshotResult(
    string FileName,
    string FullPath,
    string RelativePath,
    long Bytes,
    string Sha256,
    string LedgerRelativePath,
    bool ReusedExisting);

internal sealed record GoalArchiveSegmentResult(
    string FileName,
    string FullPath,
    string RelativePath,
    long ArchiveFileBytes,
    string ArchiveFileSha256,
    long SegmentBytes,
    string SegmentSha256,
    long SourceBytes,
    string SourceSha256,
    string LedgerRelativePath);

/// <summary>
/// <c>goal.md</c> 归档存储与 append-only SHA-256 账本。
/// <para>
/// 落点位于各 Agent/工作区的 <c>memory/archives/goal-md/</c>：
/// - 全量快照：<c>{yyyyMMdd-HHmmss}-goal.md</c>，与源文件逐字节一致（不改 BOM、不改换行）。
/// - 历史段归档：<c>{yyyyMMdd-HHmmss}-goal-segment.md</c>，带 UTF-8 元数据头（记录来源/源文件 SHA-256/本段 SHA-256）+ 逐字正文。
/// - 账本：<c>ledger.jsonl</c>，只追加不覆写，记录每次快照/段归档的实测字节数与 SHA-256。
/// </para>
/// <para>
/// 不改动仓库 <c>.pudding/memory/archives/goal-md/INDEX.md</c> 与三处副本一致记账规则。
/// </para>
/// </summary>
internal static class GoalArchiveLedger
{
    internal const string DefaultRelativeArchiveRoot = "memory/archives/goal-md";
    internal const string LedgerFileName = "ledger.jsonl";

    private static readonly object ArchiveLock = new();
    private static readonly UTF8Encoding NoBomUtf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexString(SHA256.HashData(bytes));

    internal static GoalArchiveSnapshotResult EnsureBitExactSnapshot(
        string sourceFilePath,
        byte[] rawBytes,
        string archiveDirectory,
        string relativeArchiveRoot,
        DateTimeOffset? now = null)
    {
        var sha256 = ComputeSha256Hex(rawBytes);
        var timestamp = now ?? DateTimeOffset.UtcNow;
        var normalizedRoot = relativeArchiveRoot.TrimEnd('/');
        var ledgerRelativePath = $"{normalizedRoot}/{LedgerFileName}";

        lock (ArchiveLock)
        {
            Directory.CreateDirectory(archiveDirectory);
            var ledgerPath = Path.Combine(archiveDirectory, LedgerFileName);

            // 若账本中已有同 SHA-256 的全量快照且磁盘文件实测逐位一致，则直接复用，避免心跳高频读取制造重复大文件。
            if (TryFindVerifiedSnapshot(archiveDirectory, ledgerPath, sha256, rawBytes.LongLength) is { } existing)
            {
                return new GoalArchiveSnapshotResult(
                    FileName: existing.FileName,
                    FullPath: existing.FullPath,
                    RelativePath: $"{normalizedRoot}/{existing.FileName}",
                    Bytes: rawBytes.LongLength,
                    Sha256: sha256,
                    LedgerRelativePath: ledgerRelativePath,
                    ReusedExisting: true);
            }

            var stamp = timestamp.ToString("yyyyMMdd-HHmmss");
            var (fileName, targetPath) = WriteAppendOnlyVerifiedFile(
                archiveDirectory,
                baseName: $"{stamp}-goal",
                extension: ".md",
                expectedBytes: rawBytes,
                expectedSha256: sha256);

            var entryJson = JsonSerializer.Serialize(new
            {
                timestamp = timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                kind = "snapshot",
                file = fileName,
                bytes = rawBytes.LongLength,
                sha256,
                source_path = sourceFilePath,
            }, CompactJson);

            File.AppendAllText(ledgerPath, entryJson + "\n", NoBomUtf8);

            return new GoalArchiveSnapshotResult(
                FileName: fileName,
                FullPath: targetPath,
                RelativePath: $"{normalizedRoot}/{fileName}",
                Bytes: rawBytes.LongLength,
                Sha256: sha256,
                LedgerRelativePath: ledgerRelativePath,
                ReusedExisting: false);
        }
    }

    internal static GoalArchiveSegmentResult WriteSegmentArchive(
        string sourceFilePath,
        long sourceBytes,
        string sourceSha256,
        string segmentBody,
        int sectionsArchived,
        int sectionsKept,
        string archiveDirectory,
        string relativeArchiveRoot,
        DateTimeOffset? now = null)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        var stamp = timestamp.ToString("yyyyMMdd-HHmmss");
        var normalizedRoot = relativeArchiveRoot.TrimEnd('/');
        var ledgerRelativePath = $"{normalizedRoot}/{LedgerFileName}";

        var segmentBytes = NoBomUtf8.GetBytes(segmentBody);
        var segmentSha256 = ComputeSha256Hex(segmentBytes);

        // 遵循 .pudding/memory/archives/goal-md/*-goal-segment.md 的既有段归档元数据头约定
        var header =
            $"<!-- goal.md 历史段归档\n"
            + $"  来源: {sourceFilePath}\n"
            + $"  归档时间: {stamp}\n"
            + $"  源文件: {sourceBytes} B, SHA256 {sourceSha256}\n"
            + $"  本段: 字符 {segmentBody.Length}, 字节 {segmentBytes.Length}, SHA256 {segmentSha256}\n"
            + $"  说明: goal_update(archive_trim) 自动归档旧「状态 20xx」段（归档 {sectionsArchived} 节，保留最近 {sectionsKept} 节），逐字搬移未改写。\n"
            + $"-->\n";

        var fullArchiveText = header + segmentBody;
        var archiveFileBytes = NoBomUtf8.GetBytes(fullArchiveText);
        var archiveFileSha256 = ComputeSha256Hex(archiveFileBytes);

        lock (ArchiveLock)
        {
            Directory.CreateDirectory(archiveDirectory);
            var ledgerPath = Path.Combine(archiveDirectory, LedgerFileName);

            var (fileName, targetPath) = WriteAppendOnlyVerifiedFile(
                archiveDirectory,
                baseName: $"{stamp}-goal-segment",
                extension: ".md",
                expectedBytes: archiveFileBytes,
                expectedSha256: archiveFileSha256);

            var entryJson = JsonSerializer.Serialize(new
            {
                timestamp = timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                kind = "segment",
                file = fileName,
                bytes = archiveFileBytes.LongLength,
                sha256 = archiveFileSha256,
                segment_bytes = segmentBytes.LongLength,
                segment_sha256 = segmentSha256,
                source_bytes = sourceBytes,
                source_sha256 = sourceSha256,
                source_path = sourceFilePath,
                sections_archived = sectionsArchived,
                sections_kept = sectionsKept,
            }, CompactJson);

            File.AppendAllText(ledgerPath, entryJson + "\n", NoBomUtf8);

            return new GoalArchiveSegmentResult(
                FileName: fileName,
                FullPath: targetPath,
                RelativePath: $"{normalizedRoot}/{fileName}",
                ArchiveFileBytes: archiveFileBytes.LongLength,
                ArchiveFileSha256: archiveFileSha256,
                SegmentBytes: segmentBytes.LongLength,
                SegmentSha256: segmentSha256,
                SourceBytes: sourceBytes,
                SourceSha256: sourceSha256,
                LedgerRelativePath: ledgerRelativePath);
        }
    }

    private static (string FileName, string FullPath) WriteAppendOnlyVerifiedFile(
        string archiveDirectory,
        string baseName,
        string extension,
        byte[] expectedBytes,
        string expectedSha256)
    {
        var tmpPath = Path.Combine(archiveDirectory, $".tmp.{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(tmpPath, expectedBytes);
            var readBack = File.ReadAllBytes(tmpPath);
            if (readBack.Length != expectedBytes.Length
                || !readBack.AsSpan().SequenceEqual(expectedBytes)
                || !string.Equals(ComputeSha256Hex(readBack), expectedSha256, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"归档快照回读校验失败：期望 {expectedBytes.Length} 字节 (SHA256={expectedSha256})，回读 {readBack.Length} 字节。");
            }

            for (var suffix = 0; suffix < 1000; suffix++)
            {
                var fileName = suffix == 0
                    ? $"{baseName}{extension}"
                    : $"{baseName}-{suffix}{extension}";
                var targetPath = Path.Combine(archiveDirectory, fileName);
                if (File.Exists(targetPath))
                    continue;

                try
                {
                    File.Move(tmpPath, targetPath, overwrite: false);
                    return (fileName, targetPath);
                }
                catch (IOException) when (File.Exists(targetPath))
                {
                    // append-only：绝不覆盖既有归档文件，顺延后缀重试
                }
            }

            throw new IOException($"无法在 {archiveDirectory} 中为 {baseName}{extension} 分配唯一的归档文件名。");
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* 清理失败不掩盖主错误 */ }
            throw;
        }
    }

    private static (string FileName, string FullPath)? TryFindVerifiedSnapshot(
        string archiveDirectory,
        string ledgerPath,
        string sha256,
        long expectedLength)
    {
        if (!File.Exists(ledgerPath))
            return null;

        try
        {
            var lines = File.ReadAllLines(ledgerPath, Encoding.UTF8);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("kind", out var kindProp)
                    || !string.Equals(kindProp.GetString(), "snapshot", StringComparison.Ordinal))
                    continue;
                if (!root.TryGetProperty("sha256", out var shaProp)
                    || !string.Equals(shaProp.GetString(), sha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!root.TryGetProperty("file", out var fileProp))
                    continue;

                var fileName = fileProp.GetString();
                if (string.IsNullOrWhiteSpace(fileName)) continue;

                var fullPath = Path.Combine(archiveDirectory, fileName);
                if (!File.Exists(fullPath)) continue;

                var info = new FileInfo(fullPath);
                if (info.Length != expectedLength) continue;

                var actualSha = ComputeSha256Hex(File.ReadAllBytes(fullPath));
                if (string.Equals(actualSha, sha256, StringComparison.OrdinalIgnoreCase))
                    return (fileName, fullPath);
            }
        }
        catch
        {
            // 账本历史行若存在格式异常，忽略复用检查并重新写入一份干净的快照与新账本行
        }

        return null;
    }
}

public sealed record GoalReadArgs
{
    [ToolParam("默认 false 读目标摘要，明确要求完整原文时传 true")]
    [JsonPropertyName("full")]
    public bool Full { get; init; }
}

public sealed record GoalReadResult
{
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("agent_instance_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentInstanceId { get; init; }

    [JsonPropertyName("workspace_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceId { get; init; }

    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    [JsonPropertyName("content")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; init; }

    [JsonPropertyName("truncated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; init; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>结构化 GoalRun 渲染块；无活动 Goal 时为 null。</summary>
    [JsonPropertyName("goal_run")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GoalRun { get; init; }

    [JsonPropertyName("goal_run_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GoalRunId { get; init; }

    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; init; }

    [JsonPropertyName("iterations_started")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? IterationsStarted { get; init; }

    [JsonPropertyName("max_iterations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxIterations { get; init; }

    [JsonPropertyName("aggregate_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AggregateVersion { get; init; }

    /// <summary>超限（&gt;16KB）自动逐位快照的相对路径；未触发自动归档时为 null。</summary>
    [JsonPropertyName("archive_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArchivePath { get; init; }

    /// <summary>超限（&gt;16KB）自动逐位快照的实测 SHA-256；未触发自动归档时为 null。</summary>
    [JsonPropertyName("archive_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArchiveSha256 { get; init; }
}
