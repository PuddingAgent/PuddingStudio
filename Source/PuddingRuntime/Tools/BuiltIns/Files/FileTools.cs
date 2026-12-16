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
using PuddingPathFiltering;

namespace PuddingRuntime.Services.Tools;

internal static class HostFileToolPaths
{
    private static Lazy<string> s_workspaceRoot = new(ResolveWorkspaceRootInternal);

    public static string WorkspaceRoot => s_workspaceRoot.Value;

    private static string ResolveWorkspaceRootInternal()
    {
        // 1) PUDDING_REPOSITORY_ROOT env var (highest priority)
        var envRoot = Environment.GetEnvironmentVariable("PUDDING_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
            return Path.GetFullPath(envRoot);

        // 2) Walk up from BaseDirectory up to 8 levels looking for repo markers
        var current = new DirectoryInfo(Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory));
        for (var depth = 0; depth < 8 && current is not null; depth++, current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, ".git"))
                || File.Exists(Path.Combine(current.FullName, "dev-up.py"))
                || File.Exists(Path.Combine(current.FullName, "checkpoint.json")))
            {
                return current.FullName;
            }
        }

        // 3) Final fallback: process current directory
        return Path.GetFullPath(Directory.GetCurrentDirectory());
    }

    /// <summary>
    /// Test-only: reset the cached WorkspaceRoot so the next access re-resolves.
    /// </summary>
    internal static void InvalidateWorkspaceRootCache()
    {
        var field = typeof(HostFileToolPaths).GetField(
            "s_workspaceRoot",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        if (field?.GetValue(null) is Lazy<string>)
        {
            field.SetValue(null, new Lazy<string>(ResolveWorkspaceRootInternal));
        }
    }

    public static string ResolveWorkspaceRoot(string? executionWorkingDirectory)
    {
        if (string.IsNullOrWhiteSpace(executionWorkingDirectory))
            return WorkspaceRoot;

        return Path.GetFullPath(executionWorkingDirectory);
    }

    /// <summary>
    /// 回执与报错里显示的路径：相对执行根；越出执行根则退回绝对路径。
    /// 不能拿缓存的 <see cref="WorkspaceRoot"/> 当基准 —— 部署目录里向上 8 层找不到仓库标记，
    /// 它会回落到进程 cwd（…\win-x64\core），与 fullPath 的解析基准不同，
    /// 于是产出 '..\..\..\..\Data\…' 这类调用方无法定位的路径（2026-11-26 运行时实测）。
    /// </summary>
    public static string RenderForReceipt(string fullPath, string? executionWorkingDirectory)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(ResolveWorkspaceRoot(executionWorkingDirectory), fullPath);
        }
        catch (ArgumentException)
        {
            return fullPath;
        }

        // 只有 '..' 本身或以 '..' + 分隔符开头才算越界；'..foo' 是合法文件名。
        var escapesBase = relative.Length >= 2
            && relative[0] == '.' && relative[1] == '.'
            && (relative.Length == 2
                || relative[2] == Path.DirectorySeparatorChar
                || relative[2] == Path.AltDirectorySeparatorChar);

        return escapesBase || Path.IsPathRooted(relative) ? fullPath : relative;
    }

    public static bool TryResolveInsideWorkspace(
        string path,
        out string fullPath,
        out string error,
        bool skipWorkspaceCheck = false,
        string? executionWorkingDirectory = null,
        bool isYoloMode = false)
    {
        fullPath = null!;
        error = null!;
        var requestedRoot = string.IsNullOrWhiteSpace(executionWorkingDirectory)
            ? WorkspaceRoot
            : executionWorkingDirectory;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Path is required.";
            return false;
        }

        try
        {
            var workspaceRoot = ResolveWorkspaceRoot(executionWorkingDirectory);
            fullPath = Path.GetFullPath(
                Path.IsPathRooted(path) ? path : Path.Combine(workspaceRoot, path));

            if (skipWorkspaceCheck)
                return true;

            var root = workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalized = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;

            // YOLO mode: degrade to warning and allow
            if (isYoloMode)
            {
                error = BuildYoloWarning(path, fullPath, workspaceRoot);
                return true;
            }

            error = BuildAccessDeniedError(path, workspaceRoot);
            return false;
        }
        catch (Exception ex)
        {
            error =
                $"Invalid path '{path}': {ex.Message}. " +
                $"Execution root: {requestedRoot}";
            return false;
        }
    }

    private static string BuildAccessDeniedError(string path, string workspaceRoot)
    {
        var isBinDirectory = workspaceRoot.IndexOf(
            Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) >= 0;

        var sb = new StringBuilder();
        sb.AppendLine($"Path '{path}' is outside the current execution root.");
        sb.AppendLine($"Current execution root: {workspaceRoot}");
        sb.AppendLine();
        sb.AppendLine("This typically happens when a sub-agent inherits the parent runtime process working directory");
        sb.AppendLine("(e.g. a build output bin/ directory) instead of the actual project workspace.");
        sb.AppendLine();
        sb.AppendLine("Recommendations:");
        sb.AppendLine("  1. When spawning a sub-agent, pass the target project/workspace directory as the");
        sb.AppendLine("     working_directory parameter so file operations resolve correctly.");
        sb.AppendLine("  2. Set the PUDDING_REPOSITORY_ROOT environment variable to the repository root");
        sb.AppendLine("     before starting the runtime.");

        if (isBinDirectory)
        {
            sb.AppendLine();
            sb.AppendLine("\u26a0 WARNING: The current execution root appears to be a build output (bin/) directory.");
            sb.AppendLine("This is the parent runtime's own binary directory. Do NOT build, write, or modify");
            sb.AppendLine("files inside it — doing so could corrupt or kill the running parent process.");
        }

        sb.AppendLine();
        sb.AppendLine("Examples:");
        sb.AppendLine("  terminal_start: { \"command\": \"dotnet build\", \"cwd\": \"E:/github/MyRepo\" }");
        sb.AppendLine("  file_write: pass working_directory via execution context pointing to the real workspace");

        return sb.ToString().TrimEnd();
    }

    private static string BuildYoloWarning(string path, string fullPath, string workspaceRoot)
    {
        return $"YOLO bypass: path '{path}' resolves to '{fullPath}' which is outside " +
               $"the execution root '{workspaceRoot}'. Operation allowed because runtime is in YOLO mode. " +
               $"Consider setting PUDDING_REPOSITORY_ROOT or passing working_directory to avoid this warning.";
    }
}

[Tool(
    id: "file_read",
    name: "Read file",
    description: "从宿主工作区读取 UTF-8 文本文件。Read a UTF-8 text file from the host workspace. 单次返回恒不超过 8 KiB（inline 预算按字节）；MaxChars 是窗口内的字符预算——与分页参数叠加时先定窗口再截字符，截断回执给出可直接照抄的 OffsetLines 续读位置。优先渐进读取：用 OffsetLines+LimitLines 从指定行继续，或用 TailLines 读末尾。",
    category: ToolCategory.FileSystem,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 40,
    CatalogPath = "文件/读写", ShortDescription = "读取文件")]
public sealed class FileReadTool : PuddingToolBase<FileReadArgs>
{
    private readonly FileChunkService _chunk;
    private readonly ILogger<FileReadTool> _logger;

    public FileReadTool()
        : this(NullLogger<FileReadTool>.Instance, new FileChunkService())
    {
    }

    public FileReadTool(ILogger<FileReadTool> logger)
        : this(logger, new FileChunkService())
    {
    }

    public FileReadTool(ILogger<FileReadTool> logger, FileChunkService chunk)
    {
        _logger = logger;
        _chunk = chunk;
    }

    /// <summary>guardrail 预览的行数上限（与 2026-08-22 的 400 行保持一致）。</summary>
    private const int GuardrailPreviewLines = 400;

    /// <summary>留给 GUARDRAIL 提示与 [META] 头的字节余量。</summary>
    private const int InlineReserveBytes = 512;

    /// <summary>
    /// file_read 单次 inline 返回的字节预算。必须严格小于
    /// <see cref="ToolResultContextPolicy.MaxInlineUtf8Bytes"/>：一旦超出，整条结果会被再次
    /// spill 成新 artifact，artifact 的 notice 又引导模型用 file_read 继续读——模型于是在
    /// 「读 artifact」与「生成 artifact」之间无限循环，永远无法读完。
    /// </summary>
    private static int InlineBudgetBytes => ToolResultContextPolicy.MaxInlineUtf8Bytes - InlineReserveBytes;

    /// <summary>
    /// 取前若干行，并保证 UTF-8 字节数不超预算（行数与字节取更严格者）。
    /// 至少返回一行：单行即超预算时按字节截断，避免模型什么都看不到。
    /// <paramref name="firstLineTruncated"/> 为真时，返回内容的首行**只剩前缀**。
    /// </summary>
    private static string TakeLinesWithinByteBudget(
        IReadOnlyList<string> lines, int maxLines, out int taken, out bool firstLineTruncated)
    {
        var budget = InlineBudgetBytes;
        var sb = new StringBuilder();
        var bytes = 0;
        taken = 0;
        // 2026-11-27：首行被切成半行时，本方法返回的内容**不是整行**，调用方不能按行偏移续读。
        firstLineTruncated = false;
        var cap = Math.Min(maxLines, lines.Count);
        for (var i = 0; i < cap; i++)
        {
            var line = lines[i];
            if (i == 0 && Encoding.UTF8.GetByteCount(line) > budget)
            {
                line = TruncateToUtf8Bytes(line, budget);
                firstLineTruncated = true;
            }

            var lineBytes = Encoding.UTF8.GetByteCount(line) + (i > 0 ? 1 : 0);
            if (i > 0 && bytes + lineBytes > budget)
                break;

            if (i > 0)
                sb.Append('\n');
            sb.Append(line);
            bytes += lineBytes;
            taken++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 窗口首行是否本身就超出 inline 字节预算。
    ///
    /// 2026-11-27：<c>DescribeMaxCharsTruncation</c> 的「预算比首行短」分支要分开两种情形，
    /// 而判据必须取**切片前**的窗口首行 —— <c>MaxChars</c> 截断会把首行切短，切片后再判会得出
    /// 「首行没超预算」，于是同一份文件只因请求的预算不同就给出自相矛盾的两种建议：
    /// 实测 20001 字节首行，<c>max_chars=3000</c> 得到「Raise max_chars to at least the length of
    /// one line」，而照做（<c>max_chars=20000</c>）得到的是「no max_chars value can deliver it」。
    /// 判据与 <see cref="TakeLinesWithinByteBudget"/> 完全一致（首行 UTF-8 字节数 &gt; 预算）。
    /// </summary>
    private static bool WindowFirstLineExceedsInlineBudget(string windowContent)
    {
        var newline = windowContent.IndexOf('\n');
        var firstLine = newline < 0 ? windowContent : windowContent[..newline];
        return Encoding.UTF8.GetByteCount(firstLine) > InlineBudgetBytes;
    }

    /// <summary>
    /// GUARDRAIL 尾串：续读位置只描述**已交付**内容。
    ///
    /// 2026-11-27：两处 GUARDRAIL 原先无条件写 <c>OffsetLines={taken}+LimitLines</c>，而
    /// <paramref name="takenLines"/> 在首行被切成半行时已把该行算作「已交付」。于是回执让人从
    /// 第 2 行续读，而第 1 行尚未交付的剩余内容无法用任何行偏移取回——单行文件更是指向一个
    /// 不存在的行（实测 20002 字节单行文件报 <c>continue from line 2</c>；20000 字节首行 +
    /// 19 行报同一句，第 1 行余下的 12320 字节永远读不到）。
    /// </summary>
    private static string DescribeGuardrailSuffix(int takenLines, bool firstLineTruncated)
    {
        if (firstLineTruncated)
            return $"Only the first {InlineBudgetBytes} bytes of line 1 were delivered; the rest of that line is not addressable — no argument of this tool resumes inside a line. Use TailLines for the end.";

        return $"Use OffsetLines={takenLines}+LimitLines to continue from line {takenLines + 1}, or TailLines for the end.";
    }

    /// <summary>
    /// 单次 inline 输出的最后一道字节闸门。
    ///
    /// 2026-11-14：<c>FullFile=true</c>、显式分页参数（HeadLines / TailLines / OffsetLines+LimitLines）
    /// 与 <c>MaxChars</c> 原先都会**绕过**行数 guardrail，于是同一条 21 KiB 结果被运行时二次
    /// spill 成新 artifact；artifact 的 notice 又引导模型 <c>file_read</c> —— 模型在「读 artifact」
    /// 与「生成 artifact」之间无限循环。实测 claude-sonnet-5-5 用 <c>FullFile=true</c> 读一个
    /// 4 行 / 21 KiB 的 artifact，32 请求 / 414 万 token 仍未收敛。
    ///
    /// 因此：行数是软约束（由调用方参数决定想读多少），**字节数是硬不变量**（永不超
    /// <see cref="InlineBudgetBytes"/>）。超预算时给出可直接照抄的续读位置。
    /// </summary>
    private static BoundedInlineBody BoundInlineBody(string body, int startLine)
    {
        var lines = body.Split('\n');
        var bounded = TakeLinesWithinByteBudget(lines, lines.Length, out var emittedLines, out var firstLineTruncated);
        // 2026-11-27：单行即超预算时 lines.Length == 1，「已交付行数 < 总行数」为假 ——
        // 旧判据会把这次截断当作「没截断」，正文被砍掉大半却一个字都不说。首行被切本身就是截断。
        var truncated = firstLineTruncated || emittedLines < lines.Length;
        if (!truncated)
            return new BoundedInlineBody(bounded, emittedLines, Truncated: false, FirstLineTruncated: false);

        var next = startLine + emittedLines;
        if (firstLineTruncated)
        {
            // 行偏移落不进一行中间：报 OffsetLines=next 会跳过这一行尚未交付的剩余内容。
            return new BoundedInlineBody(
                $"{bounded}\n... [TRUNCATED: line {startLine + 1} alone exceeds the {InlineBudgetBytes}-byte inline budget — only its first {Encoding.UTF8.GetByteCount(bounded)} bytes were delivered, and the rest of this line is not addressable: no argument of this tool resumes inside a line.]",
                emittedLines,
                Truncated: true,
                FirstLineTruncated: true);
        }

        return new BoundedInlineBody(
            $"{bounded}\n... [TRUNCATED: lines {startLine + 1}..{next} shown ({Encoding.UTF8.GetByteCount(bounded)} bytes, inline budget {InlineBudgetBytes}). Use OffsetLines={next}+LimitLines to continue from line {next + 1}.]",
            emittedLines,
            Truncated: true,
            FirstLineTruncated: false);
    }

    /// <summary>字节闸门的交付结果：正文、完整交付行数、是否截断、是否连首行都被切成半行。</summary>
    private readonly record struct BoundedInlineBody(
        string Body, int EmittedLines, bool Truncated, bool FirstLineTruncated);

    /// <summary>按 UTF-8 字节数截断字符串，不切断代理对。</summary>
    private static string TruncateToUtf8Bytes(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;

        var lo = 0;
        var hi = value.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Encoding.UTF8.GetByteCount(value.AsSpan(0, mid)) <= maxBytes)
                lo = mid;
            else
                hi = mid - 1;
        }
        if (lo > 0 && lo < value.Length && char.IsLowSurrogate(value[lo]))
            lo--;
        return value[..lo];
    }

    /// <summary>
    /// 2026-11-26：分页参数的越界与夹取必须出声。
    /// 旧行为有两种静默：<c>OffsetLines</c> 超过文件末尾、或 <c>LimitLines &lt;= 0</c> 时正文为空，
    /// 回执与「文件真的是空的」不可区分；<c>OffsetLines</c> 为负时被静默按 0 处理，返回的是文件开头。
    /// 两种都让调用方无法判断是自己给错了参数。
    /// 判据只看入参与总行数，小文件全读与大文件流式两条路径共用——分头实现正是本类历史上
    /// 同一个字段两种口径的成因（见下方 META 的两处 2026-11-26 注释）。
    /// <c>HeadLines</c>/<c>TailLines</c> 是「从一端取 N 行」的语义，N 超过总行数等于全取，不算异常。
    /// </summary>
    internal static string? DescribePagingAnomaly(
        int? offsetLines,
        int? limitLines,
        int? headLines,
        int? tailLines,
        int totalLines)
    {
        // 2026-11-27：HeadLines/TailLines 存在时，OffsetLines / LimitLines 不参与窗口计算。
        // 旧实现这里直接 return null —— 连「你给的另一个参数被丢弃了」都不说。实测：
        //   offset_lines=8 + tail_lines=3 → 返回 L8..L10（offset 被当成 0）
        //   limit_lines=2 + head_lines=5 → 返回 5 行（limit 被当成无穷）
        // 行为不变，只把「丢弃」说出来。
        if (headLines.HasValue || tailLines.HasValue)
        {
            var effective = headLines.HasValue
                ? $"HeadLines={headLines.Value}"
                : $"TailLines={tailLines.Value}";
            var ignored = new List<string>();

            if (headLines.HasValue && tailLines.HasValue)
            {
                ignored.Add($"TailLines={tailLines.Value} was ignored because HeadLines takes precedence.");
            }

            if (offsetLines.HasValue)
            {
                ignored.Add($"OffsetLines={offsetLines.Value} was ignored because the window is selected by {effective}.");
            }

            if (limitLines.HasValue)
            {
                ignored.Add($"LimitLines={limitLines.Value} was ignored because the window is selected by {effective}.");
            }

            return ignored.Count == 0 ? null : string.Join(" ", ignored);
        }

        var notes = new List<string>();
        if (offsetLines.HasValue)
        {
            if (offsetLines.Value < 0)
            {
                notes.Add($"OffsetLines={offsetLines.Value} is negative and was applied as 0, so the window starts at the first line.");
            }
            else if (offsetLines.Value >= totalLines)
            {
                var lastValid = Math.Max(0, totalLines - 1);
                notes.Add($"OffsetLines={offsetLines.Value} is at or beyond the end of the file ({totalLines} line(s), valid offset 0..{lastValid}), so no line was returned.");
            }
        }

        if (limitLines.HasValue && limitLines.Value <= 0)
        {
            notes.Add($"LimitLines={limitLines.Value} requests no line (must be >= 1), so the body is empty.");
        }

        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    /// <summary>
    /// 2026-11-27：<c>MaxChars</c> 截断必须说清「截的是哪个窗口」并给出续读位置。
    /// 旧文案只报「truncated at N chars, total T chars」，既没说是窗口内的 N 还是整个文件的 N，
    /// 也没给续读 <c>OffsetLines</c>（工具描述却承诺给了）。
    /// 续读位置按「已完整读过的换行数」算：截断点落在行中时，那一行会被重读一次而不会漏。
    /// </summary>
    internal static string DescribeMaxCharsTruncation(
        int maxChars, int windowStart, string truncatedContent, int? totalChars, int totalLines,
        int? deliveredLines = null, bool firstLineTruncated = false)
    {
        // 2026-11-27：两道预算同时生效时，续读位置必须以**实际交付**为准。
        // 旧实现只用 MaxChars 截断点算续读（此时内容尚未过 inline 字节闸门），
        // 于是同一条回执给出两个数字，前者的偏移跳过了一大段从未交付的行——
        // 实测 502 行文件 max_chars=20000：正文只给 156 行，续读却说 OffsetLines=408。
        var consumedLines = deliveredLines ?? truncatedContent.Count(c => c == '\n');
        var nextOffset = windowStart + consumedLines;
        var scope = totalChars.HasValue
            ? $"of this window; file has {totalChars.Value} chars / {totalLines} line(s)"
            : $"of this window; file has {totalLines} line(s)";

        // 2026-11-27：预算比首行还短时没有任何完整行交付，续读位置会原地不动 ——
        // 实测 max_chars=10 得到「continue with OffsetLines=0」，照做即得同一份回执（自我循环）。
        // 这种情况下给出偏移等于给出死路。
        // 2026-11-27：还要分开「预算比首行短」与「首行本身就超字节预算」两种情况 ——
        // 后者下任何 max_chars 都取不到那一行。实测 max_chars=20000 对 20000 字节首行仍得到
        // 「Raise max_chars to at least the length of one line」，而调用方已把预算给到等于行长，
        // 照做只会原地循环；此时唯一真话是「这一行用本工具的任何参数都读不全」。
        if (consumedLines == 0 && firstLineTruncated)
            return $"(requested max_chars={maxChars} chars {scope}, but the first line of this window alone exceeds the {InlineBudgetBytes}-byte inline budget: no max_chars value can deliver it, and no argument of this tool resumes inside a line.)";

        if (consumedLines == 0)
            return $"(requested max_chars={maxChars} chars {scope}, but no complete line fits in that budget: the first line of this window is longer, so OffsetLines={windowStart} would return this same output again. Raise max_chars to at least the length of one line.)";

        if (deliveredLines.HasValue)
            return $"(requested max_chars={maxChars} chars {scope}, but the {InlineBudgetBytes}-byte inline budget bound first; continue with OffsetLines={nextOffset}+LimitLines)";

        return $"(truncated at {maxChars} chars {scope}; continue with OffsetLines={nextOffset}+LimitLines)";
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        FileReadArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (context.SearchFiles is { } files)
            return files is ScopedCodeFiles code ? code.Read(args, ct) : ToolExecutionResult.Fail("Invalid file scope.");
        // file_read is low-risk read-only — always skip workspace boundary check
        if (!HostFileToolPaths.TryResolveInsideWorkspace(
                args.Path,
                out var fullPath,
                out var error,
                skipWorkspaceCheck: true,
                executionWorkingDirectory: context.WorkingDirectory))
            return ToolExecutionResult.Fail(error);

        if (!File.Exists(fullPath))
            return ToolExecutionResult.Fail(
                MissingPathDiagnostics.Append($"File not found: {args.Path}", args.Path, fullPath));

        try
        {
            var fileInfo = new FileInfo(fullPath);
            var isLargeFile = fileInfo.Length > FileChunkService.LargeFileByteThreshold;

            if (!isLargeFile)
            {
                // Fast path: small file — full read then post-hoc pagination
                var content = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct);
                var totalChars = content.Length;
                var newlineCount = content.Count(c => c == '\n');
                var endsWithNewline = content.Length > 0 && content[^1] == '\n';
                var totalLines = newlineCount + (endsWithNewline ? 0 : 1);

                // Logical lines: strip the single trailing empty entry a trailing newline produces.
                var lines = content.Split('\n');
                if (endsWithNewline && lines.Length > 0)
                    lines = lines[..^1];

                // 2026-11-26：META 的 size 同时给字符数与字节数。只给 chars 时，与大文件路径
                // （旧实现把 fileInfo.Length 冒充 chars，见下方 large 分支）对比会得出
                // 「chars == bytes」的错误结论。
                var meta = $"[META: size={totalChars} chars / {fileInfo.Length} bytes, lines={totalLines}, encoding=utf-8]";

                // Guardrail: auto-truncate large files when no explicit pagination or FullFile
                // 2026-11-27：MaxChars 本身就是调用方给的输出预算，等同显式分页——否则护栏先命中，
                // MaxChars 整段作废（实测：502 行文件传 max_chars=300 只会拿到 [GUARDRAIL] 预览）。
                // 2026-11-27：LimitLines 也算显式切片 —— 单独给 limit 的调用方要的是「前 N 行」，
                // 不是「整个文件」。不列入这里，护栏会先命中并把该参数一并作废。
                var hasExplicitSlice = args.HeadLines.HasValue || args.TailLines.HasValue || args.OffsetLines.HasValue || args.LimitLines.HasValue || args.MaxChars.HasValue;
                if (!hasExplicitSlice && args.FullFile != true && (totalLines > 300 || fileInfo.Length > 8_192))
                {
                    // 2026-08-22 模型倾向适配：窗口 120→400 行，减少同文件翻页重读。
                    // 2026-11-14 修正：400 行在宽行文件上可达 40 KiB，远超 ToolResultContextPolicy
                    // 的 8 KiB 注入上限；结果被再次 spill 成新 artifact，而 artifact 的 notice 又
                    // 引导模型 file_read —— 模型在「读 artifact」与「生成 artifact」之间无限循环
                    // （实测 28 请求 / 362 万 token 未收敛）。改为行数与字节预算双约束。
                    var preview = TakeLinesWithinByteBudget(lines, GuardrailPreviewLines, out var taken, out var firstLineTruncated);
                    return ToolExecutionResult.Ok(
                        $"{meta}\n{preview}\n... [GUARDRAIL: {totalLines} lines, {totalChars} chars — showing first {taken} lines ({Encoding.UTF8.GetByteCount(preview)} bytes, inline budget {InlineBudgetBytes}). {DescribeGuardrailSuffix(taken, firstLineTruncated)}]");
                }

                var windowStart = 0;

                if (args.HeadLines.HasValue)
                {
                    content = string.Join("\n", lines.Take(args.HeadLines.Value));
                }
                else if (args.TailLines.HasValue)
                {
                    windowStart = Math.Max(0, lines.Length - args.TailLines.Value);
                    content = string.Join("\n", lines.Skip(windowStart));
                }
                else if (args.OffsetLines.HasValue)
                {
                    var offset = Math.Max(0, args.OffsetLines.Value);
                    windowStart = offset;
                    if (offset >= lines.Length)
                    {
                        // Out-of-range offset: return empty (consistent with the large-file path).
                        content = string.Empty;
                    }
                    else
                    {
                        var limit = args.LimitLines ?? (lines.Length - offset);
                        content = string.Join("\n", lines.Skip(offset).Take(Math.Max(0, limit)));
                    }
                }
                else if (args.LimitLines.HasValue)
                {
                    // 2026-11-27：LimitLines 单独给出时同样是显式窗口（从首行起前 N 行）。
                    // 旧实现只有 OffsetLines 分支会读 LimitLines，于是 limit_lines 单独传入等于没传：
                    // 正文返回整个文件，而 LimitLines<=0 时的提示还写着「body is empty」——
                    // 回执与正文互相矛盾，调用方无法判断该信哪一个。实测 10 行文件：
                    //   limit_lines=2 → 全部 10 行、无任何提示
                    //   limit_lines=0 → 全部 10 行，却报「requests no line … so the body is empty」
                    windowStart = 0;
                    content = string.Join("\n", lines.Take(Math.Max(0, args.LimitLines.Value)));
                }

                // 2026-11-27：MaxChars 是「本次窗口」的字符预算，必须在窗口选定之后施加。
                // 旧实现把它排在分页分支之前直接 return，于是 max_chars 一旦触发截断，
                // OffsetLines/LimitLines/HeadLines/TailLines 全部作废，回执从文件第一行开始。
                string? maxCharsNotice = null;
                if (args.MaxChars.HasValue && content.Length > args.MaxChars.Value)
                {
                    // 2026-11-27：判据取切片前的窗口首行（见 WindowFirstLineExceedsInlineBudget）。
                    var firstLineOverBudget = WindowFirstLineExceedsInlineBudget(content);
                    content = content[..args.MaxChars.Value];
                    maxCharsNotice = DescribeMaxCharsTruncation(
                        args.MaxChars.Value, windowStart, content, totalChars, totalLines,
                        firstLineTruncated: firstLineOverBudget);
                }

                var boundedSmall = BoundInlineBody(content, windowStart);
                if (maxCharsNotice is not null && boundedSmall.Truncated)
                {
                    // 字节闸门先于 MaxChars 生效：续读位置改按实际交付的**完整**行数算（首行被切成半行时为 0）。
                    maxCharsNotice = DescribeMaxCharsTruncation(
                        args.MaxChars!.Value, windowStart, content, totalChars, totalLines,
                        boundedSmall.FirstLineTruncated ? 0 : boundedSmall.EmittedLines,
                        firstLineTruncated: boundedSmall.FirstLineTruncated);
                }
                var body = $"{meta}\n{boundedSmall.Body}";
                if (maxCharsNotice is not null)
                    body = $"{body}\n... {maxCharsNotice}";
                var paging = DescribePagingAnomaly(
                    args.OffsetLines, args.LimitLines, args.HeadLines, args.TailLines, totalLines);
                return ToolExecutionResult.Ok(paging is null ? body : $"{body}\n... [PAGING: {paging}]");
            }

            // Large file path: use FileChunkService for streaming reads
            var totalLinesLarge = await _chunk.CountLinesAsync(fullPath, ct);
            // 2026-11-26 修正：这里原先把 fileInfo.Length（字节数）写进了 `chars` 字段——
            // 于是同一字段在小文件路径是字符数、在大文件路径是字节数（阈值 100_000 字节），
            // 而调用方把 META 与文件长度对比时会「验证通过」并继续按 chars 理解。
            // 大文件不为报字符数再全量读一遍，所以只报字节，不冒充 chars。
            var totalBytesLarge = fileInfo.Length;
            var metaLarge = $"[META: size={totalBytesLarge} bytes, lines={totalLinesLarge}, encoding=utf-8]";

            // Guardrail: auto-truncate large files when no explicit pagination or FullFile
            // 2026-08-22 模型倾向适配：模型心智是"整文件"，120 行窗口导致实测同文件
            // 重读 8 次。预览放大到 400 行：≤400 行文件一次覆盖，大文件翻页次数降 70%。
            var hasExplicitSliceLarge = args.HeadLines.HasValue || args.TailLines.HasValue || args.OffsetLines.HasValue || args.LimitLines.HasValue || args.MaxChars.HasValue;
            if (!hasExplicitSliceLarge && args.FullFile != true && (totalLinesLarge > 300 || fileInfo.Length > 8_192))
            {
                var rawPreview = await _chunk.ReadChunkAsync(fullPath, 0, GuardrailPreviewLines, ct);
                // 同上：字节预算与行数取更严格者，否则会被二次 spill。
                var preview = TakeLinesWithinByteBudget(rawPreview.Split('\n'), GuardrailPreviewLines, out var takenLarge, out var firstLineTruncatedLarge);
                return ToolExecutionResult.Ok(
                    $"{metaLarge}\n{preview}\n... [GUARDRAIL: {totalLinesLarge} lines, {totalBytesLarge} bytes — showing first {takenLarge} lines ({Encoding.UTF8.GetByteCount(preview)} bytes, inline budget {InlineBudgetBytes}). {DescribeGuardrailSuffix(takenLarge, firstLineTruncatedLarge)}]");
            }


            var windowStartLarge = 0;
            string windowContent;
            if (args.HeadLines.HasValue)
            {
                windowContent = await _chunk.ReadChunkAsync(fullPath, 0, args.HeadLines.Value, ct);
            }
            else if (args.TailLines.HasValue)
            {
                windowStartLarge = Math.Max(0, totalLinesLarge - args.TailLines.Value);
                windowContent = await _chunk.ReadChunkAsync(fullPath, windowStartLarge, args.TailLines.Value, ct);
            }
            else if (args.OffsetLines.HasValue)
            {
                windowStartLarge = Math.Max(0, args.OffsetLines.Value);
                var limit = args.LimitLines ?? (totalLinesLarge - windowStartLarge);
                windowContent = await _chunk.ReadChunkAsync(fullPath, windowStartLarge, limit, ct);
            }
            else if (args.LimitLines.HasValue)
            {
                // 与上方小文件路径同一条语义：LimitLines 单独给出 = 从首行起前 N 行。
                windowContent = await _chunk.ReadChunkAsync(fullPath, 0, Math.Max(0, args.LimitLines.Value), ct);
            }
            else
            {
                // No pagination args on a large file — read all via chunk (full streaming)
                windowContent = await _chunk.ReadChunkAsync(fullPath, 0, totalLinesLarge, ct);
            }

            string? maxCharsNoticeLarge = null;
            if (args.MaxChars.HasValue && windowContent.Length > args.MaxChars.Value)
            {
                // 大文件路径不再为「准确字符总数」整篇读入：窗口已由 chunk 读出，预算只作用于窗口。
                _logger.LogWarning(
                    "[FileReadTool] MaxChars truncated a large-file window path={Path} max_chars={Max}",
                    args.Path, args.MaxChars.Value);
                var firstLineOverBudgetLarge = WindowFirstLineExceedsInlineBudget(windowContent);
                windowContent = windowContent[..args.MaxChars.Value];
                maxCharsNoticeLarge = DescribeMaxCharsTruncation(
                    args.MaxChars.Value, windowStartLarge, windowContent, totalChars: null, totalLinesLarge,
                    firstLineTruncated: firstLineOverBudgetLarge);
            }

            var boundedLarge = BoundInlineBody(windowContent, windowStartLarge);
            if (maxCharsNoticeLarge is not null && boundedLarge.Truncated)
            {
                maxCharsNoticeLarge = DescribeMaxCharsTruncation(
                    args.MaxChars!.Value, windowStartLarge, windowContent, totalChars: null, totalLinesLarge,
                    boundedLarge.FirstLineTruncated ? 0 : boundedLarge.EmittedLines,
                    firstLineTruncated: boundedLarge.FirstLineTruncated);
            }
            var bodyLarge = $"{metaLarge}\n{boundedLarge.Body}";
            if (maxCharsNoticeLarge is not null)
                bodyLarge = $"{bodyLarge}\n... {maxCharsNoticeLarge}";
            var pagingLarge = DescribePagingAnomaly(
                args.OffsetLines, args.LimitLines, args.HeadLines, args.TailLines, totalLinesLarge);
            return ToolExecutionResult.Ok(pagingLarge is null ? bodyLarge : $"{bodyLarge}\n... [PAGING: {pagingLarge}]");
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Fail($"Failed to read file '{args.Path}': {ex.Message}");
        }
    }
}

public sealed record FileReadArgs
{
    [ToolParam("Absolute or relative file path inside the host workspace.")]
    public required string Path { get; init; }

    [ToolParam("Optional maximum characters for this read window. Omit and use line pagination for progressive reads.")]
    public int? MaxChars { get; init; }

    [ToolParam("Read the first N lines. Highest priority pagination option.")]
    public int? HeadLines { get; init; }

    [ToolParam("Read the last N lines.")]
    public int? TailLines { get; init; }

    [ToolParam("0-based line offset to start reading from. Without LimitLines the read continues to the end of the file.")]
    public int? OffsetLines { get; init; }

    [ToolParam("Maximum lines to read. Alone it reads the first N lines; with OffsetLines it reads N lines from that offset.")]
    public int? LimitLines { get; init; }

    [ToolParam("Read as many lines as fit in one call (skips the default 400-line window). The 8 KiB inline byte budget still applies, so oversized results are truncated with a continuation offset.")]
    public bool? FullFile { get; init; }
}

[Tool(
    id: "file_write",
    name: "Write file",
    description: "在宿主工作区创建或覆盖 UTF-8 文本文件。【何时用】创建新文件或整体重写整个文件时使用；只改既有文件的局部内容时优先用 file_patch（增量修改，范围更小、不易误伤）。【怎么用】传 path（工作区内绝对/相对路径）+ content 即可；append=true 可追加到文件末尾而非覆盖；写入 Agent 私有目录必须提供 reason。【坑】是「覆盖」语义——覆盖已有文件前先用 file_read 确认当前内容；写入为无 BOM 的 UTF-8，不要期待文件头带 BOM；工作区外路径默认被拒（YOLO 模式除外）。Create or overwrite a UTF-8 text file in the host workspace — use for new files or full rewrites, prefer file_patch for incremental edits; pass path+content (append=true to append instead of overwrite, reason required for agent-private paths); overwrite is destructive so read the file first, output is UTF-8 without BOM, and paths outside the workspace are rejected unless YOLO mode.",
    category: ToolCategory.FileSystem,
    permission: ToolPermissionLevel.High,
    safety: ToolSafetyFlags.RequiresFileWrite | ToolSafetyFlags.Destructive,
    SortOrder = 42,
    CatalogPath = "文件/读写", ShortDescription = "写入文件")]
public sealed class FileWriteTool : PuddingToolBase<FileWriteArgs>
{
    private readonly PuddingDataPaths _dataPaths;
    private readonly AuditLogger _audit;
    private readonly ILogger<FileWriteTool> _logger;

    /// <summary>
    /// 严格 UTF-8（不带 BOM，非法字节抛 <see cref="DecoderFallbackException"/>）。
    /// append 语义是「读整个文件 + 追加 + 整体重写」；若用宽松解码，原文件里的非法字节
    /// 会被静默替换成 U+FFFD 再落盘 —— 等于无提示地销毁用户原有字节。宁可直写失败。
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public FileWriteTool()
        : this(CreateDefaultDataPaths(), new AuditLogger(CreateDefaultDataPaths()), NullLogger<FileWriteTool>.Instance)
    {
    }

    public FileWriteTool(ILogger<FileWriteTool> logger)
        : this(CreateDefaultDataPaths(), new AuditLogger(CreateDefaultDataPaths()), logger)
    {
    }

    public FileWriteTool(PuddingDataPaths dataPaths, AuditLogger audit, ILogger<FileWriteTool> logger)
    {
        _dataPaths = dataPaths;
        _audit = audit;
        _logger = logger;
    }

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        FileWriteArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (!HostFileToolPaths.TryResolveInsideWorkspace(
                args.Path,
                out var fullPath,
                out var error,
                skipWorkspaceCheck: context.IsYoloMode,
                executionWorkingDirectory: context.WorkingDirectory,
                isYoloMode: context.IsYoloMode))
        {
            _audit.Write(OperationZone.External, "file_write", context.AgentInstanceId,
                args.Path, args.Reason, false, 0, context.Trace);
            return Task.FromResult(ToolExecutionResult.Fail(error));
        }

        var zone = OperationZoneClassifier.ClassifyPath(
            fullPath, _dataPaths, context.WorkspaceId, context.AgentInstanceId);

        if (zone == OperationZone.AgentPrivate && string.IsNullOrWhiteSpace(args.Reason))
        {
            _audit.Write(zone, "file_write", context.AgentInstanceId,
                args.Path, args.Reason, false, 0, context.Trace);
            return Task.FromResult(ToolExecutionResult.Fail(
                "Writing agent private files requires a 'reason' parameter. Please explain the purpose of this write."));
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tmpPath = fullPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
            if (args.Append == true && File.Exists(fullPath))
            {
                // 严格解码：见 StrictUtf8 注释。非法字节必须让本次写入失败，而不能被静默替换。
                var existing = StrictUtf8.GetString(File.ReadAllBytes(fullPath));
                File.WriteAllText(tmpPath, existing + (args.Content ?? string.Empty), new UTF8Encoding(false));
            }
            else
            {
                File.WriteAllText(tmpPath, args.Content ?? string.Empty, new UTF8Encoding(false));
            }
            File.Move(tmpPath, fullPath, overwrite: true);

            _logger.LogInformation("[FileWriteTool] path={Path} append={Append}", fullPath, args.Append);
            _audit.Write(zone, "file_write", context.AgentInstanceId,
                args.Path, args.Reason, true, sw.ElapsedMilliseconds, context.Trace);
            // 回执必须带**实际落盘路径**。args.Path 可能是相对路径，它相对的是执行工作目录 /
            // 工作区根（见 HostFileToolPaths.TryResolveInsideWorkspace），与调用方心里的根未必一致；
            // 只回显入参时「写到了哪儿」在回执里看不出来。实测踩过：写 temp/x.ps1 以为落在仓库根，
            // 实际落在工作区根，随后按仓库根找不到文件，还误判成工具没写。
            var writtenTarget = string.Equals(args.Path, fullPath, StringComparison.Ordinal)
                ? fullPath
                : $"{fullPath} (resolved from '{args.Path}')";
            return Task.FromResult(ToolExecutionResult.Ok($"Wrote {writtenTarget}"));
        }
        catch (DecoderFallbackException)
        {
            _audit.Write(zone, "file_write", context.AgentInstanceId,
                args.Path, args.Reason, false, sw.ElapsedMilliseconds, context.Trace);
            return Task.FromResult(ToolExecutionResult.Fail(
                $"Refusing to append to '{args.Path}': the file is not valid UTF-8. " +
                "Rewriting it would silently replace its bytes with U+FFFD. " +
                "Convert the file to UTF-8 first, or write the whole file explicitly."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[FileWriteTool] failed path={Path}", fullPath);
            _audit.Write(zone, "file_write", context.AgentInstanceId,
                args.Path, args.Reason, false, sw.ElapsedMilliseconds, context.Trace);
            return Task.FromResult(ToolExecutionResult.Fail($"Failed to write file '{args.Path}': {ex.Message}"));
        }
    }

    private static PuddingDataPaths CreateDefaultDataPaths() =>
        PuddingDataPaths.FromRoot(Path.Combine(HostFileToolPaths.WorkspaceRoot, "temp", "tool-audit-data"));
}

public sealed record FileWriteArgs
{
    [ToolParam("Absolute or relative file path inside the host workspace.")]
    public required string Path { get; init; }

    [ToolParam("Text content to write.")]
    public required string Content { get; init; }

    [ToolParam("Reason for writing this file. Required when writing to agent private directory.")]
    public string? Reason { get; init; }

    [ToolParam("Append content to end of file instead of overwriting.")]
    public bool? Append { get; init; }
}

[Tool(
    id: "list_dir",
    name: "List directory",
    description: "返回宿主工作区目录的结构化清单。需要文件名和元数据时优先使用此工具而非 shell ls/dir。默认排除 bin/obj/node_modules/.git/dist 等构建与依赖目录（与 search_grep 同源）；需要全量时设 include_noise_dirs=true，相当于 ls -a。max_entries 默认 100、上限 2000（低于 1 会被夹取到 1，两端夹取都写进 MaxEntriesNotice）；recursive=true 在大目录上会产生大量条目并可能触发截断，优先用 pattern 收窄。Truncated 表示**确有条目被省略**：工具会多探一条（上限 +1）来区分「恰好 N 条」与「还有更多」，因此条目数恰好等于上限时 Truncated 为 false；确有省略时 Count 等于上限且 Truncated 为 true，此时把 max_entries 调大再列一次（上限 2000；超顶会被夹取并在结果 MaxEntriesNotice 里说明），或用 pattern 收窄。Return a structured listing for a directory in the host workspace. Prefer this over shell ls/dir when the agent needs file names and metadata.",
    category: ToolCategory.FileSystem,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 39,
    CatalogPath = "文件/检索", ShortDescription = "列出目录")]
public sealed class ListDirectoryTool : PuddingToolBase<ListDirectoryArgs>
{
    // 硬顶单一真源：夹取时要在结果里说明，否则描述里「调大 max_entries」会变成做不到的动作。
    internal const int MaxEntriesCeiling = 2_000;

    // ADR-089 U4-4 D4: list_dir 原先只排除 4 个名字（.git/bin/obj/node_modules），
    // 与 search_grep / 索引侧不一致 —— 这正是「同一目录有的工具忽略、有的不忽略」的根因之一。
    // 现在派生自单一真源。
    private static IReadOnlySet<string> s_defaultExcludedDirectories => PathNoiseRules.DirectoryNames;

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        ListDirectoryArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (context.SearchFiles is { } files)
            return Task.FromResult(files is ScopedCodeFiles code ? code.List(args, ct) : ToolExecutionResult.Fail("Invalid directory scope."));
        var path = string.IsNullOrWhiteSpace(args.Path) ? "." : args.Path;
        if (!HostFileToolPaths.TryResolveInsideWorkspace(
                path,
                out var fullPath,
                out var error,
                executionWorkingDirectory: context.WorkingDirectory,
                isYoloMode: context.IsYoloMode))
            return Task.FromResult(ToolExecutionResult.Fail(error));

        if (!Directory.Exists(fullPath))
            return Task.FromResult(ToolExecutionResult.Fail(
                MissingPathDiagnostics.Append($"Directory not found: {path}", path, fullPath)));

        var recursive = args.Recursive == true;
        var includeHidden = args.IncludeHidden == true;
        var includeNoiseDirs = args.IncludeNoiseDirs == true;
        var requestedMaxEntries = args.MaxEntries;
        var maxEntries = Math.Clamp(requestedMaxEntries ?? 100, 1, MaxEntriesCeiling);
        // 两端夹取都要说明（2026-11-16 / 2026-11-26）：描述里写着「把 max_entries 调大再列一次」，
        // 但超过 2000 会被夹取，那个动作已经做不到了；而低于下限时调用方拿到的是 1 条而不是自己
        // 要的那个数，不说明就成了静默增量。
        var maxEntriesNotice = requestedMaxEntries switch
        {
            > MaxEntriesCeiling =>
                $"max_entries={requestedMaxEntries} exceeds the hard ceiling {MaxEntriesCeiling} and was clamped; if the listing is truncated, narrow with pattern or a subdirectory instead (raising max_entries cannot return more)",
            < 1 =>
                $"max_entries={requestedMaxEntries} is below the minimum 1 and was clamped to 1; max_entries cannot request an empty listing — use pattern to filter instead",
            _ => null,
        };
        var pattern = string.IsNullOrWhiteSpace(args.Pattern) ? "*" : args.Pattern;
        var entries = new List<ListDirectoryEntry>();

        try
        {
            // 多探一条：只有确实还存在第 N+1 条时才置 Truncated；恰好 N 条不算被截断。
            // 代价 O(cap+1)，与原来的 O(cap) 同阶，不需要扫整棵目录树。
            Walk(fullPath, fullPath, recursive, includeHidden, includeNoiseDirs, pattern, maxEntries + 1, entries, ct);
            var truncated = entries.Count > maxEntries;
            if (truncated)
                entries.RemoveRange(maxEntries, entries.Count - maxEntries);
            // 与 file_write / file_patch 用同一个渲染器：越出执行根时退回绝对路径，否则调用方
            // 拿到 '..\..\..\CodeProject\…' 这种只能自己数的路径（2026-11-26 实测）。
            var payload = new ListDirectoryResult(
                HostFileToolPaths.RenderForReceipt(fullPath, context.WorkingDirectory),
                entries.Count,
                truncated,
                entries,
                maxEntriesNotice);
            return Task.FromResult(ToolExecutionResult.Ok(JsonSerializer.Serialize(payload)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolExecutionResult.Fail($"Failed to list directory '{path}': {ex.Message}"));
        }
    }

    private static void Walk(
        string root,
        string directory,
        bool recursive,
        bool includeHidden,
        bool includeNoiseDirs,
        string pattern,
        int budget,
        List<ListDirectoryEntry> entries,
        CancellationToken ct)
    {
        if (entries.Count >= budget)
            return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(directory).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();

            var attributes = File.GetAttributes(entry);
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
            var name = Path.GetFileName(entry);
            var isHidden = attributes.HasFlag(FileAttributes.Hidden) || name.StartsWith(".", StringComparison.Ordinal);

            if (!includeHidden && isHidden)
                continue;

            if (!includeNoiseDirs && isDirectory && s_defaultExcludedDirectories.Contains(name))
                continue;

            var relativePath = Path.GetRelativePath(root, entry);
            var matchesPattern = isDirectory || FileSearchPatternMatcher.MatchesFileOrPath(relativePath, pattern);

            if (matchesPattern)
            {
                var info = new FileInfo(entry);
                entries.Add(new ListDirectoryEntry(
                    relativePath,
                    name,
                    isDirectory ? "directory" : "file",
                    isDirectory ? null : info.Length,
                    File.GetLastWriteTimeUtc(entry)));

                if (entries.Count >= budget)
                    return;
            }

            if (recursive && isDirectory)
                Walk(root, entry, recursive, includeHidden, includeNoiseDirs, pattern, budget, entries, ct);
        }
    }
}

public sealed record ListDirectoryArgs
{
    [ToolParam("Directory path relative to the host workspace. Default: current workspace root.")]
    public string? Path { get; init; }

    [ToolParam("When true, recursively list child directories. Default: false.")]
    public bool? Recursive { get; init; }

    [ToolParam("Maximum entries to return. Default: 100, max: 2000.")]
    public int? MaxEntries { get; init; }

    [ToolParam("When true, include hidden files and directories. Default: false.")]
    public bool? IncludeHidden { get; init; }

    [ToolParam("When true, also return entries under noise directories (bin, obj, node_modules, .git, dist, ...). Default: false — same contract as ls vs ls -a. Use it when you must prove what actually exists under a build or output directory.")]
    public bool? IncludeNoiseDirs { get; init; }

    [ToolParam("Optional glob-like pattern for file names or relative paths. Directories are still returned so recursive results retain structure.")]
    public string? Pattern { get; init; }
}

public sealed record ListDirectoryEntry(
    string Path,
    string Name,
    string Type,
    long? SizeBytes,
    DateTime LastWriteTimeUtc);

public sealed record ListDirectoryResult(
    string Path,
    int Count,
    bool Truncated,
    IReadOnlyList<ListDirectoryEntry> Entries,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? MaxEntriesNotice = null);

[Tool(
    id: "apply_patch",
    name: "Apply patch",
    description: "对宿主工作区中的一个或多个现有文件应用统一差异补丁（unified diff），用于多区块或多文件编辑。",
    category: ToolCategory.FileSystem,
    permission: ToolPermissionLevel.High,
    safety: ToolSafetyFlags.RequiresFileWrite | ToolSafetyFlags.Destructive,
    SortOrder = 46,
    CatalogPath = "文件/读写", ShortDescription = "应用统一补丁")]
public sealed class ApplyPatchTool : PuddingToolBase<ApplyPatchArgs>
{
    private readonly PuddingDataPaths _dataPaths;
    private readonly AuditLogger _audit;

    public ApplyPatchTool()
        : this(CreateDefaultDataPaths(), new AuditLogger(CreateDefaultDataPaths()))
    {
    }

    public ApplyPatchTool(PuddingDataPaths dataPaths, AuditLogger audit)
    {
        _dataPaths = dataPaths;
        _audit = audit;
    }

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        ApplyPatchArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.PatchText))
            return Task.FromResult(ToolExecutionResult.Fail("patch_text is required."));

        return Task.FromResult(UnifiedDiffPatchRunner.Apply(
            args.PatchText,
            args.Reason,
            args.DryRun,
            context,
            _dataPaths,
            _audit,
            "apply_patch"));
    }

    private static PuddingDataPaths CreateDefaultDataPaths() =>
        PuddingDataPaths.FromRoot(Path.Combine(HostFileToolPaths.WorkspaceRoot, "temp", "tool-audit-data"));
}

public sealed record ApplyPatchArgs
{
    [ToolParam("Unified diff text to apply transactionally to existing files.")]
    [JsonPropertyName("patch_text")]
    public required string PatchText { get; init; }

    [ToolParam("Reason for applying this patch. Required when patching agent private files.")]
    public string? Reason { get; init; }

    [ToolParam("If true, return diff preview without modifying files. Default: false (changes are applied directly; set true to preview only).")]
    public bool? DryRun { get; init; }
}
