using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCode.Tools.Definitions;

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

    // The line-operation path normalizes inserted text before rejoining, but the string-replace
    // path splices new_text verbatim — an LF snippet inserted into a CRLF file produced mixed
    // CRLF/LF endings. Convert new_text to the file's dominant line ending.
    private static string NormalizeEolToHost(string text, string original)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\n') < 0)
            return text;

        var crlfCount = 0;
        var lfOnlyCount = 0;
        for (var i = 0; i < original.Length; i++)
        {
            if (original[i] != '\n')
                continue;
            if (i > 0 && original[i - 1] == '\r')
                crlfCount++;
            else
                lfOnlyCount++;
        }

        if (crlfCount == 0 && lfOnlyCount == 0)
            return text;

        var normalized = text.Replace("\r\n", "\n");
        return crlfCount > lfOnlyCount ? normalized.Replace("\n", "\r\n") : normalized;
    }

    private static IReadOnlyList<TextMatch> FindReplacementCandidates(
        string original, string oldText, string newText, bool allowCssAwareNormalization)
    {
        var exact = FindLiteralMatches(original, oldText, "exact");
        if (exact.Count > 0)
            return exact;

        if (IsAmbiguousBlockPattern(oldText, original))
            return [];

        // P0-1: line endings are not content. A snippet authored with LF must match CRLF text (and a
        // CRLF snippet must match LF text) as an exact match modulo EOL, *before* the strategies that
        // ignore whitespace: those also ignore indentation, guess the span and refuse an ambiguous
        // boundary (P0-2). Only \r\n and \n fold to \n here — every other character, indentation
        // included, must still match. A lone \r is dropped by this normalization, so it never invents a
        // match; such text falls through to the tolerant path with its refusal guard.
        var eolEquivalent = FindNormalizedMatches(
            original,
            oldText,
            "eol-equivalent",
            static c => c == '\r' ? null : c == '\n' ? "\n" : c.ToString());
        if (eolEquivalent.Count > 0)
            return eolEquivalent;

        List<TextMatch> candidates = FindNormalizedMatches(
            original,
            oldText,
            "whitespace-tolerant",
            static c => char.IsWhiteSpace(c) ? null : c.ToString());
        if (candidates.Count == 0)
        {
            // P2-4: CSS-aware normalization — only for stylesheet-family files. It deletes `{ } ; , :`,
            // which are exactly the characters that make a code anchor unambiguous: measured in the
            // field on 2026-11-22, an old_text carrying one extra ':' was still accepted for a .py file
            // through this path and wrote a SyntaxError to disk.
            if (allowCssAwareNormalization && (LooksLikeCssSource(oldText) || LooksLikeCssSource(original)))
            {
                candidates = FindNormalizedMatches(
                    original,
                    oldText,
                    "css-aware",
                    NormalizeCssChar);

                // P2-4b: a normalized span ends at the last *kept* character, so the surviving
                // structural characters stay behind and a replacement duplicates them: measured on the
                // deployed build 2026-11-22, ".a { color: red }" with anchor ".a { color: red };"
                // produced ".a { color: blue } }". The anchor already states how many droppable
                // characters follow its last kept character, so that run is the budget for what to
                // consume from the file. An anchor ending in a kept character ("color: red") consumes
                // nothing, which is what keeps a following "; background: blue" intact.
                if (candidates.Count > 0)
                    candidates = ExtendCssAwareSpans(original, oldText, candidates);
            }

            if (candidates.Count == 0)
            {
                candidates = FindNormalizedMatches(
                    original,
                    oldText,
                    "punctuation-normalized",
                    NormalizePunctuationChar);
            }
        }

        return ExpandLeadingWhitespace(original, oldText, newText, candidates);
    }

    // Normalized matching skips whitespace, so the match span starts at the first content
    // character. When old_text itself begins with whitespace (typical snippet indentation), the
    // original line's leading indent would survive the replacement and stack with the indent
    // inside new_text (+4/+8/+12 drift). Extend the span left over the same-line indent run —
    // plus one preceding newline, and only when both old_text and new_text start with a line break
    // so that the break stays symmetric. The asymmetric shape never reaches this method: the tolerant
    // path refuses it as an ambiguous boundary before the span is used — see
    // DescribeAmbiguousBoundaryChange (P0-2, defect measured in the field on 2026-10-07).
    private static List<TextMatch> ExpandLeadingWhitespace(
        string original, string oldText, string newText, List<TextMatch> matches)
    {
        if (matches.Count == 0 || !char.IsWhiteSpace(oldText[0]))
            return matches;

        var includeNewline = StartsWithLineBreak(oldText) && StartsWithLineBreak(newText);

        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var start = match.Index;
            while (start > 0 && (original[start - 1] == ' ' || original[start - 1] == '\t'))
                start--;
            if (includeNewline)
            {
                if (start >= 2 && original[start - 1] == '\n' && original[start - 2] == '\r')
                    start -= 2;
                else if (start >= 1 && (original[start - 1] == '\n' || original[start - 1] == '\r'))
                    start--;
            }
            if (start != match.Index)
                matches[i] = new TextMatch(start, match.Index + match.Length - start, match.Strategy);
        }

        return matches;
    }

    private static bool StartsWithLineBreak(string text)
        => text.Length > 0 && IsLineBreakChar(text[0]);

    private static bool IsLineBreakChar(char c) => c == '\n' || c == '\r';

    private static bool EndsWithLineBreak(string text)
        => text.Length > 0 && IsLineBreakChar(text[^1]);

    // Counts logical line breaks: \r\n counts once, a lone \r or \n counts once.
    private static int CountLineBreaks(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                count++;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
            }
            else if (text[i] == '\n')
            {
                count++;
            }
        }

        return count;
    }

    // P0-2: an exact or EOL-equivalent match carries its boundary literally; every other (tolerant)
    // strategy normalizes whitespace away while searching, so the span it returns is a guess — a space
    // in old_text can stand for a line break in the file. Whatever the strategy, the span must account
    // for exactly the line breaks old_text carries; a guessed span must additionally agree with new_text
    // about the leading and trailing break shape. Otherwise the write is refused instead of guessed:
    // the caller gets ambiguous_boundary_change and the file keeps its bytes.
    private static string? DescribeAmbiguousBoundaryChange(
        string original, string oldText, string newText, TextMatch match, string relPath)
    {
        var span = original.Substring(match.Index, match.Length);
        var oldLeading = StartsWithLineBreak(oldText);
        var newLeading = StartsWithLineBreak(newText);
        var oldTrailing = EndsWithLineBreak(oldText);
        var newTrailing = EndsWithLineBreak(newText);
        var oldBreaks = CountLineBreaks(oldText);
        var spanBreaks = CountLineBreaks(span);

        // The break a tolerant span consumed to reach the anchored content is old_text's own leading
        // break, so it is already counted in oldBreaks — never add a second allowance for it.
        var literal = match.Strategy.Equals("exact", StringComparison.Ordinal)
            || match.Strategy.Equals("eol-equivalent", StringComparison.Ordinal);
        var breaksMatch = spanBreaks == oldBreaks;
        var shapeMatches = oldLeading == newLeading && oldTrailing == newTrailing;
        if (breaksMatch && (literal || shapeMatches))
            return null;

        if (!breaksMatch)
        {
            return $"ambiguous_boundary_change: old_string matched in {relPath} using {match.Strategy} " +
                   $"matching at L{GetLineNumberOf(original, match.Index)}, but the matched span carries " +
                   $"{spanBreaks} line break(s) while old_text carries {oldBreaks}: that strategy rewrote " +
                   "a line boundary old_text does not account for. Nothing was written. Set old_text to the " +
                   "text as it appears in the file, or match the text exactly.";
        }

        return $"ambiguous_boundary_change: old_string matched in {relPath} using {match.Strategy} " +
               $"matching at L{GetLineNumberOf(original, match.Index)}, and old_text/new_text disagree " +
               $"about the line-break shape of that boundary (leading break old/new=" +
               $"{oldLeading}/{newLeading}, trailing break old/new={oldTrailing}/{newTrailing}). Nothing " +
               "was written. Repeat the same line breaks in new_text as old_text has, or match the text " +
               "exactly so the boundary is not guessed.";
    }

    // A span that begins on the LF half of a CRLF pair would split the pair in two and leave an
    // orphan CR behind, so widen it to cover the whole line break. Only the start needs widening: every
    // strategy reaches its span through a canonical index that maps a break to its LF byte (the CR byte
    // is dropped there), so a span can never end between the CR and the LF either.
    private static TextMatch WidenToWholeLineBreak(string original, TextMatch match)
        => match.Length > 0
            && match.Index >= 1
            && match.Index < original.Length
            && original[match.Index] == '\n'
            && original[match.Index - 1] == '\r'
            ? new TextMatch(match.Index - 1, match.Length + 1, match.Strategy)
            : match;

    private static bool IsAmbiguousBlockPattern(string oldText, string original)
    {
        var normalized = Regex.Replace(oldText, @"\s+", " ");
        var catchCount = Regex.Matches(normalized, @"\bcatch\s*\(").Count;
        var closeCount = Regex.Matches(
            normalized, @"\}\s*(catch|finally|try|else|namespace|class|struct)\b").Count;

        if (catchCount >= 2 || closeCount >= 2)
            return true;

        var normOld = Regex.Replace(oldText, @"\s+", " ").Trim();
        var normOrg = Regex.Replace(original, @"\s+", " ");
        var cnt = 0;
        var idx = 0;
        while ((idx = normOrg.IndexOf(normOld, idx, StringComparison.Ordinal)) >= 0)
        {
            if (++cnt >= 2) return true;
            idx += normOld.Length;
        }

        return false;
    }

    private static List<TextMatch> FindLiteralMatches(string original, string oldText, string strategy)
    {
        var matches = new List<TextMatch>();
        var start = 0;
        while (start <= original.Length)
        {
            var idx = original.IndexOf(oldText, start, StringComparison.Ordinal);
            if (idx < 0)
                break;

            matches.Add(new TextMatch(idx, oldText.Length, strategy));
            start = idx + Math.Max(1, oldText.Length);
        }

        return matches;
    }

    private static List<TextMatch> FindNormalizedMatches(
        string original,
        string oldText,
        string strategy,
        Func<char, string?> normalize)
    {
        var source = BuildNormalizedIndex(original, normalize);
        var search = BuildNormalizedIndex(oldText, normalize);
        if (string.IsNullOrEmpty(search.Text) || string.IsNullOrEmpty(source.Text))
            return [];

        var matches = new List<TextMatch>();
        var start = 0;
        while (start <= source.Text.Length)
        {
            var idx = source.Text.IndexOf(search.Text, start, StringComparison.Ordinal);
            if (idx < 0)
                break;

            var end = idx + search.Text.Length - 1;
            if (idx < source.OriginalIndexes.Count && end < source.OriginalIndexes.Count)
            {
                var originalStart = source.OriginalIndexes[idx];
                var originalEnd = source.OriginalIndexes[end] + 1;
                matches.Add(new TextMatch(originalStart, originalEnd - originalStart, strategy));
            }

            start = idx + Math.Max(1, search.Text.Length);
        }

        return matches;
    }

    private static NormalizedTextIndex BuildNormalizedIndex(string value, Func<char, string?> normalize)
    {
        var text = new StringBuilder();
        var indexes = new List<int>();

        for (var i = 0; i < value.Length; i++)
        {
            var normalized = normalize(value[i]);
            if (string.IsNullOrEmpty(normalized))
                continue;

            foreach (var c in normalized)
            {
                text.Append(c);
                indexes.Add(i);
            }
        }

        return new NormalizedTextIndex(text.ToString(), indexes);
    }

    private static string? NormalizePunctuationChar(char c)
    {
        if (char.IsWhiteSpace(c))
            return null;

        return c switch
        {
            '\u2018' or '\u2019' or '\u201A' or '\u201B' => "'",
            '\u201C' or '\u201D' or '\u201E' or '\u201F' => "\"",
            '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => "-",
            '\u2026' => "...",
            '\u00A0' => null,
            _ => c.ToString(),
        };
    }

    // P2-4: CSS-aware normalization — collapses whitespace AND structural chars ({ } ; , :)
    private static string? NormalizeCssChar(char c)
    {
        if (char.IsWhiteSpace(c)) return null;
        if (c is '{' or '}' or ';' or ',' or ':') return null;
        return c.ToString();
    }

    // True for every character the CSS normalizer drops except the line terminator: the structural set
    // plus ordinary whitespace. '\n' never qualifies, so a span can never merge two lines.
    private static bool IsCssDroppable(char c) => c != '\n' && NormalizeCssChar(c) is null;

    // P2-4b: see the call site. The anchor's own leading and trailing droppable runs bound how far the
    // span may grow; growth stops at any kept character and never crosses a line terminator.
    private static List<TextMatch> ExtendCssAwareSpans(
        string original, string oldText, List<TextMatch> matches)
    {
        var leadingBudget = CountLeadingCssDroppable(oldText);
        var trailingBudget = CountTrailingCssDroppable(oldText);
        if (leadingBudget == 0 && trailingBudget == 0)
            return matches;

        var adjusted = new List<TextMatch>(matches.Count);
        foreach (var match in matches)
        {
            var start = match.Index;
            var end = match.Index + match.Length;

            if (!TryExtendTrailingCssRun(original, end, oldText, trailingBudget, out end))
                continue;

            if (!TryExtendLeadingCssRun(original, start, oldText, leadingBudget, out start))
                continue;

            adjusted.Add(new TextMatch(start, end - start, match.Strategy));
        }

        return adjusted;
    }

    // P2-4c: alignment, not just a budget. The anchor names the structural characters it expects to
    // sit on, so the file may offer fewer of them (an anchor written slightly wider, e.g.
    // ".a { color: red };" against ".a { color: red }") but the first structural character it does
    // offer has to be the one the anchor named. Measured on the deployed build 2026-11-22: anchor
    // ".a { color: red }" against ".a { color: red; background: blue }" consumed the ';' because the
    // budget only counted characters, producing ".a { color: green }background: blue }" - an
    // unparseable stylesheet that the caller was told was a success. Returning false here refuses the
    // match instead, so the caller re-reads the file rather than silently corrupting it.
    private static bool TryExtendTrailingCssRun(
        string original, int end, string oldText, int trailingRun, out int newEnd)
    {
        newEnd = end;
        if (trailingRun == 0)
            return true;

        // Every structural character the file offers inside the droppable run has to be one the
        // anchor itself declared. An anchor closing on '}' that meets the file's ';' is a different
        // boundary, not a formatting difference: consuming it produced
        // ".a { color: green }background: blue }" on the deployed build 2026-11-22, so such a match
        // is refused instead of rewritten.
        var awaited = new HashSet<char>();
        for (var i = oldText.Length - trailingRun; i < oldText.Length; i++)
        {
            if (!char.IsWhiteSpace(oldText[i]))
                awaited.Add(oldText[i]);
        }

        if (awaited.Count == 0)
        {
            // The anchor ends in plain whitespace: consume whitespace only, never a structural character.
            while (newEnd < original.Length && original[newEnd] != '\n' && char.IsWhiteSpace(original[newEnd]))
                newEnd++;
            return true;
        }

        while (end < original.Length && original[end] != '\n' && IsCssDroppable(original[end]))
        {
            if (!char.IsWhiteSpace(original[end]))
            {
                if (!awaited.Contains(original[end]))
                    return false;

                newEnd = end + 1;
            }

            end++;
        }

        return true;
    }

    // Mirror of TryExtendTrailingCssRun for the leading side; whitespace is skipped on both ends and
    // the run never crosses a line terminator.
    private static bool TryExtendLeadingCssRun(
        string original, int start, string oldText, int leadingRun, out int newStart)
    {
        newStart = start;
        if (leadingRun == 0)
            return true;

        // Mirror of the trailing set check: the file's leading run may only contain structural
        // characters the anchor declared, and the span never crosses a line terminator.
        var awaited = new HashSet<char>();
        for (var i = 0; i < leadingRun; i++)
        {
            if (!char.IsWhiteSpace(oldText[i]))
                awaited.Add(oldText[i]);
        }

        if (awaited.Count == 0)
        {
            while (newStart > 0 && original[newStart - 1] != '\n' && char.IsWhiteSpace(original[newStart - 1]))
                newStart--;
            return true;
        }

        while (start > 0 && original[start - 1] != '\n' && IsCssDroppable(original[start - 1]))
        {
            start--;
            if (!char.IsWhiteSpace(original[start]))
            {
                if (!awaited.Contains(original[start]))
                    return false;

                newStart = start;
            }
        }

        return true;
    }

    private static int CountLeadingCssDroppable(string text)
    {
        var count = 0;
        while (count < text.Length && IsCssDroppable(text[count]))
            count++;
        return count;
    }

    private static int CountTrailingCssDroppable(string text)
    {
        var count = 0;
        while (count < text.Length && IsCssDroppable(text[text.Length - 1 - count]))
            count++;
        return count;
    }

    // P2-4: Heuristic — true when text contains CSS-like tokens
    private static bool LooksLikeCssSource(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var hits = 0;
        if (Regex.IsMatch(text, @"[-\w]+\s*:\s*[^;{}]+")) hits++;
        if (Regex.IsMatch(text, @"[.#]?[-\w]+\s*\{", RegexOptions.None)) hits++;
        if (Regex.IsMatch(text, @"-webkit-|-moz-|-ms-|-o-")) hits++;
        return hits >= 2;
    }

    // CSS-family extensions are the only place where dropping { } ; , : is a courtesy rather than
    // data loss. Everything else (C#, Python, JSON, Markdown, XAML) treats those characters as
    // content, so the tolerant strategy must not be reachable there.
    private static bool IsCssFamilyPath(string? path)
    {
        var ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".css", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".scss", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sass", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".less", StringComparison.OrdinalIgnoreCase);
    }

    private static string ApplyReplacements(string original, List<(int Index, int Length, string NewText)> replacements)
    {
        if (replacements.Count == 0) return original;
        replacements.Sort((a, b) => b.Index.CompareTo(a.Index));
        var result = original;
        foreach (var (idx, len, newTxt) in replacements)
            result = result.Remove(idx, len).Insert(idx, newTxt);
        return result;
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


    private static int GetLineNumberOf(string content, int charIndex)
    {
        int pos = 0;
        var ln = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < ln.Length; i++)
        {
            pos += ln[i].Length + 1;
            if (pos > charIndex) return i + 1;
        }
        return ln.Length;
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

internal sealed record TextMatch(int Index, int Length, string Strategy);

internal sealed record NormalizedTextIndex(string Text, IReadOnlyList<int> OriginalIndexes);

internal sealed record UnifiedDiffParseResult(bool Success, IReadOnlyList<UnifiedDiffFile> Files, string? Error)
{
    public static UnifiedDiffParseResult Ok(IReadOnlyList<UnifiedDiffFile> files) => new(true, files, null);
    public static UnifiedDiffParseResult Fail(string error) => new(false, [], error);
}

internal sealed record UnifiedDiffApplyResult(bool Success, string? Content, string? Error)
{
    public static UnifiedDiffApplyResult Ok(string content) => new(true, content, null);
    public static UnifiedDiffApplyResult Fail(string error) => new(false, null, error);
}

internal sealed record UnifiedDiffFile(string Path, IReadOnlyList<UnifiedDiffHunk> Hunks);

internal sealed record UnifiedDiffHunk(int OldStart, int OldCount, int NewStart, int NewCount, IReadOnlyList<UnifiedDiffLine> Lines);

internal sealed record UnifiedDiffLine(char Kind, string Text);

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
/// Renders the human-readable preview diff that file_patch echoes back. Rows are aligned by a
/// cursor walk that skips common lines and recognises pure insertions/deletions, so inserting one
/// line is reported as exactly one added row. The previous renderer compared oldLines[i] with
/// newLines[i], which turned a single insertion into a cascade of bogus replacements and burned
/// the whole 10-change-group budget before reaching the real edits. Beyond ten groups the preview
/// stops and appends `... (more changes)`; the cap is preview-only and never affects what is
/// written. Preview only: nothing here is ever fed back into the writer.
/// </summary>
internal static class SimpleLineDiff
{
    private const int MaxChangeGroups = 10;
    private const int MaxLookahead = 200;

    /// <summary>
    /// LCS 动态规划的单元上限（约 2000×2000 行）。超过时回退到旧贪心实现，
    /// 以免在超大文件上分配过大的矩阵。
    /// </summary>
    private const long LcsCellBudget = 4_000_000;

    public static string Render(string original, string current)
    {
        var script = BuildScript(SplitLines(original), SplitLines(current));

        var sb = new StringBuilder();
        var groups = 0;
        var truncated = false;
        for (var i = 0; i < script.Count;)
        {
            var start = i;
            while (i < script.Count && script[i].Kind == '-') i++;
            while (i < script.Count && script[i].Kind == '+') i++;
            if (i == start) { i++; continue; }

            if (groups == MaxChangeGroups) { truncated = true; break; }
            for (var k = start; k < i; k++)
                sb.AppendLine($"{script[k].Kind} {script[k].Text}");
            groups++;
        }

        if (truncated) sb.AppendLine("... (more changes)");
        return sb.Length > 0 ? sb.ToString() : "(no visible line changes)";
    }

    private static string[] SplitLines(string text)
    {
        var raw = text.Split('\n');
        for (var i = 0; i < raw.Length; i++)
            raw[i] = raw[i].TrimEnd('\r');

        // 末尾换行不构成额外一行：否则两侧各多一个空行，会参与 LCS 对齐，
        // 在纯删除/单点替换时多渲染出 "- " / "+ " 这类无意义条目。
        if (raw.Length > 0 && raw[^1].Length == 0)
            raw = raw[..^1];

        return raw;
    }

    private static List<(char Kind, string Text)> BuildScript(string[] oldLines, string[] newLines)
    {
        // 2026-10-27：旧实现是贪心前瞻，把「空白行 / 花括号」当作定位锚点。
        // 插入式改动旁边只要有重复锚点，它就会判定成「删除一大段」，
        // 于是工具回显的 diff 与实际改动完全不同（用户看到的「错乱」）。
        // 改用真正的 LCS，锚点歧义不再影响结果。
        var n = oldLines.Length;
        var m = newLines.Length;
        if ((long)n * m > LcsCellBudget)
            return BuildScriptGreedy(oldLines, newLines);

        // 1 字节/单元的回溯方向：1=相等（对角）、2=删除旧行、3=插入新行。
        var moves = new byte[n + 1, m + 1];
        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (var i = 1; i <= n; i++)
        {
            curr[0] = 0;
            for (var j = 1; j <= m; j++)
            {
                if (string.Equals(oldLines[i - 1], newLines[j - 1], StringComparison.Ordinal))
                {
                    curr[j] = prev[j - 1] + 1;
                    moves[i, j] = 1;
                }
                else if (prev[j] >= curr[j - 1])
                {
                    curr[j] = prev[j];
                    moves[i, j] = 2;
                }
                else
                {
                    curr[j] = curr[j - 1];
                    moves[i, j] = 3;
                }
            }

            (prev, curr) = (curr, prev);
        }

        // 回溯：先收集相等的行对（LCS 匹配），再由匹配对之间的空隙生成删除/插入。
        // 不直接拼接回溯顺序：回溯是逆序的，组内 -/+ 次序会被 Reverse 反转，
        // 导致单点替换被渲染成「先 + 后 -」或数量对不上。
        var matches = new List<(int Old, int New)>();
        var x = n;
        var y = m;
        while (x > 0 && y > 0)
        {
            var move = moves[x, y];
            if (move == 1)
            {
                matches.Add((x - 1, y - 1));
                x--;
                y--;
                continue;
            }

            if (move == 2)
            {
                x--;
                continue;
            }

            y--;
        }

        // 不依赖回溯产生顺序：按旧行号升序排序，顺序不再成为变量。
        matches.Sort((left, right) => left.Old.CompareTo(right.Old));

        var script = new List<(char Kind, string Text)>(Math.Abs(n - m) + 16);
        var oldIndex = 0;
        var newIndex = 0;
        foreach (var match in matches)
        {
            // 同一空隙内按「删一行、插一行」交替产出：保持既有「一个改动 = 一个分组」的计数语义。
            // 若改成「先删完再插完」，相邻多行替换会被合并成 1 个分组，
            // 使「超过 10 组就截断」的既有契约（及其测试）失效。对齐正确性由 LCS 保证，
            // 分组计数则保持与旧行为一致。
            while (oldIndex < match.Old || newIndex < match.New)
            {
                if (oldIndex < match.Old)
                    script.Add(('-', oldLines[oldIndex++]));
                if (newIndex < match.New)
                    script.Add(('+', newLines[newIndex++]));
            }

            oldIndex++;
            newIndex++;
        }

        while (oldIndex < n)
            script.Add(('-', oldLines[oldIndex++]));
        while (newIndex < m)
            script.Add(('+', newLines[newIndex++]));

        return script;
    }

    /// <summary>
    /// 超大输入的回退实现（与 2026-10-27 之前的行为一致）。
    /// 已知缺陷：把重复行（空白行 / 花括号）当作锚点时会报出虚假删改，
    /// 仅在 LCS 预算被绕过时使用。
    /// </summary>
    private static List<(char Kind, string Text)> BuildScriptGreedy(string[] oldLines, string[] newLines)
    {
        var script = new List<(char Kind, string Text)>();
        int i = 0, j = 0;
        while (i < oldLines.Length && j < newLines.Length)
        {
            if (string.Equals(oldLines[i], newLines[j], StringComparison.Ordinal)) { i++; j++; continue; }

            // Delete or insert whichever side reaches a shared line with the shorter skip: that is
            // the edit that actually happened. When neither side can catch up, treat the row pair
            // as a plain replacement.
            var oldSkip = IndexOfLine(oldLines, i, newLines[j]);
            var newSkip = IndexOfLine(newLines, j, oldLines[i]);

            if (newSkip >= 0 && (oldSkip < 0 || newSkip < oldSkip))
            {
                script.Add(('+', newLines[j]));
                j++;
            }
            else if (oldSkip >= 0)
            {
                script.Add(('-', oldLines[i]));
                i++;
            }
            else
            {
                script.Add(('-', oldLines[i]));
                script.Add(('+', newLines[j]));
                i++;
                j++;
            }
        }
        while (i < oldLines.Length) script.Add(('-', oldLines[i++]));
        while (j < newLines.Length) script.Add(('+', newLines[j++]));
        return script;
    }

    private static int IndexOfLine(string[] lines, int from, string value)
    {
        var limit = Math.Min(lines.Length, from + MaxLookahead);
        for (var k = from; k < limit; k++)
            if (string.Equals(lines[k], value, StringComparison.Ordinal)) return k;
        return -1;
    }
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

internal static class UnifiedDiffParser
{
    private static readonly Regex s_hunkHeader = new(
        @"^@@ -(?<oldStart>\d+)(?:,(?<oldCount>\d+))? \+(?<newStart>\d+)(?:,(?<newCount>\d+))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static UnifiedDiffParseResult Parse(string patchText)
    {
        // 2026-08-22 模型倾向适配：模型训练先验常直接输出 Codex 风格
        // （*** Begin Patch / *** Update File）。工具迁就模型：自动转译为
        // unified diff，而不是报错让模型猜格式。实测该混淆造成 3 类失败/次 run。
        if (CodexPatchTranslator.LooksLikeCodexPatch(patchText))
        {
            var (unified, error) = CodexPatchTranslator.Translate(patchText);
            if (error is not null)
                return UnifiedDiffParseResult.Fail(error);
            patchText = unified!;
        }

        var lines = patchText.Replace("\r\n", "\n").Split('\n');
        var files = new List<UnifiedDiffFile>();
        string? currentPath = null;
        var hunks = new List<UnifiedDiffHunk>();
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (currentPath is not null)
                {
                    files.Add(new UnifiedDiffFile(currentPath, hunks));
                    hunks = [];
                }

                if (i + 1 >= lines.Length || !lines[i + 1].StartsWith("+++ ", StringComparison.Ordinal))
                    return UnifiedDiffParseResult.Fail("Unified diff file header must include matching +++ line.");

                currentPath = CleanDiffPath(lines[i + 1][4..].Trim());
                if (string.IsNullOrWhiteSpace(currentPath) || currentPath == "/dev/null")
                    return UnifiedDiffParseResult.Fail("Unified diff creates new files or uses an empty target path; file_patch patch_text currently patches existing files only.");

                i += 2;
                continue;
            }

            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                if (currentPath is null)
                    return UnifiedDiffParseResult.Fail("Unified diff hunk appeared before a file header.");

                var match = s_hunkHeader.Match(line);
                if (!match.Success)
                    return UnifiedDiffParseResult.Fail($"Invalid unified diff hunk header: {line}");

                var hunkLines = new List<UnifiedDiffLine>();
                i++;
                while (i < lines.Length &&
                       !lines[i].StartsWith("@@ ", StringComparison.Ordinal) &&
                       !lines[i].StartsWith("--- ", StringComparison.Ordinal))
                {
                    var hunkLine = lines[i];
                    if (hunkLine.Length == 0)
                    {
                        hunkLines.Add(new UnifiedDiffLine(' ', string.Empty));
                        i++;
                        continue;
                    }

                    var kind = hunkLine[0];
                    if (kind is not (' ' or '+' or '-'))
                    {
                        if (hunkLine.StartsWith("\\ No newline at end of file", StringComparison.Ordinal))
                        {
                            i++;
                            continue;
                        }

                        return UnifiedDiffParseResult.Fail($"Invalid unified diff hunk line: {hunkLine}");
                    }

                    hunkLines.Add(new UnifiedDiffLine(kind, hunkLine[1..]));
                    i++;
                }

                hunks.Add(new UnifiedDiffHunk(
                    int.Parse(match.Groups["oldStart"].Value),
                    ParseOptionalCount(match.Groups["oldCount"].Value),
                    int.Parse(match.Groups["newStart"].Value),
                    ParseOptionalCount(match.Groups["newCount"].Value),
                    hunkLines));
                continue;
            }

            i++;
        }

        if (currentPath is not null)
            files.Add(new UnifiedDiffFile(currentPath, hunks));

        if (files.Count == 0)
            return UnifiedDiffParseResult.Fail("No files found in unified diff.");
        if (files.Any(f => f.Hunks.Count == 0))
            return UnifiedDiffParseResult.Fail("Unified diff file has no hunks.");

        return UnifiedDiffParseResult.Ok(files);
    }

    private static int ParseOptionalCount(string value) =>
        string.IsNullOrWhiteSpace(value) ? 1 : int.Parse(value);

    private static string CleanDiffPath(string path)
    {
        var tabIndex = path.IndexOf('\t');        if (tabIndex >= 0)
            path = path[..tabIndex];
        if (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal))
            path = path[2..];
        return path.Trim();
    }
}

internal static class UnifiedDiffApplier
{
    public static UnifiedDiffApplyResult Apply(string original, UnifiedDiffFile patch)
    {
        var current = original.Replace("\r\n", "\n");
        foreach (var hunk in patch.Hunks)
        {
            var expected = hunk.Lines
                .Where(line => line.Kind is ' ' or '-')
                .Select(line => line.Text)
                .ToArray();
            var replacement = hunk.Lines
                .Where(line => line.Kind is ' ' or '+')
                .Select(line => line.Text)
                .ToArray();

            var currentLines = current.Split('\n').ToList();
            var candidates = FindHunkCandidates(currentLines, expected, hunk.OldStart);
            if (candidates.Count == 0)
                return UnifiedDiffApplyResult.Fail($"Hunk for {patch.Path} starting at old line {hunk.OldStart} did not match. Re-read the file and regenerate the patch.");
            if (candidates.Count > 1)
                return UnifiedDiffApplyResult.Fail($"Hunk for {patch.Path} starting at old line {hunk.OldStart} matched {candidates.Count} locations. Add more context lines.");

            var index = candidates[0];
            currentLines.RemoveRange(index, expected.Length);
            currentLines.InsertRange(index, replacement);
            current = string.Join("\n", currentLines);
        }

        if (original.Contains("\r\n", StringComparison.Ordinal))
            current = current.Replace("\n", "\r\n");

        return UnifiedDiffApplyResult.Ok(current);
    }

    private static List<int> FindHunkCandidates(IReadOnlyList<string> lines, IReadOnlyList<string> expected, int oldStart)
    {
        var candidates = new List<int>();
        var preferred = Math.Max(0, oldStart - 1);
        if (MatchesAt(lines, expected, preferred))
            candidates.Add(preferred);

        for (var i = 0; i <= lines.Count - expected.Count; i++)
        {
            if (i == preferred)
                continue;
            if (MatchesAt(lines, expected, i))
                candidates.Add(i);
        }

        return candidates;
    }

    private static bool MatchesAt(IReadOnlyList<string> lines, IReadOnlyList<string> expected, int index)
    {
        if (index < 0 || index + expected.Count > lines.Count)
            return false;

        for (var i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(lines[index + i], expected[i], StringComparison.Ordinal))
                return false;
        }

        return true;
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

/// <summary>
/// Codex 风格 apply_patch（*** Begin Patch / *** Update File / +/-/context）→ unified diff 转译器。
/// 行号占位 -1/+1：执行器 FindHunkCandidates 会做全文内容匹配，占位行号仅作优先提示。
/// </summary>
internal static class CodexPatchTranslator
{
    public static bool LooksLikeCodexPatch(string text) =>
        text.Contains("*** Begin Patch", StringComparison.Ordinal);

    public static (string? Unified, string? Error) Translate(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var sb = new System.Text.StringBuilder();
        var sawFile = false;
        var sawBody = false;
        List<(char Kind, string Text)>? body = null;

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("*** Update File:", StringComparison.Ordinal))
            {
                FlushHunk(sb, ref body);
                var path = line["*** Update File:".Length..].Trim();
                if (path.Length == 0)
                    return (null, "Codex patch has an empty Update File path.");
                sb.Append("--- a/").AppendLine(path);
                sb.Append("+++ b/").AppendLine(path);
                sawFile = true;
                sawBody = false;
                continue;
            }

            if (line.StartsWith("*** Add File:", StringComparison.Ordinal)
                || line.StartsWith("*** Delete File:", StringComparison.Ordinal))
            {
                return (null,
                    "Codex patch contains Add/Delete File sections. Use `file_write` for new files or git tools for deletions; patch tools only update existing files.");
            }

            if (line.StartsWith("*** Begin Patch", StringComparison.Ordinal)
                || line.StartsWith("*** End Patch", StringComparison.Ordinal))
                continue;

            if (!sawFile)
                continue;

            if (line == "@@")
            {
                FlushHunk(sb, ref body);
                sawBody = true;
                continue;
            }

            body ??= [];
            if (line.Length == 0)
                body.Add((' ', string.Empty));
            else if (line[0] is '+' or '-' or ' ')
                body.Add((line[0], line[1..]));
            else
                body.Add((' ', line)); // Codex 上下文行可不带前缀
            sawBody = true;
        }

        FlushHunk(sb, ref body);

        if (!sawFile)
            return (null, "Codex patch has no Update File sections.");
        if (!sawBody)
            return (null, "Codex patch has no hunk content.");

        return (sb.ToString().TrimEnd() + "\n", null);
    }

    private static void FlushHunk(System.Text.StringBuilder sb, ref List<(char Kind, string Text)>? body)
    {
        if (body is null || body.Count == 0)
        {
            body = null;
            return;
        }

        var oldCount = body.Count(l => l.Kind is ' ' or '-');
        var newCount = body.Count(l => l.Kind is ' ' or '+');
        sb.Append("@@ -1,").Append(oldCount).Append(" +1,").Append(newCount).AppendLine(" @@");
        foreach (var (kind, content) in body)
            sb.Append(kind).AppendLine(content);
        body = null;
    }
}
