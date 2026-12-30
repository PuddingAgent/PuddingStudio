using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCode.Tools.Definitions;
using PuddingTools.TextPatch;
using static PuddingTools.TextPatch.TextReplacement;

namespace PuddingRuntime.Services.Tools;

[Tool(
    id: "file_patch",
    name: "Patch file",
    description: "补丁宿主工作区文本文件。支持单个/批量替换、基于行的操作（insert/delete/replace_lines）与正则替换，默认忽略空白差异。示例：patches=[{\"path\":\"a.txt\",\"operations\":[{\"type\":\"replace\",\"old_text\":\"旧代码\",\"new_text\":\"新代码\"}]}]。删除匹配文本须显式提供 new_text=\"\"；省略替换文本或使用未知参数会拒绝执行。",
    category: ToolCategory.FileSystem,
    permission: ToolPermissionLevel.High,
    safety: ToolSafetyFlags.RequiresFileWrite | ToolSafetyFlags.Destructive,
    SortOrder = 45,
    CatalogPath = "文件/读写", ShortDescription = "局部编辑文件")]
public sealed class FilePatchTool : PuddingToolBase<FilePatchArgs>
{
    private readonly PuddingDataPaths _dataPaths;
    private readonly AuditLogger _audit;
    private readonly ILogger<FilePatchTool> _logger;
    private readonly FileMutationQueue _mutationQueue;

    // 严格 UTF-8 解码统一走 StrictUtf8Text.ReadAllText：见该类型的注释（剥 BOM + 拒绝非法字节）。

    public FilePatchTool()
        : this(CreateDefaultDataPaths(), new AuditLogger(CreateDefaultDataPaths()), NullLogger<FilePatchTool>.Instance, new FileMutationQueue())
    {
    }

    public FilePatchTool(ILogger<FilePatchTool> logger)
        : this(CreateDefaultDataPaths(), new AuditLogger(CreateDefaultDataPaths()), logger, new FileMutationQueue())
    {
    }

    public FilePatchTool(PuddingDataPaths dataPaths, AuditLogger audit, ILogger<FilePatchTool> logger, FileMutationQueue mutationQueue)
    {
        _dataPaths = dataPaths;
        _audit = audit;
        _logger = logger;
        _mutationQueue = mutationQueue;
    }

    /// <summary>
    /// file_patch 的展示投影声明（tool-owned presentation）：kind=diff，meta.path 取参数里的文件路径。
    /// 路径不唯一（批量多文件 / 仅 patch_text）时省略 path（不得猜），前端回落到 +++ 头或通用标题。
    /// 增删行数不进 meta：工具输出是自由文本，无结构化 diff 统计事实（渲染器自行从 diff 正文计数）。
    /// </summary>
    public static ToolPresentationIntent? Present(ToolPresentationInput input)
    {
        var args = ToolPresentationArgs.Create(input.Arguments);
        var meta = new ToolPresentationMeta();
        meta.AddString("path", TryReadSinglePath(args));

        return new ToolPresentationIntent
        {
            Kind = ToolPresentationIntentKind.Diff,
            Meta = meta.Build(),
        };
    }

    /// <summary>唯一文件路径事实：args.path 优先，其次是 patches 里去重后恰好一个 path。</summary>
    private static string? TryReadSinglePath(ToolPresentationArgs args)
    {
        var direct = args.GetString("path");
        if (direct is not null)
            return direct;

        if (args.GetArray("patches") is not { } patches)
            return null;

        var paths = new List<string>();
        foreach (var patch in patches.EnumerateArray())
        {
            var path = ToolPresentationArgs.Create(patch).GetString("path");
            if (path is not null && !paths.Contains(path, StringComparer.Ordinal))
                paths.Add(path);
        }

        return paths.Count == 1 ? paths[0] : null;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        FilePatchArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(args.PatchText))
            return ApplyUnifiedDiffPatch(args, context);

        var patches = ResolvePatches(args).ToArray();
        if (patches.Length == 0)
            return ToolExecutionResult.Fail(
                $"At least one patch with operations is required.",
                status: ToolResultStatuses.ContractError);

        var summaries = new List<string>();
        var batchResults = new List<(string FullPath, string Original, string Current, OperationZone Zone, string RelPath, int ReplacementCount, List<string> Errors, string RequestedPath, long ElapsedMs)>();
        foreach (var patch in patches)
        {
            if (!HostFileToolPaths.TryResolveInsideWorkspace(
                    patch.Path,
                    out var fullPath,
                    out var resolveError,
                    skipWorkspaceCheck: context.IsYoloMode,
                    executionWorkingDirectory: context.WorkingDirectory))
            {
                _audit.Write(OperationZone.External, "file_patch", context.AgentInstanceId,
                    patch.Path, args.Reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail(
                    resolveError,
                    status: ToolResultStatuses.ContractError);
            }

            if (!File.Exists(fullPath))
            {
                var zone = OperationZoneClassifier.ClassifyPath(
                    fullPath, _dataPaths, context.WorkspaceId, context.AgentInstanceId);
                _audit.Write(zone, "file_patch", context.AgentInstanceId,
                    patch.Path, args.Reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail($"File not found: {patch.Path}");
            }

            var zone2 = OperationZoneClassifier.ClassifyPath(
                fullPath, _dataPaths, context.WorkspaceId, context.AgentInstanceId);

            if (zone2 == OperationZone.AgentPrivate && string.IsNullOrWhiteSpace(args.Reason))
            {
                _audit.Write(zone2, "file_patch", context.AgentInstanceId,
                    patch.Path, args.Reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail(
                    "Patching agent private files requires a 'reason' parameter. Please explain the purpose of this patch.",
                    status: ToolResultStatuses.ContractError);
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var fileLength = new FileInfo(fullPath).Length;
                if (fileLength > FileChunkService.LargeFileByteThreshold)
                    _logger.LogWarning("[FilePatchTool] large file detected ({Bytes} bytes > {Threshold}), full load required for patch operations: {Path}",
                        fileLength, FileChunkService.LargeFileByteThreshold, fullPath);
                string original;
                try
                {
                    // 严格解码：见 StrictUtf8Text 注释。
                    original = StrictUtf8Text.ReadAllText(fullPath);
                }
                catch (DecoderFallbackException)
                {
                    return ToolExecutionResult.Fail(
                        $"Refusing to patch '{fullPath}': the file is not valid UTF-8. " +
                        "A lossy decode followed by a whole-file rewrite would silently replace its bytes with U+FFFD. " +
                        "Convert the file to UTF-8 first.",
                        status: ToolResultStatuses.ContractError);
                }
                var replacementCount = 0;
                var errors = new List<string>();
                var relPath = HostFileToolPaths.RenderForReceipt(fullPath, context.WorkingDirectory);

                var ops = patch.Operations ?? [];

                var scopeStartLine = args.ScopeStartLine;
                var scopeEndLine = args.ScopeEndLine;

            foreach (var op in ops)
            {
                var opType = (op.Type ?? "replace").Trim();
                if (opType.ToLowerInvariant() is not ("replace" or "insert" or "delete" or "replace_lines" or "regexreplace"))
                    return ToolExecutionResult.Fail(
                        $"Unknown operation type '{opType}' in {relPath}.",
                        status: ToolResultStatuses.ContractError);
                if (opType.ToLowerInvariant() is "replace" or "insert" or "replace_lines"
                    && op.NewText is null)
                    return ToolExecutionResult.Fail(
                        $"{opType} operation in {relPath} requires 'new_text' (or 'newText'). Use an explicit empty string to delete text; omitted or null text is not a deletion.",
                        status: ToolResultStatuses.ContractError);
                if (opType.Equals("regexReplace", StringComparison.OrdinalIgnoreCase) && op.Replacement is null)
                    return ToolExecutionResult.Fail(
                        $"regexReplace operation in {relPath} requires 'replacement'. Use an explicit empty string to delete text.",
                        status: ToolResultStatuses.ContractError);
                if (opType.Equals("replace", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(op.OldText))
                    {
                        return ToolExecutionResult.Fail(
                            $"replace operation in {relPath} requires 'old_text' (or 'oldText'). " +
                            "Provide the exact text to find before replacing. " +
                            "Example: operations=[{type='replace', old_text='old code', new_text='new code'}]",
                            status: ToolResultStatuses.ContractError);
                    }
                }
                if (opType.Contains("regex", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(op.Pattern))
                    {
                        return ToolExecutionResult.Fail(
                            $"regexReplace operation in {relPath} requires 'pattern'. " +
                            "Provide the regex pattern to match. " +
                            "Example: operations=[{type='regexReplace', pattern='Console.WriteLine', replacement='logger.Log'}]",
                            status: ToolResultStatuses.ContractError);
                    }
                }
            }

                var refusals = new List<string>();
                var replacements = CollectReplacements(original, ops, ref replacementCount, errors, ref refusals, relPath, scopeStartLine, scopeEndLine);
                if (refusals.Count > 0)
                    return ToolExecutionResult.Fail(
                        string.Join(Environment.NewLine, refusals),
                        status: ToolResultStatuses.ContractError);
                var current = ApplyReplacements(original, replacements);

                foreach (var op in ops)
                {
                    var opType = (op.Type ?? "replace").Trim();
                    if (!opType.Contains("regex", StringComparison.OrdinalIgnoreCase)) continue;
                    current = ApplyRegexOperation(current, op, ref replacementCount);
                }

                current = ApplyLineOperations(current, ops, ref replacementCount, errors, relPath);

                batchResults.Add((fullPath, original, current, zone2, relPath, replacementCount, errors, patch.Path, sw.ElapsedMilliseconds));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[FilePatchTool] failed path={Path}", fullPath);
                _audit.Write(zone2, "file_patch", context.AgentInstanceId,
                    patch.Path, args.Reason, false, sw.ElapsedMilliseconds, context.Trace);
                return ToolExecutionResult.Fail($"Failed to patch file '{patch.Path}': {ex.Message}");
            }
        }

        // Phase 2: Atomic commit
        var isDryRun = args.DryRun == true;
        if (isDryRun)
        {
            // Dry-run: show all previews without writing
            foreach (var (fullPath, original, current, zone, relPath, replacementCount, errors, requestedPath, elapsedMs) in batchResults)
            {
                if (current == original)
                {
                    var msg = $"{relPath}: unchanged (dry_run=true - preview only, no changes written)".TrimEnd();
                    if (errors.Count > 0)
                        msg += $"\n  {errors.Count} issue(s):\n    " + string.Join("\n    ", errors);
                    summaries.Add(msg);
                    continue;
                }

                var diff = SimpleLineDiff.Render(original, current);
                summaries.Add($"{relPath}: (dry_run=true - preview only, no changes written)\n{diff}");
            }

            return ToolExecutionResult.Ok(
                string.Join(Environment.NewLine, summaries),
                status: FilePatchStatus.ClassifyApplied(batchResults.Any(r => r.Original != r.Current)));
        }

        // Write phase with rollback on any failure
        var backups = new List<(string FullPath, string BackupPath)>();
        try
        {
            foreach (var (fullPath, original, current, zone, relPath, replacementCount, errors, requestedPath, elapsedMs) in batchResults)
            {
                if (current == original)
                {
                    // The dry-run preview already reports why nothing changed, but the real write path
                    // swallowed those issues: a patch that matched nothing looked exactly like a no-op
                    // and the caller never learned that scope or context was the reason (measured 2026-10-07).
                    var unchangedMsg = $"{relPath}: unchanged";
                    if (errors.Count > 0)
                        unchangedMsg += $"\n  {errors.Count} issue(s):\n    " + string.Join("\n    ", errors);
                    summaries.Add(unchangedMsg);
                    continue;
                }

                var backup = fullPath + ".bak." + Guid.NewGuid().ToString("N")[..8];
                File.Copy(fullPath, backup, overwrite: false);
                backups.Add((fullPath, backup));

                // 保持原文件 BOM 形态：备份已建立、原文件尚未覆盖，此刻探测到的是原状态。
                StrictUtf8Text.WriteAllText(fullPath, current, StrictUtf8Text.HasBom(fullPath));

                var diff = SimpleLineDiff.Render(original, current);
                var successMsg = $"{relPath}: patched ({replacementCount} replacements)";
                if (errors.Count > 0)
                    successMsg += $"\n  {errors.Count} issue(s):\n    " + string.Join("\n    ", errors);
                if (!string.IsNullOrWhiteSpace(diff))
                    successMsg += $"\n{diff}";
                summaries.Add(successMsg);
                _logger.LogInformation("[FilePatchTool] path={Path} replacements={Replacements}", fullPath, replacementCount);
                _audit.Write(zone, "file_patch", context.AgentInstanceId,
                    requestedPath, args.Reason, true, elapsedMs, context.Trace);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[FilePatchTool] atomic commit failed — rolling back");
            // Rollback restored files
            foreach (var (fullPath, backupPath) in backups)
            {
                try
                {
                    if (File.Exists(backupPath))
                        File.Move(backupPath, fullPath, overwrite: true);
                }
                catch { }
            }

            return ToolExecutionResult.Fail($"Atomic patch commit failed, rolled back: {ex.Message}");
        }
        finally
        {
            // Cleanup backup files
            foreach (var (_, backupPath) in backups)
            {
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
            }
        }

        return ToolExecutionResult.Ok(
            string.Join(Environment.NewLine, summaries),
            status: FilePatchStatus.ClassifyApplied(batchResults.Any(r => r.Original != r.Current)));
    }

    private ToolExecutionResult ApplyUnifiedDiffPatch(FilePatchArgs args, ToolExecutionContext context)
    {
        return UnifiedDiffPatchRunner.Apply(
            args.PatchText!,
            args.Reason,
            args.DryRun,
            context,
            _dataPaths,
            _audit,
            "file_patch");
    }

    private static PuddingDataPaths CreateDefaultDataPaths() =>
        PuddingDataPaths.FromRoot(Path.Combine(HostFileToolPaths.WorkspaceRoot, "temp", "tool-audit-data"));

    private static IEnumerable<FilePatchItem> ResolvePatches(FilePatchArgs args)
    {
        if (args.Patches is { Count: > 0 })
            return args.Patches;

        if (!string.IsNullOrWhiteSpace(args.Path) && args.Operations is { Count: > 0 })
            return [new FilePatchItem { Path = args.Path, Operations = args.Operations }];

        return [];
    }

    private List<(int Index, int Length, string NewText)> CollectReplacements(
        string original, IReadOnlyList<FilePatchOperation> ops, ref int replacementCount,
        List<string> errors, ref List<string> refusals, string relPath, int? scopeStartLine, int? scopeEndLine)
    {
        var matches = new List<(int Index, int Length, string NewText)>();
        var usedRanges = new SortedSet<(int Start, int End)>();

        int scopeStart = 0, scopeEnd = original.Length;
        if (scopeStartLine.HasValue || scopeEndLine.HasValue)
        {
            // Scope offsets are character offsets into `original`, and the match offsets produced by
            // FindReplacementCandidates are measured on that same text. Computing them from an
            // EOL-normalized copy folded every CRLF down to LF, so each preceding line shortened the
            // window by one character and a match that carried its own line break fell outside the very
            // scope it belonged to (defect measured 2026-10-07).
            var slines = original.Split('\n');
            if (scopeStartLine.HasValue && scopeStartLine.Value > 0)
                scopeStart = slines.Take(scopeStartLine.Value - 1).Sum(l => l.Length + 1);
            if (scopeEndLine.HasValue && scopeEndLine.Value <= slines.Length)
                scopeEnd = slines.Take(scopeEndLine.Value).Sum(l => l.Length + 1);
        }

        foreach (var op in ops)
        {
            var type = (op.Type ?? "replace").Trim();
            if (type.Contains("regex", StringComparison.OrdinalIgnoreCase)) continue;
            if (!type.Equals("replace", StringComparison.OrdinalIgnoreCase)) continue;

            var oldText = op.OldText ?? "";
            var newText = NormalizeEolToHost(op.NewText ?? "", original);
            if (string.IsNullOrEmpty(oldText))
            {
                errors.Add("replace operation requires 'old_text' (or 'oldText') - skipped.");
                continue;
            }

            var candidates = FindReplacementCandidates(original, oldText, newText, IsCssFamilyPath(relPath))
                .Where(match => match.Index >= scopeStart && match.Index + match.Length <= scopeEnd)
                .Where(match => !usedRanges.Any(r => match.Index < r.End && match.Index + match.Length > r.Start))
                .ToList();

            if (candidates.Count == 0)
            {
                var snippet = oldText.Length > 80 ? oldText[..80] + "..." : oldText;
                var closest = FindClosestMatch(original, oldText);
                var hint = "";
                if (closest is not null)
                {
                    var c = closest.Value;
                    hint = $" - Closest match (L{c.line}, {c.similarity:P0} similar): \"{c.text}\"";
                    if (!string.IsNullOrEmpty(c.beforeContext))
                        hint += $"\n  <- before: \"{c.beforeContext}\"";
                    if (!string.IsNullOrEmpty(c.afterContext))
                        hint += $"\n  -> after:  \"{c.afterContext}\"";
                }
                errors.Add($"old_string not found in {relPath}: \"{snippet.Replace("\n", "\\n").Replace("\r", "\\r")}\"{hint}");
                continue;
            }

            var replacementSuppliedLeadingBreak = StartsWithLineBreak(newText);

            // A line break must never be split in half: widen a span that starts (or ends) on one half
            // of a CRLF to the whole pair. Without this, a lone LF at the start of old_text matched only
            // the LF half of the CRLF before it and left an orphan CR behind (defect measured 2026-10-07).
            // The span is then replaced verbatim: a leading line break that new_text does not supply is an
            // explicit deletion (the two lines are joined), not something the tool may silently restore.
            for (var i = 0; i < candidates.Count; i++)
                candidates[i] = WidenToWholeLineBreak(original, candidates[i]);

            // P0-2: a tolerant match guessed the boundary — refuse instead of rewriting a line
            // boundary the caller never asked about. Every span is checked, so replace_all cannot
            // slip one ambiguous candidate through.
            var ambiguous = new List<string>();
            foreach (var candidate in candidates)
            {
                var refusal = DescribeAmbiguousBoundaryChange(original, oldText, newText, candidate, relPath);
                if (refusal is not null)
                    ambiguous.Add(refusal);
            }

            if (ambiguous.Count > 0)
            {
                refusals.AddRange(ambiguous);
                continue;
            }

            if (StartsWithLineBreak(oldText) && !replacementSuppliedLeadingBreak)
            {
                errors.Add(
                    $"old_string starts with a line break but new_text does not in {relPath} " +
                    $"(L{GetLineNumberOf(original, candidates[0].Index)}): the matched line break was " +
                    "deleted as written, joining the two lines; include the leading line break in " +
                    "new_text if you intended to keep them separate.");
            }

            if (op.ReplaceAll == true)
            {
                foreach (var candidate in candidates)
                {
                    replacementCount++;
                    matches.Add((candidate.Index, candidate.Length, newText));
                    usedRanges.Add((candidate.Index, candidate.Index + candidate.Length));
                }
                continue;
            }

            if (candidates.Count > 1)
            {
                var locations = string.Join(", ", candidates.Take(5).Select(c => $"L{GetLineNumberOf(original, c.Index)} ({c.Strategy})"));
                errors.Add($"old_string matches {candidates.Count} locations in {relPath}: {locations}. Use scope_start_line/scope_end_line or add more context to old_text.");
                continue;
            }

            var match = candidates[0];
            replacementCount++;
            matches.Add((match.Index, match.Length, newText));
            usedRanges.Add((match.Index, match.Index + match.Length));
            if (!match.Strategy.Equals("exact", StringComparison.Ordinal))
                errors.Add($"old_string matched in {relPath} at L{GetLineNumberOf(original, match.Index)} using {match.Strategy} matching.");
        }
        return matches;
    }

    private static string ApplyRegexOperation(string input, FilePatchOperation op, ref int replacementCount)
    {
                if (string.IsNullOrEmpty(op.Pattern))
            throw new InvalidOperationException("regexReplace operation requires 'pattern'. Pre-validation should have caught this.");

        var options = RegexOptions.None;
        if (op.Options?.Contains("ignoreCase", StringComparison.OrdinalIgnoreCase) == true)
            options |= RegexOptions.IgnoreCase;
        if (op.Options?.Contains("multiline", StringComparison.OrdinalIgnoreCase) == true)
            options |= RegexOptions.Multiline;
        if (op.Options?.Contains("singleline", StringComparison.OrdinalIgnoreCase) == true)
            options |= RegexOptions.Singleline;

        var count = 0;
        var replacement = op.Replacement ?? string.Empty;
        var output = Regex.Replace(input, op.Pattern, match =>
        {
            count++;
            return match.Result(replacement);
        }, options);
        replacementCount += count;
        return output;
    }

    private static string ApplyLineOperations(string input, IReadOnlyList<FilePatchOperation> ops,
        ref int replacementCount, List<string> errors, string relPath)
    {
        var fileLines = input.Replace("\r\n", "\n").Split('\n').ToList();
        var lineOps = new List<(int StartLine, int EndLine, string NewText, string Action,
            string? AnchorBefore, string? AnchorAfter)>();

        foreach (var op in ops)
        {
            var type = (op.Type ?? "").Trim().ToLowerInvariant();
            if (type != "insert" && type != "delete" && type != "replace_lines")
                continue;

            var startLine = op.StartLine ?? 0;
            var endLine = op.EndLine ?? startLine;
            var newText = op.NewText ?? "";

            if (string.IsNullOrWhiteSpace(op.AnchorBefore) && string.IsNullOrWhiteSpace(op.AnchorAfter))
            {
                errors.Add($"line operation '{type}' in {relPath}: no anchor_before or anchor_after provided. " +
                    "Line numbers may be stale - provide anchor_before and anchor_after for safe auto-correction.");
            }

            lineOps.Add((startLine, endLine, newText, type,
                op.AnchorBefore, op.AnchorAfter));
        }

        if (lineOps.Count == 0) return input;

        static string NormLine(string s) =>
            new string(s.Where(c => !char.IsWhiteSpace(c) || c == ' ').ToArray()).Trim();

        static string? NormOrNull(string? s) =>
            string.IsNullOrWhiteSpace(s) ? null : NormLine(s);

        lineOps.Sort((a, b) => b.StartLine.CompareTo(a.StartLine));
        foreach (var (sl, el, newText, action, anchorBefore, anchorAfter) in lineOps)
        {
            var normBefore = NormOrNull(anchorBefore);
            var normAfter = NormOrNull(anchorAfter);

            int resolvedStart = sl;
            int resolvedEnd = el;
            bool useOriginalPosition = true;

            if (normBefore != null || normAfter != null)
            {
                var beforeMatch = true;
                var afterMatch = true;

                if (normBefore != null)
                {
                    if (sl < 1 || sl > fileLines.Count) beforeMatch = false;
                    else beforeMatch = NormLine(fileLines[sl - 1]) == normBefore;
                }
                if (normAfter != null)
                {
                    if (el < 0 || el >= fileLines.Count) afterMatch = false;
                    else afterMatch = NormLine(fileLines[el]) == normAfter;
                }

                if (!beforeMatch || !afterMatch)
                {
                    useOriginalPosition = false;
                    var candidates = new List<int>();

                    for (int i = 0; i < fileLines.Count; i++)
                    {
                        var bc = normBefore == null || (i > 0 && NormLine(fileLines[i - 1]) == normBefore);
                        var ac = normAfter == null || (i < fileLines.Count - 1 && NormLine(fileLines[i]) == normAfter);

                        if (bc && ac)
                            candidates.Add(i + 1);
                    }

                    if (candidates.Count == 1)
                    {
                        resolvedStart = candidates[0];
                        resolvedEnd = action == "insert" ? resolvedStart : resolvedStart + (el - sl);
                        errors.Add($"line operation '{action}' in {relPath}: line shifted from L{sl} to L{resolvedStart} - auto-corrected");
                        useOriginalPosition = true;
                    }
                    else if (candidates.Count > 1)
                    {
                        errors.Add($"line operation '{action}' in {relPath}: anchors matched at {candidates.Count} positions " +
                            $"(L{string.Join(", L", candidates.Take(5))}). Provide more specific anchors to disambiguate.");
                        continue;
                    }
                    else
                    {
                        var details = new List<string>();
                        if (normBefore != null)
                        {
                            var bestBefore = FindClosestLine(fileLines, anchorBefore!);
                            if (bestBefore != null)
                                details.Add($"  anchor_before closest: L{bestBefore.Value.line} \"{bestBefore.Value.text.Trim()}\" ({bestBefore.Value.similarity:P0} similar)");
                        }
                        if (normAfter != null)
                        {
                            var bestAfter = FindClosestLine(fileLines, anchorAfter!);
                            if (bestAfter != null)
                                details.Add($"  anchor_after closest: L{bestAfter.Value.line} \"{bestAfter.Value.text.Trim()}\" ({bestAfter.Value.similarity:P0} similar)");
                        }
                        var detailStr = details.Count > 0 ? "\n" + string.Join("\n", details) : "";
                        errors.Add($"line operation '{action}' in {relPath}: anchors not found in current file - file may have changed significantly, re-read and try again.{detailStr}");
                        continue;
                    }
                }
            }

            if (!useOriginalPosition) continue;

            if (resolvedStart < 0 || resolvedStart > fileLines.Count)
            {
                errors.Add($"line operation '{action}' failed in {relPath}: start_line {resolvedStart} out of range (file has {fileLines.Count} lines)");
                continue;
            }
            if (resolvedEnd < resolvedStart || resolvedEnd > fileLines.Count)
            {
                errors.Add($"line operation '{action}' failed in {relPath}: end_line {resolvedEnd} out of range");
                continue;
            }

            var insertedLines = string.IsNullOrEmpty(newText) ? Array.Empty<string>()
                : newText.Replace("\r\n", "\n").Split('\n');

            if (action == "insert")
            {
                var insertAt = resolvedStart >= fileLines.Count ? fileLines.Count : resolvedStart;
                fileLines.InsertRange(insertAt, insertedLines);
            }
            else
            {
                var count = resolvedEnd - resolvedStart + 1;
                fileLines.RemoveRange(resolvedStart - 1, count);
                if (action == "replace_lines")
                    fileLines.InsertRange(resolvedStart - 1, insertedLines);
            }
            replacementCount++;
        }

        return string.Join("\n", fileLines);
    }

    private static (int line, string text, double similarity)? FindClosestLine(List<string> lines, string target)
    {
        if (string.IsNullOrEmpty(target) || lines.Count == 0) return null;
        var normTarget = new string(target.Where(c => !char.IsWhiteSpace(c) || c == ' ').ToArray()).Trim();
        var bestSim = 0.0;
        var bestIdx = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            var normLine = new string(lines[i].Where(c => !char.IsWhiteSpace(c) || c == ' ').ToArray()).Trim();
            var sim = LcsSimilarity(normLine, normTarget);
            if (sim > bestSim)
            {
                bestSim = sim;
                bestIdx = i;
            }
        }
        return bestIdx >= 0 ? (bestIdx + 1, lines[bestIdx], bestSim) : null;
    }

    private static double LcsSimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        var lcsLen = LongestCommonSubsequenceLength(a, b);
        return (double)lcsLen / Math.Max(a.Length, b.Length);
    }

    private static int LongestCommonSubsequenceLength(string a, string b)
    {
        if (a.Length > b.Length) (a, b) = (b, a);
        var prev = new int[a.Length + 1];
        for (int i = 1; i <= b.Length; i++)
        {
            var curr = new int[a.Length + 1];
            for (int j = 1; j <= a.Length; j++)
            {
                if (b[i - 1] == a[j - 1])
                    curr[j] = prev[j - 1] + 1;
                else
                    curr[j] = Math.Max(prev[j], curr[j - 1]);
            }
            prev = curr;
        }
        return prev[a.Length];
    }

    private (int line, string text, double similarity, string beforeContext, string afterContext)? FindClosestMatch(string fileContent, string searchText)
    {
        if (string.IsNullOrEmpty(searchText) || searchText.Length < 3) return null;
        var clines = fileContent.Replace("\r\n", "\n").Split('\n');
        if (clines.Length > 2000)
            _logger?.LogDebug("[FilePatchTool] FindClosestMatch scanning {LineCount} lines for: {Preview}",
                clines.Length, searchText.Length > 60 ? searchText[..60] + "..." : searchText);
        var searchLines = searchText.Split('\n');
        var bestSim = 0.0;
        var bestStartLine = 0;
        var bestText = "";
        var bestBefore = "";
        var bestAfter = "";

        int maxWindow = Math.Min(searchLines.Length + 10, Math.Min(clines.Length, 20));
        for (int windowSize = Math.Max(searchLines.Length, 1); windowSize <= maxWindow; windowSize++)
        {
            for (int startLine = 0; startLine <= clines.Length - windowSize; startLine++)
            {
                var endLine = startLine + windowSize - 1;
                var window = string.Join("\n", clines[startLine..(endLine + 1)]);
                if (window.Length < searchText.Length / 3) continue;
                var sim = LongestCommonSubstringRatio(window, searchText);
                if (sim > bestSim)
                {
                    bestSim = sim;
                    bestStartLine = startLine + 1;
                    bestText = window.Length > 80 ? window[..80].TrimEnd() + "..." : window.TrimEnd();
                    bestBefore = startLine > 0 ? string.Join("\n", clines[Math.Max(0, startLine - 3)..startLine]) : "";
                    bestAfter = endLine < clines.Length - 1 ? string.Join("\n", clines[(endLine + 1)..Math.Min(clines.Length, endLine + 4)]) : "";
                }
            }
        }
        return bestSim > 0 ? (bestStartLine, bestText, bestSim, bestBefore, bestAfter) : null;
    }

    private static double LongestCommonSubstringRatio(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        var maxLen = 0;
        var prev = new int[b.Length + 1];
        for (int i = 0; i < a.Length; i++)
        {
            var curr = new int[b.Length + 1];
            for (int j = 0; j < b.Length; j++)
            {
                if (char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[j]))
                {
                    curr[j + 1] = prev[j] + 1;
                    if (curr[j + 1] > maxLen) maxLen = curr[j + 1];
                }
            }
            prev = curr;
        }
        return (double)maxLen / Math.Max(a.Length, b.Length);
    }
}

public sealed record FilePatchArgs
{
    [ToolParam("Single file path to patch.")]
    public string? Path { get; init; }

    [ToolParam("Unified diff text to apply transactionally. When set, path/operations are ignored.")]
    [JsonPropertyName("patch_text")]
    public string? PatchText { get; init; }

    [ToolParam("Operations for the single file patch.")]
    public IReadOnlyList<FilePatchOperation>? Operations { get; init; }

    [ToolParam("Batch patches. Each item has path and operations.")]
    public IReadOnlyList<FilePatchItem>? Patches { get; init; }

    [ToolParam("Reason for patching. Required when patching agent private files.")]
    public string? Reason { get; init; }

    [ToolParam("If true, return diff preview without modifying files. Default: false (changes are applied directly; set true to preview only).")]
    public bool? DryRun { get; init; }

    [ToolParam("Optional 1-based start line to scope text replacements within this region.")]
    public int? ScopeStartLine { get; init; }

    [ToolParam("Optional 1-based end line to scope text replacements within this region.")]
    public int? ScopeEndLine { get; init; }
}

/// <summary>
/// 严格 UTF-8 文本读取 —— file_patch 两条路径（operations 与 patch_text）的唯一解码入口。
///
/// 两个候选写法各错一半，所以只能自己写：
///   · <c>File.ReadAllText(path, Encoding.UTF8)</c>：会剥 BOM，但<b>宽松解码</b> —— 非法字节静默变
///     U+FFFD，随后整文件重写就把用户原有字节永久销毁（实锤：41 42 FF 43 44 → 41 42 EF BF BD 43 44）。
///   · <c>Encoding.UTF8.GetString(bytes)</c>：严格解码，但<b>不剥 BOM</b> —— 首行会带 U+FEFF，
///     原本能匹配的 old_string / hunk 全部失配（已由 FilePatchToolDryRunDefaultTests 抓到）。
///
/// 本方法：严格解码 + 剥掉开头单个 UTF-8 BOM；非法字节抛 <see cref="DecoderFallbackException"/>，
/// 由调用方转为工具错误，不得回退为宽松解码。
///
/// <b>写回必须保持原文件的 BOM 形态</b>：读取剥掉 BOM 后若一律以 <c>new UTF8Encoding(false)</c>
/// 写回，带 BOM 的文件会在一次 patch 后永久丢掉 BOM（实测：<c>ef bb bf …</c> → <c>…</c>，15 字节变 12）。
/// 那同样是「读→改→写」静默改变文件编码，与宽松解码同属一类缺陷，只是丢的是开头三字节而非内容。
/// 因此写路径统一走 <see cref="WriteAllText(string,string,bool)"/>，由调用方按原文件状态传入。
/// </summary>
internal static class StrictUtf8Text
{
    private static readonly UTF8Encoding Strict = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding WithBom = new(encoderShouldEmitUTF8Identifier: true);

    public static string ReadAllText(string path)
    {
        var text = Strict.GetString(File.ReadAllBytes(path));
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    /// <summary>
    /// 探测文件当前是否以 UTF-8 BOM 开头。写回前调用（此时原文件尚未被覆盖），
    /// 把结果回传给 <see cref="WriteAllText(string,string,bool)"/> 以保持编码形态。
    /// </summary>
    public static bool HasBom(string path)
    {
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[3];
        var read = stream.Read(head);
        return read == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
    }

    /// <summary>
    /// 按调用方给的 BOM 状态写回。契约：<paramref name="emitBom"/> 必须来自覆盖前的原文件
    /// （<see cref="HasBom(string)"/>），否则同样会改变用户原有的编码形态。
    /// </summary>
    public static void WriteAllText(string path, string text, bool emitBom)
        => File.WriteAllText(path, text, emitBom ? WithBom : NoBom);
}

/// <summary>
/// file_patch 的结构化状态判定（对齐 file_search / search_grep 的 no_match 约定）：目标范围已完整
/// 处理、但没有任何文件真正被改动时上报 no_match（成功态，与失败严格区分）；只要有一个文件变化
/// 就是 ok。这样调用方不必再从自由文本里猜「这次补丁到底改动了什么」。
/// 放在文件级是因为同文件的 UnifiedDiffPatchRunner 也要用它，而 FilePatchTool 的私有成员对它不可见。
/// </summary>
internal static class FilePatchStatus
{
    internal static string ClassifyApplied(bool anyFileChanged) =>
        anyFileChanged ? ToolResultStatuses.Ok : ToolResultStatuses.NoMatch;
}

internal static class UnifiedDiffPatchRunner
{
    public static ToolExecutionResult Apply(
        string patchText,
        string? reason,
        bool? dryRun,
        ToolExecutionContext context,
        PuddingDataPaths dataPaths,
        AuditLogger audit,
        string toolId)
    {
        var parsed = UnifiedDiffParser.Parse(patchText);
        if (!parsed.Success)
            return ToolExecutionResult.Fail(
                parsed.Error ?? "Invalid unified diff.",
                status: ToolResultStatuses.ContractError);

        var touchedFiles = new List<(UnifiedDiffFile Patch, string FullPath, string Original, string Current, OperationZone Zone)>();
        foreach (var patch in parsed.Files)
        {
            if (!HostFileToolPaths.TryResolveInsideWorkspace(
                    patch.Path,
                    out var fullPath,
                    out var resolveError,
                    skipWorkspaceCheck: context.IsYoloMode,
                    executionWorkingDirectory: context.WorkingDirectory))
            {
                audit.Write(OperationZone.External, toolId, context.AgentInstanceId,
                    patch.Path, reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail(
                    resolveError,
                    status: ToolResultStatuses.ContractError);
            }

            if (!File.Exists(fullPath))
            {
                var zone = OperationZoneClassifier.ClassifyPath(
                    fullPath, dataPaths, context.WorkspaceId, context.AgentInstanceId);
                audit.Write(zone, toolId, context.AgentInstanceId,
                    patch.Path, reason, false, 0, context.Trace);
                // 本条路径只处理统一 diff：目标来自 diff 头部，与入参 path 无关。
                // 实测（2026-11-25）：给了合法 path + 相对头部名时报「File not found: rt_d_ok.txt」，
                // 模型无法从该文本推断「是我另一个参数被忽略了」。
                var missing = MissingPathDiagnostics.Append(
                    $"File not found: {patch.Path}", patch.Path, fullPath);
                return ToolExecutionResult.Fail(
                    $"{missing} — in patch_text mode the target comes from the diff header ('--- ' line), " +
                    "not from the 'path' argument; put an absolute path in the header if the diff is not " +
                    "relative to the execution working directory.");
            }

            var fileZone = OperationZoneClassifier.ClassifyPath(
                fullPath, dataPaths, context.WorkspaceId, context.AgentInstanceId);
            if (fileZone == OperationZone.AgentPrivate && string.IsNullOrWhiteSpace(reason))
            {
                audit.Write(fileZone, toolId, context.AgentInstanceId,
                    patch.Path, reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail(
                    "Patching agent private files requires a 'reason' parameter. Please explain the purpose of this patch.",
                    status: ToolResultStatuses.ContractError);
            }

            // Large file check: patch logic requires full text for hunk matching; log size for diagnostics
            var diffFileLength = new FileInfo(fullPath).Length;
            // Note: static context — no ILogger available; size check recorded for future streaming optimization
            string original;
            try
            {
                // 严格解码：见 StrictUtf8Text 注释。统一 diff 路径同样是「整文件读入 → 改 → 整文件重写」
                // （临时文件 + File.Move 覆盖），宽松解码会把非法字节换成 U+FFFD 后永久落盘。
                original = StrictUtf8Text.ReadAllText(fullPath);
            }
            catch (DecoderFallbackException)
            {
                audit.Write(fileZone, toolId, context.AgentInstanceId,
                    patch.Path, reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail(
                    $"Refusing to patch '{fullPath}': the file is not valid UTF-8. " +
                    "A lossy decode followed by a whole-file rewrite would silently replace its bytes with U+FFFD. " +
                    "Convert the file to UTF-8 first.",
                    status: ToolResultStatuses.ContractError);
            }

            var applyResult = UnifiedDiffApplier.Apply(original, patch);
            if (!applyResult.Success)
            {
                audit.Write(fileZone, toolId, context.AgentInstanceId,
                    patch.Path, reason, false, 0, context.Trace);
                return ToolExecutionResult.Fail(applyResult.Error ?? $"Failed to apply patch to {patch.Path}");
            }

            touchedFiles.Add((patch, fullPath, original, applyResult.Content!, fileZone));
        }

        var isDryRun = dryRun == true;
        var summaries = touchedFiles
            .Select(file => $"{HostFileToolPaths.RenderForReceipt(file.FullPath, context.WorkingDirectory)}: {(isDryRun ? "dry_run=true - preview only, no changes written" : "patched")}\n{SimpleLineDiff.Render(file.Original, file.Current)}")
            .ToArray();

        if (isDryRun)
            return ToolExecutionResult.Ok(
                string.Join(Environment.NewLine, summaries),
                status: FilePatchStatus.ClassifyApplied(touchedFiles.Any(f => f.Original != f.Current)));

        var sw = Stopwatch.StartNew();
        var backups = new List<(string FullPath, string BackupPath, OperationZone Zone, string RequestedPath)>();
        var tempFiles = new List<string>();
        try
        {
            foreach (var file in touchedFiles)
            {
                var backup = file.FullPath + ".bak." + Guid.NewGuid().ToString("N")[..8];
                var temp = file.FullPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
                File.Copy(file.FullPath, backup, overwrite: false);
                // 临时文件是新建的，其 BOM 必须继承目标文件（覆盖前的）形态，否则 Move 后 BOM 永久丢失。
                StrictUtf8Text.WriteAllText(temp, file.Current, StrictUtf8Text.HasBom(file.FullPath));
                backups.Add((file.FullPath, backup, file.Zone, file.Patch.Path));
                tempFiles.Add(temp);
            }

            for (var i = 0; i < touchedFiles.Count; i++)
                File.Move(tempFiles[i], touchedFiles[i].FullPath, overwrite: true);

            foreach (var file in touchedFiles)
            {
                audit.Write(file.Zone, toolId, context.AgentInstanceId,
                    file.Patch.Path, reason, true, sw.ElapsedMilliseconds, context.Trace);
            }

            return ToolExecutionResult.Ok(
                string.Join(Environment.NewLine, summaries),
                status: FilePatchStatus.ClassifyApplied(touchedFiles.Any(f => f.Original != f.Current)));
        }
        catch (Exception ex)
        {
            foreach (var backup in backups)
            {
                try
                {
                    if (File.Exists(backup.BackupPath))
                        File.Move(backup.BackupPath, backup.FullPath, overwrite: true);
                    audit.Write(backup.Zone, toolId, context.AgentInstanceId,
                        backup.RequestedPath, reason, false, sw.ElapsedMilliseconds, context.Trace);
                }
                catch
                {
                }
            }

            return ToolExecutionResult.Fail($"Failed to write unified patch transaction: {ex.Message}");
        }
        finally
        {
            foreach (var temp in tempFiles)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            foreach (var backup in backups)
            {
                try { if (File.Exists(backup.BackupPath)) File.Delete(backup.BackupPath); } catch { }
            }
        }
    }

}

public sealed record FilePatchItem
{
    [ToolParam("File path to patch.")]
    public required string Path { get; init; }

    [ToolParam("Patch operations.")]
    public required IReadOnlyList<FilePatchOperation> Operations { get; init; }
}

[JsonConverter(typeof(FilePatchOperationJsonConverter))]
public sealed record FilePatchOperation
{
    [ToolParam("Operation type: replace, insert, delete, replace_lines, or regexReplace.")]
    public string? Type { get; init; }

    [ToolParam("Text to replace for replace operations.")]
    [JsonPropertyName("old_text")]
    public string? OldText { get; init; }

    [ToolParam("Replacement text for replace/replace_lines/insert operations.")]
    [JsonPropertyName("new_text")]
    public string? NewText { get; init; }

    [ToolParam("Replace every occurrence when true; otherwise only the first occurrence.")]
    [JsonPropertyName("replace_all")]
    public bool? ReplaceAll { get; init; }

    [ToolParam("1-based start line for insert/delete/replace_lines operations.")]
    [JsonPropertyName("start_line")]
    public int? StartLine { get; init; }

    [ToolParam("1-based end line (inclusive) for delete/replace_lines operations.")]
    [JsonPropertyName("end_line")]
    public int? EndLine { get; init; }

    [ToolParam("Regex pattern for regexReplace operations.")]
    public string? Pattern { get; init; }

    [ToolParam("Regex replacement text.")]
    public string? Replacement { get; init; }

    [ToolParam("Regex options: ignoreCase|multiline|singleline.")]
    public string? Options { get; init; }

    [ToolParam("Full content of the line immediately BEFORE the target range (whitespace-insensitive match). Used to verify correct line number and auto-correct if file shifted.")]
    [JsonPropertyName("anchor_before")]
    public string? AnchorBefore { get; init; }

    [ToolParam("Full content of the line immediately AFTER the target range (whitespace-insensitive match).")]
    [JsonPropertyName("anchor_after")]
    public string? AnchorAfter { get; init; }
}

/// <summary>
/// LLM 传参字段名不稳定：工具 schema 用 snake_case（old_text），模型时常改传 camelCase（oldText），
/// 而 [JsonPropertyName] 只认单一名，camelCase 会被静默丢弃成 null，再触发误导性的 "requires 'old_text'" 报错。
/// 本 converter 对所有字段做「大小写 + 下划线」无关匹配，两种拼写都能绑定；
/// 未知字段仍按 Disallow 契约拒绝（工具描述承诺「使用未知参数会拒绝执行」）。
/// </summary>
internal sealed class FilePatchOperationJsonConverter : JsonConverter<FilePatchOperation>
{
    public override FilePatchOperation Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("file_patch operation must be a JSON object.");

        string? type = null, oldText = null, newText = null, pattern = null, replacement = null,
               optionsText = null, anchorBefore = null, anchorAfter = null;
        bool? replaceAll = null;
        int? startLine = null, endLine = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new FilePatchOperation
                {
                    Type = type,
                    OldText = oldText,
                    NewText = newText,
                    ReplaceAll = replaceAll,
                    StartLine = startLine,
                    EndLine = endLine,
                    Pattern = pattern,
                    Replacement = replacement,
                    Options = optionsText,
                    AnchorBefore = anchorBefore,
                    AnchorAfter = anchorAfter,
                };
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Unexpected token in file_patch operation object.");

            var name = reader.GetString() ?? string.Empty;
            reader.Read();
            switch (NormalizeKey(name))
            {
                case "type": type = ReadString(ref reader, name); break;
                case "oldtext": oldText = ReadString(ref reader, name); break;
                case "newtext": newText = ReadString(ref reader, name); break;
                case "replaceall": replaceAll = ReadBool(ref reader, name); break;
                case "startline": startLine = ReadInt32(ref reader, name); break;
                case "endline": endLine = ReadInt32(ref reader, name); break;
                case "pattern": pattern = ReadString(ref reader, name); break;
                case "replacement": replacement = ReadString(ref reader, name); break;
                case "options": optionsText = ReadString(ref reader, name); break;
                case "anchorbefore": anchorBefore = ReadString(ref reader, name); break;
                case "anchorafter": anchorAfter = ReadString(ref reader, name); break;
                default:
                    throw new JsonException(
                        $"Unknown parameter '{name}' in file_patch operation. Supported: " +
                        "type, old_text/oldText, new_text/newText, replace_all/replaceAll, " +
                        "start_line/startLine, end_line/endLine, pattern, replacement, options, " +
                        "anchor_before/anchorBefore, anchor_after/anchorAfter.");
            }
        }

        throw new JsonException("Incomplete JSON object for file_patch operation.");
    }

    public override void Write(Utf8JsonWriter writer, FilePatchOperation value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Type is not null) writer.WriteString("type", value.Type);
        if (value.OldText is not null) writer.WriteString("old_text", value.OldText);
        if (value.NewText is not null) writer.WriteString("new_text", value.NewText);
        if (value.ReplaceAll is not null) writer.WriteBoolean("replace_all", value.ReplaceAll.Value);
        if (value.StartLine is not null) writer.WriteNumber("start_line", value.StartLine.Value);
        if (value.EndLine is not null) writer.WriteNumber("end_line", value.EndLine.Value);
        if (value.Pattern is not null) writer.WriteString("pattern", value.Pattern);
        if (value.Replacement is not null) writer.WriteString("replacement", value.Replacement);
        if (value.Options is not null) writer.WriteString("options", value.Options);
        if (value.AnchorBefore is not null) writer.WriteString("anchor_before", value.AnchorBefore);
        if (value.AnchorAfter is not null) writer.WriteString("anchor_after", value.AnchorAfter);
        writer.WriteEndObject();
    }

    private static string NormalizeKey(string name) =>
        name.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static string? ReadString(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null => null,
        _ => throw new JsonException($"Parameter '{name}' in file_patch operation must be a string."),
    };

    private static bool ReadBool(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => throw new JsonException($"Parameter '{name}' in file_patch operation must be a boolean."),
    };

    private static int ReadInt32(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.Number => reader.GetInt32(),
        _ => throw new JsonException($"Parameter '{name}' in file_patch operation must be a number."),
    };
}
