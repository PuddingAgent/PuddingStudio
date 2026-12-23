using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// 更新调用方 Agent 私有的 goal.md 文件。
/// 
/// 设计哲学：goal.md 是 Agent 给自己的便条，不是结构化 API。
/// 工具只做写入——Agent 全权负责内容组织和 Markdown 结构。
///
/// 三种模式：
///   - append：追加带时间戳的条目到文件末尾（日常笔记/决策日志）
///   - content_base64：Base64 编码的完整 goal.md 内容，完全覆盖文件（重新组织时使用）
///   - archive_trim：把旧「状态 20xx」段逐字归档到 memory/archives/goal-md/，重写 goal.md 仅保留最近 N 节
///
/// 文件路径：{DataRoot}/agents/{agentInstanceId}/goal.md
/// 回退路径：{DataRoot}/workspaces/{workspaceId}/goal.md
/// </summary>
[Tool(
    id: "goal_update",
    name: "Goal update",
    description: "向 Agent 私有的 goal.md 追加带时间戳的记录、通过 base64 编码内容整体覆盖，或用 archive_trim 归档旧「状态 20xx」段仅保留最近 N 节。",
    category: ToolCategory.Orchestration,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.None,
    CatalogPath = "任务与工作流/目标", ShortDescription = "写私有goal.md")]
public sealed partial class GoalUpdateTool : PuddingToolBase<GoalUpdateArgs>
{
    /// <summary>archive_trim 默认保留的最近「状态 20xx」节数。</summary>
    public const int DefaultKeepSections = 3;

    /// <summary>
    /// 严格 UTF-8：遇到无效字节抛 <see cref="DecoderFallbackException"/>，而不是静默替换成 U+FFFD。
    /// 静默替换会把上游的编码损坏包装成「写入成功」，是 2026-11-25 goal.md 被写坏 1747 处替换字符的直接放大器。
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// 写入用 UTF-8：不带 BOM。goal.md 约定禁 BOM，而 <see cref="Encoding.UTF8"/> 静态实例会写 BOM。
    /// </summary>
    private static readonly UTF8Encoding NoBomUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"状态\s*20\d{2}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Status20xxRegex();

    [GeneratedRegex(@"^\*\*状态\s*20\d{2}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex BoldStatus20xxRegex();

    private readonly PuddingDataPaths _paths;
    private readonly ILogger<GoalUpdateTool> _logger;

    public GoalUpdateTool(PuddingDataPaths paths, ILogger<GoalUpdateTool> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        GoalUpdateArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            var agentInstanceId = args.AgentInstanceId ?? context.AgentInstanceId ?? "";
            var workspaceId = args.WorkspaceId ?? context.WorkspaceId ?? "default";

            var hasContentBase64 = !string.IsNullOrWhiteSpace(args.ContentBase64);
            var hasAppend = !string.IsNullOrWhiteSpace(args.Append);

            if (args.ArchiveTrim)
            {
                if (hasContentBase64 || hasAppend)
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "archive_trim 不能与 append 或 content_base64 同时传入，请单独调用。"));
                }

                var keepSections = args.KeepSections ?? DefaultKeepSections;
                if (keepSections < 1)
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "keep_sections 必须 >= 1。"));
                }

                var trimResult = ArchiveTrimGoalFile(agentInstanceId, workspaceId, keepSections);
                return Task.FromResult(ToolExecutionResult.Ok(trimResult));
            }

            string? content = null;
            string mode;

            if (hasContentBase64)
            {
                try
                {
                    var raw = Convert.FromBase64String(args.ContentBase64!);
                    content = StrictUtf8.GetString(raw);
                    mode = "override";
                }
                catch (FormatException)
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "content_base64 解码失败：不是有效的 Base64 字符串。"));
                }
                catch (DecoderFallbackException)
                {
                    return Task.FromResult(ToolExecutionResult.Fail(
                        "content_base64 是合法 Base64，但解出的字节流不是有效 UTF-8（疑似传入了压缩流或二进制）。"
                        + "已拒绝写入，以免用替换字符污染 goal.md。"));
                }
            }
            else if (hasAppend)
            {
                var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                content = $"\n---\n\n**{timestamp}**\n\n{args.Append}";
                mode = "append";
            }
            else
            {
                return Task.FromResult(ToolExecutionResult.Fail(
                    "至少需要 append、content_base64 或 archive_trim=true 之一。"
                    + "append=\"内容\" 追加到文件末尾；content_base64=\"...\" 完全覆盖文件；archive_trim=true 归档旧「状态 20xx」段。"));
            }

            // 守卫：U+FFFD 替换字符是编码损坏的痕迹。写进 goal.md 只会把损坏变成「看起来正常的坏文件」，
            // 而调用方仍收到成功回执。2026-11-25 事故即此形态，故此处 fail-closed。
            var (fffdCount, fffdFirstIndex) = CountReplacementChars(content!);
            if (fffdCount > 0)
            {
                return Task.FromResult(ToolExecutionResult.Fail(
                    $"内容含 {fffdCount} 处 U+FFFD 替换字符（首个位于第 {fffdFirstIndex} 个字符），"
                    + "通常是上游编码损坏的痕迹。已拒绝写入以免污染 goal.md，请重新生成内容。"));
            }

            var result = WriteGoalFile(mode, content!, agentInstanceId, workspaceId);
            return Task.FromResult(ToolExecutionResult.Ok(result));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolExecutionResult.Fail(ex.Message));
        }
    }

    private string WriteGoalFile(string mode, string content, string agentInstanceId, string workspaceId)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var (filePath, isAgentPath, pathLabel, _, _) = ResolveGoalTarget(agentInstanceId, workspaceId, ensureDir: true);

        try
        {
            // append 必须**严格解码**旧内容：宽松的 File.ReadAllText 会把旧文件里的非法字节
            // 永久替换成 U+FFFD 再整文件写回——一次 append 就把损坏固化下来
            // （2026-11-25 隔离实验：原文件 0xFF → 落盘 EF BF BD，工具仍报成功）。
            // 失败时抛错并保留原字节；用户仍可用 content_base64（override）显式修复。
            var existing = "";
            if (File.Exists(filePath))
            {
                if (mode == "append")
                {
                    existing = StrictUtf8Text.ReadAllText(filePath);
                }
                else
                {
                    // override 是修复损坏文件的**唯一出路**：旧内容只用于回执里的 old_size，
                    // 解码失败不得阻断覆盖，否则这份文件再也没法用本工具救回来。
                    try { existing = StrictUtf8Text.ReadAllText(filePath); }
                    catch (DecoderFallbackException) { existing = ""; }
                }
            }

            string newContent = mode == "append"
                ? existing.TrimEnd() + content + "\n"
                : content;

            WriteAtomicVerifiedUtf8(filePath, newContent);

            _logger.LogInformation(
                "[GoalUpdate] {Mode} {Path} size={Size}",
                mode, pathLabel, newContent.Length);

            var oldSize = string.IsNullOrEmpty(existing) ? 0 : existing.Length;
            var oldLineCount = string.IsNullOrEmpty(existing) ? 0 : existing.Split('\n').Length;
            var newLineCount = newContent.Split('\n').Length;

            // 写入后检查文件大小是否超过告警阈值（32 KB）
            var newSize = newContent.Length;
            var sizeWarning = BuildSizeWarningIfNeeded(pathLabel, newSize);

            return JsonSerializer.Serialize(new
            {
                status = "ok",
                mode,
                path = pathLabel,
                agent_instance_id = isAgentPath ? agentInstanceId : null,
                workspace_id = isAgentPath ? null : workspaceId,
                change = new
                {
                    old_size = oldSize,
                    new_size = newSize,
                    bytes_changed = Math.Abs(newSize - oldSize),
                    old_lines = oldLineCount,
                    new_lines = newLineCount,
                    lines_changed = newLineCount - oldLineCount,
                },
                timestamp,
                size_warning = sizeWarning,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GoalUpdate] Failed to update goal.md");
            // 必须让调用方看到失败：此前这里返回 {"status":"error"} 但外层仍包装成 Success=true，
            // 等于写失败也回「成功」，与本次事故同一类静默。
            throw;
        }
    }

    private string ArchiveTrimGoalFile(string agentInstanceId, string workspaceId, int keepSections)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamp = now.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var (filePath, isAgentPath, pathLabel, archiveDir, relativeArchiveRoot) =
            ResolveGoalTarget(agentInstanceId, workspaceId, ensureDir: false);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"goal.md 不存在，无法执行 archive_trim：{pathLabel}", filePath);
        }

        // 先测原文件真实字节与 SHA-256，再严格解码，任何编码异常 fail-closed 不动原文件
        var sourceBytes = File.ReadAllBytes(filePath);
        var sourceSha256 = GoalArchiveLedger.ComputeSha256Hex(sourceBytes);
        var existing = StrictUtf8Text.ReadAllText(filePath);

        var (fffdCount, fffdFirstIndex) = CountReplacementChars(existing);
        if (fffdCount > 0)
        {
            throw new InvalidOperationException(
                $"现有 goal.md 含 {fffdCount} 处 U+FFFD 替换字符（首个位于第 {fffdFirstIndex} 个字符），"
                + "已拒绝 archive_trim 以免固化损坏，请先用 content_base64 修复。");
        }

        var sections = FindStatusSections(existing);
        if (sections.Count <= keepSections)
        {
            return JsonSerializer.Serialize(new
            {
                status = "ok",
                mode = "archive_trim",
                trimmed = false,
                path = pathLabel,
                agent_instance_id = isAgentPath ? agentInstanceId : null,
                workspace_id = isAgentPath ? null : workspaceId,
                sections_total = sections.Count,
                sections_archived = 0,
                sections_kept = sections.Count,
                source_sha256 = sourceSha256,
                message = $"当前仅有 {sections.Count} 个「状态 20xx」段，未超过保留上限 {keepSections}，无需归档裁剪。",
                timestamp,
            });
        }

        var archiveCount = sections.Count - keepSections;
        var archivedSections = sections.Take(archiveCount).ToList();

        // 若待归档各段连续，直接取原文件单一逐字切片；否则按出现顺序拼接各段逐字正文
        string archivedBody;
        var isContiguous = true;
        for (var i = 0; i < archivedSections.Count - 1; i++)
        {
            if (archivedSections[i].EndOffset != archivedSections[i + 1].StartOffset)
            {
                isContiguous = false;
                break;
            }
        }

        if (isContiguous)
        {
            var sliceStart = archivedSections[0].StartOffset;
            var sliceEnd = archivedSections[^1].EndOffset;
            archivedBody = existing[sliceStart..sliceEnd];
        }
        else
        {
            var archivedSb = new StringBuilder();
            foreach (var sec in archivedSections)
            {
                archivedSb.Append(existing.AsSpan(sec.StartOffset, sec.EndOffset - sec.StartOffset));
            }

            archivedBody = archivedSb.ToString();
        }

        // 重组裁剪后的 goal.md：保留所有非归档区间（文件头、非状态段、最近 keepSections 个状态段、尾部固定段）
        var keptSb = new StringBuilder(existing.Length - archivedBody.Length);
        var cursor = 0;
        foreach (var sec in archivedSections)
        {
            if (sec.StartOffset > cursor)
                keptSb.Append(existing.AsSpan(cursor, sec.StartOffset - cursor));
            cursor = sec.EndOffset;
        }

        if (cursor < existing.Length)
            keptSb.Append(existing.AsSpan(cursor));

        var newContent = keptSb.ToString();

        // 先落盘并回读校验归档段 + 写 append-only 账本，再原子重写 goal.md（失败绝不丢失原内容）
        var archive = GoalArchiveLedger.WriteSegmentArchive(
            sourceFilePath: filePath,
            sourceBytes: sourceBytes.LongLength,
            sourceSha256: sourceSha256,
            segmentBody: archivedBody,
            sectionsArchived: archiveCount,
            sectionsKept: keepSections,
            archiveDirectory: archiveDir,
            relativeArchiveRoot: relativeArchiveRoot,
            now: now);

        WriteAtomicVerifiedUtf8(filePath, newContent);

        _logger.LogInformation(
            "[GoalUpdate] archive_trim {Path} archived={Archived} kept={Kept} archiveFile={Archive} oldSize={OldSize} newSize={NewSize}",
            pathLabel, archiveCount, keepSections, archive.RelativePath, existing.Length, newContent.Length);

        var oldSize = existing.Length;
        var newSize = newContent.Length;
        var oldLineCount = existing.Split('\n').Length;
        var newLineCount = newContent.Split('\n').Length;
        var sizeWarning = BuildSizeWarningIfNeeded(pathLabel, newSize);

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            mode = "archive_trim",
            trimmed = true,
            path = pathLabel,
            agent_instance_id = isAgentPath ? agentInstanceId : null,
            workspace_id = isAgentPath ? null : workspaceId,
            archive_path = archive.RelativePath,
            archive_sha256 = archive.ArchiveFileSha256,
            segment_sha256 = archive.SegmentSha256,
            source_sha256 = sourceSha256,
            ledger_path = archive.LedgerRelativePath,
            sections_total = sections.Count,
            sections_archived = archiveCount,
            sections_kept = keepSections,
            change = new
            {
                old_size = oldSize,
                new_size = newSize,
                bytes_changed = Math.Abs(newSize - oldSize),
                old_lines = oldLineCount,
                new_lines = newLineCount,
                lines_changed = newLineCount - oldLineCount,
            },
            timestamp,
            size_warning = sizeWarning,
        });
    }

    /// <summary>
    /// 在 Markdown 文本中查找所有「状态 20xx」历史段的精确字符区间（忽略围栏代码块内部）。
    /// 每个段从其标题行起始，到下一个同级/更高级标题、下一个「状态 20xx」段起始或文件末尾结束。
    /// </summary>
    internal static IReadOnlyList<StatusSectionSpan> FindStatusSections(string text)
    {
        var results = new List<StatusSectionSpan>();
        if (string.IsNullOrEmpty(text))
            return results;

        var inCodeFence = false;
        var currentStart = -1;
        var currentHeadingLevel = 0;
        var currentHeader = "";

        var pos = 0;
        while (pos < text.Length)
        {
            var lineStart = pos;
            var nl = text.IndexOf('\n', pos);
            var lineEnd = nl >= 0 ? nl + 1 : text.Length;
            var rawLine = text.AsSpan(lineStart, lineEnd - lineStart).TrimEnd("\r\n");
            var trimmedStart = rawLine.TrimStart();

            if (trimmedStart.StartsWith("```") || trimmedStart.StartsWith("~~~"))
            {
                inCodeFence = !inCodeFence;
                pos = lineEnd;
                continue;
            }

            if (!inCodeFence)
            {
                var headingLevel = GetMarkdownHeadingLevel(trimmedStart);
                var isStatusHeading = headingLevel > 0
                    && Status20xxRegex().IsMatch(trimmedStart[(headingLevel + 1)..]);
                var isBoldStatusHeader = headingLevel == 0
                    && BoldStatus20xxRegex().IsMatch(trimmedStart);
                var isStatusStart = isStatusHeading || isBoldStatusHeader;

                if (currentStart >= 0)
                {
                    var closesCurrent = isStatusStart
                        || (currentHeadingLevel > 0
                            ? (headingLevel > 0 && headingLevel <= currentHeadingLevel)
                            : headingLevel > 0);
                    if (closesCurrent)
                    {
                        results.Add(new StatusSectionSpan(currentStart, lineStart, currentHeader));
                        currentStart = -1;
                        currentHeadingLevel = 0;
                        currentHeader = "";
                    }
                }

                if (isStatusStart)
                {
                    currentStart = lineStart;
                    currentHeadingLevel = headingLevel;
                    currentHeader = rawLine.Trim().ToString();
                }
            }

            pos = lineEnd;
        }

        if (currentStart >= 0)
        {
            results.Add(new StatusSectionSpan(currentStart, text.Length, currentHeader));
        }

        return results;
    }

    private static int GetMarkdownHeadingLevel(ReadOnlySpan<char> trimmedStart)
    {
        var hashes = 0;
        while (hashes < trimmedStart.Length && hashes < 6 && trimmedStart[hashes] == '#')
            hashes++;

        if (hashes == 0 || hashes >= trimmedStart.Length)
            return 0;

        return trimmedStart[hashes] is ' ' or '\t' ? hashes : 0;
    }

    private (string FilePath, bool IsAgentPath, string PathLabel, string ArchiveDir, string RelativeArchiveRoot)
        ResolveGoalTarget(string agentInstanceId, string workspaceId, bool ensureDir)
    {
        if (!string.IsNullOrWhiteSpace(agentInstanceId))
        {
            var dir = _paths.AgentInstanceRoot(agentInstanceId);
            if (ensureDir) Directory.CreateDirectory(dir);
            return (
                Path.Combine(dir, "goal.md"),
                true,
                $"agents/{agentInstanceId}/goal.md",
                Path.Combine(_paths.AgentInstanceMemoryRoot(agentInstanceId), "archives", "goal-md"),
                $"agents/{agentInstanceId}/memory/archives/goal-md");
        }

        var wsDir = Path.Combine(_paths.WorkspacesRoot, workspaceId);
        if (ensureDir) Directory.CreateDirectory(wsDir);
        return (
            Path.Combine(wsDir, "goal.md"),
            false,
            $"workspaces/{workspaceId}/goal.md",
            Path.Combine(wsDir, "memory", "archives", "goal-md"),
            $"workspaces/{workspaceId}/memory/archives/goal-md");
    }

    private static void WriteAtomicVerifiedUtf8(string filePath, string newContent)
    {
        // 原子写 + 写后自检：先落 .tmp、按字节读回比对、一致才 Move。
        // 「写盘工具的回显不是验收证据」——日志里的 size 是字符数，与磁盘字节数无关。
        var tmpPath = filePath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        var expectedBytes = NoBomUtf8.GetBytes(newContent);
        File.WriteAllBytes(tmpPath, expectedBytes);

        var readBackBytes = File.ReadAllBytes(tmpPath);
        if (!readBackBytes.AsSpan().SequenceEqual(expectedBytes))
        {
            try { File.Delete(tmpPath); } catch { /* 清理失败不掩盖主错误 */ }
            throw new InvalidOperationException(
                $"写入自检失败：期望 {expectedBytes.Length} 字节，回读 {readBackBytes.Length} 字节，已放弃写入。");
        }

        File.Move(tmpPath, filePath, overwrite: true);
    }

    private static (int Count, int FirstIndex) CountReplacementChars(string text)
    {
        var count = 0;
        var firstIndex = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\uFFFD') continue;
            count++;
            if (firstIndex < 0) firstIndex = i;
        }

        return (count, firstIndex);
    }

    private string? BuildSizeWarningIfNeeded(string pathLabel, int newSize)
    {
        if (newSize <= GoalReadTool.WarnLimitBytes)
            return null;

        var sizeKB = newSize / 1024.0;
        var warning = $"goal.md 已达 {sizeKB:F1} KB（建议上限 {GoalReadTool.WarnLimitBytes / 1024} KB），请尽快用 content_base64 覆盖整理或 archive_trim=true 归档旧段，将历史归档到 memory/ 或记忆库。";
        _logger.LogWarning("[GoalUpdate] goal.md size warning path={Path} size={Size} limit={Limit}",
            pathLabel, newSize, GoalReadTool.WarnLimitBytes);
        return warning;
    }
}

internal sealed record StatusSectionSpan(int StartOffset, int EndOffset, string Header);

public sealed record GoalUpdateArgs
{
    [ToolParam("追加到 goal.md 末尾的内容（自动添加时间戳）。用于日常笔记、决策记录。")]
    public string? Append { get; init; }

    [ToolParam("Base64 编码的完整 goal.md 内容。用于完全重写文件（重新组织时使用）。")]
    public string? ContentBase64 { get; init; }

    [ToolParam("设为 true 时把较旧的「状态 20xx」历史段逐字归档到 memory/archives/goal-md/，并重写 goal.md 仅保留最近 keep_sections 节。")]
    public bool ArchiveTrim { get; init; }

    [ToolParam("与 archive_trim=true 配合使用：保留最近多少个「状态 20xx」段（默认 3，最小 1）。")]
    public int? KeepSections { get; init; }

    [ToolParam("Agent 实例 ID（可选，默认当前 Agent 实例）")]
    public string? AgentInstanceId { get; init; }

    [ToolParam("工作区 ID（可选，默认 'default'）")]
    public string? WorkspaceId { get; init; }
}
