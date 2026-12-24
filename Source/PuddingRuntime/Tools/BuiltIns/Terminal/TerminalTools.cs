using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingCode.Tools.Definitions;

namespace PuddingRuntime.Services.Tools;

internal static class TerminalToolJson
{
    public const int DefaultPreviewLines = 120;
    public const int DefaultPreviewChars = 4_000;
    public const int DefaultReadLines = 200;
    public const int DefaultReadChars = 8_000;

    /// <summary>默认预览模式：头部保留行数。</summary>
    public const int DefaultPreviewHeadLines = 20;
    /// <summary>默认预览模式：尾部保留行数。</summary>
    public const int DefaultPreviewTailLines = 5;
    /// <summary>默认预览模式：单次读取字符上限（头/尾各自）。</summary>
    public const int DefaultPreviewReadChars = 2_000;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);

    public static TerminalJobDto ToJobDto(TerminalProcessInfo info) => new()
    {
        JobId = info.ProcessId,
        ProcessId = info.ProcessId,
        OsProcessId = info.OsProcessId,
        SessionId = info.SessionId,
        Command = info.Command,
        Cwd = info.WorkingDir,
        StartedAt = info.StartedAt,
        Status = info.Status.ToString(),
        ExitCode = info.ExitCode,
    };

    public static TerminalOutputDto ToOutputDto(TerminalOutputSnapshot snapshot, string? omittedDiagnostic = null)
    {
        var output = string.Join(Environment.NewLine, snapshot.Lines);
        var evidence = omittedDiagnostic ?? output;
        var expectedNoMatch = HarnessToolCompatibilityAdapter.IsExpectedNoMatchExit(
            snapshot.Process.Command,
            snapshot.Process.ExitCode ?? 0,
            evidence);
        var job = ToJobDto(snapshot.Process);
        if (expectedNoMatch)
            job = job with { Status = "NoMatch" };

        return new TerminalOutputDto
        {
            Job = job,
            Offset = snapshot.Offset,
            NextOffset = snapshot.NextOffset,
            TotalLines = snapshot.TotalLines,
            Truncated = snapshot.Truncated,
            CommandFailed = IsCommandFailed(snapshot.Process, evidence),
            Output = output,
            Lines = snapshot.Lines,
            Handle = snapshot.Truncated ? ToOutputHandle(snapshot) : null,
            Recovery = ToRecoveryDto(snapshot.Process, evidence),
        };
    }

    public static TerminalOutputHandleDto ToOutputHandle(TerminalOutputSnapshot snapshot) => new()
    {
        Kind = "terminal_output",
        JobId = snapshot.Process.ProcessId,
        Offset = snapshot.Offset,
        NextOffset = snapshot.NextOffset,
        TotalLines = snapshot.TotalLines,
        ReadTool = "terminal_read",
        ReadArgs = new TerminalReadArgsDto
        {
            JobId = snapshot.Process.ProcessId,
            FromOffset = snapshot.NextOffset,
        },
    };

    public static TerminalProcessInfo? FindJob(
        ITerminalProcessManager manager,
        ToolExecutionContext context,
        string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return null;

        return manager.ListProcesses(context.SessionId)
            .FirstOrDefault(p => p.ProcessId.Equals(jobId.Trim(), StringComparison.Ordinal));
    }

    public static string NextAction(TerminalOutputSnapshot snapshot, string runningAction, string completedAction)
    {
        if (snapshot.Truncated)
            return "Output was truncated. Use terminal_read with handle.read_args to read the next slice without rerunning the command.";

        var output = string.Join(Environment.NewLine, snapshot.Lines);
        if (IsCommandFailed(snapshot.Process, output))
            return "Command exited with a non-zero exit_code. Do not blindly rerun the same command unchanged. Diagnose the output first; rerun only when retry/restart is intentional or after changing command, inputs, cwd, environment, or timing.";

        if (HarnessToolCompatibilityAdapter.IsExpectedNoMatchExit(
                snapshot.Process.Command,
                snapshot.Process.ExitCode ?? 0,
                output))
        {
            return "Command completed with status=no_match. rg/grep exit_code 1 is a normal no-match result; change the query or scope only when the task requires it.";
        }

        return snapshot.Process.Status == TerminalProcessStatus.Running
            ? runningAction
            : completedAction;
    }

    private static bool IsCommandFailed(TerminalProcessInfo process, string? output)
        => !HarnessToolCompatibilityAdapter.IsExpectedNoMatchExit(
               process.Command,
               process.ExitCode ?? 0,
               output)
           && (process.Status == TerminalProcessStatus.Failed
               || process.ExitCode is int exitCode && exitCode != 0);

    private static TerminalRecoveryDto? ToRecoveryDto(TerminalProcessInfo process, string? output)
    {
        if (!IsCommandFailed(process, output))
            return null;

        return new TerminalRecoveryDto
        {
            BlindRerunSameCommand = false,
            RepeatSameCommandRequiresReason = true,
            Reason = "The terminal command failed. Repeating the identical command without new information is unlikely to make progress.",
            Instruction = "Explain the failure from the output. Retry the same command only when the task requires a restart/retry or state may have changed; otherwise correct the command or inputs, or stop with FAILED if blocked.",
        };
    }
}

/// <summary>Starts a job and briefly collects its result before yielding long-running work.</summary>
[Tool(
    id: "terminal_start",
    name: "Terminal start",
    description: "启动终端任务，默认最多等待 1000ms，让短命令在同一次调用返回结果；yield_time_ms=0 立即返回，上限 10000（超限会被夹取，并在结果 yield_time_notice 里说明）。Windows 默认使用 pwsh 7（与 shell 工具同一套解析：pwsh 7 > Windows PowerShell 5.1 > cmd），其他系统用 bash；需要 CMD 专有语法（如 cd /d）时显式传 shell=cmd。目录放 cwd。只有返回 job.status=Running 时才用 terminal_wait，from_offset 传 output.next_offset；构建/测试 wait_seconds 180-600，避免短等待反复轮询。",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.High,
    safety: ToolSafetyFlags.RequiresShell,
    SortOrder = 30,
    CatalogPath = "终端/后台任务", ShortDescription = "启动终端任务")]
public sealed class TerminalStartTool : PuddingToolBase<TerminalStartArgs, TerminalStartResult>
{
    private readonly ITerminalProcessManager _processManager;
    private readonly ITerminalCommandPolicy _commandPolicy;
    private readonly ILogger<TerminalStartTool> _logger;

    /// <summary>
    /// 将 yield_time_ms 夹取到 [0, 10000]，缺省 1000。
    /// 抽成纯函数：它替掉了原来不可测的抛错分支，而那条路径曾把整个子代理回合炸死。
    /// </summary>
    internal static int ClampYieldTimeMs(int? requested) => Math.Clamp(requested ?? 1_000, 0, 10_000);

    public TerminalStartTool(
        ITerminalProcessManager processManager,
        ILogger<TerminalStartTool> logger,
        ITerminalCommandPolicy? commandPolicy = null)
    {
        _processManager = processManager;
        _commandPolicy = commandPolicy ?? DefaultTerminalCommandPolicy.Instance;
        _logger = logger;
    }

    protected override async Task<TerminalStartResult> ExecuteCoreAsync(
        TerminalStartArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.Command))
            throw new InvalidOperationException("command is required.");

        // 超出范围不再抛异常：调用方几乎总是想用它「等长任务」（构建/测试），
        // 而 terminal_start 只收集初始窗口。抛错会让整个调用回合报废。
        // 夹取后调用仍能拿到可用结果，超限意图交给 terminal_wait 承接。
        var yieldTimeMs = ClampYieldTimeMs(args.YieldTimeMs);
        var yieldTimeNotice = args.YieldTimeMs is < 0 or > 10_000
            ? $"yield_time_ms={args.YieldTimeMs} is outside [0, 10000] and was clamped to {yieldTimeMs}. terminal_start only collects the initial window; use terminal_wait with wait_seconds 0-600 for long builds or tests."
            : null;
        if (yieldTimeNotice is not null)
        {
            _logger.LogWarning(
                "[TerminalStartTool] yield_time_ms={Requested} out of range, clamped to {Clamped}. "
                + "Use terminal_wait with wait_seconds (0-600) to wait for long builds or tests.",
                args.YieldTimeMs,
                yieldTimeMs);
        }

        try
        {
            _commandPolicy.EnsureAllowed(args.Command, context.IsYoloMode);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                "[TerminalStartTool] Security blocked session={Session} yolo={Yolo} cmd={Cmd}: {Reason}",
                context.SessionId,
                context.IsYoloMode,
                args.Command[..Math.Min(args.Command.Length, 100)],
                ex.Message);
            throw;
        }

        var cwd = string.IsNullOrWhiteSpace(args.Cwd)
            ? (context.WorkingDirectory ?? Directory.GetCurrentDirectory())
            : args.Cwd.Trim();

        if (!Directory.Exists(cwd))
            throw new InvalidOperationException($"working directory does not exist: {cwd}");

        TerminalProcessInfo info;
        try
        {
            info = await _processManager.StartAsync(context.SessionId, args.Command.Trim(), cwd, ct, args.Shell);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[TerminalStartTool] Start failed session={Session} cwd={Cwd} cmd={Cmd}",
                context.SessionId,
                cwd,
                args.Command[..Math.Min(args.Command.Length, 100)]);
            throw new InvalidOperationException($"failed to start terminal job: {ex.Message}");
        }

        var elapsed = Stopwatch.StartNew();
        TerminalOutputSnapshot? snapshot;
        do
        {
            snapshot = await _processManager.ReadOutputAsync(
                info.ProcessId,
                offset: 0,
                maxLines: args.MaxOutputLines ?? TerminalToolJson.DefaultPreviewLines,
                maxChars: args.MaxOutputChars ?? TerminalToolJson.DefaultPreviewChars,
                ct);
            if (snapshot is null || snapshot.Process.Status != TerminalProcessStatus.Running
                || snapshot.Truncated || elapsed.ElapsedMilliseconds >= yieldTimeMs)
                break;

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(yieldTimeMs - elapsed.ElapsedMilliseconds, 0, 50)), ct);
        } while (true);

        var output = snapshot is null ? null : TerminalToolJson.ToOutputDto(snapshot);

        return new TerminalStartResult
        {
            Job = output?.Job ?? TerminalToolJson.ToJobDto(info),
            YieldTimeNotice = yieldTimeNotice,
            Output = output,
            NextAction = snapshot is null
                ? "Call terminal_wait once with job_id and wait_seconds sized to the expected runtime (builds/tests: 180-600); it blocks until the job exits. Do not poll with short waits."
                : TerminalToolJson.NextAction(
                    snapshot,
                    "Call terminal_wait once with job_id, from_offset=output.next_offset, and wait_seconds sized to the expected runtime (builds/tests: 180-600). Do not poll with short waits.",
                    "Job already completed. Use the exit_code and output to continue."),
        };
    }

    /// <summary>
    /// terminal_start 的展示投影声明（tool-owned presentation）：kind=terminal，
    /// meta 取参数里的 command/cwd，结果阶段用 job 快照补齐 job_id/exit_code。
    /// </summary>
    public static ToolPresentationIntent? Present(ToolPresentationInput input)
        => TerminalToolPresentation.Present(input, commandFromArgs: true);
}

/// <summary>Blocks on a background terminal job until it exits, output saturates the preview cap, or the wait deadline.</summary>
/// <remarks>只读轮询：仅读取既有 job 的输出快照，不执行命令、不写文件。经用户指示（2026-08-27）由 High 降为 Low，归类 AutoAllowed 免运行时审批。</remarks>
[Tool(
    id: "terminal_wait",
    name: "Terminal wait",
    description: "阻塞等待后台终端任务：直到任务退出、输出超过预览上限（返回截断句柄）或 wait_seconds 超时，默认预览增量末尾 80 行、错误摘要和日志路径。full=true 获取完整增量，指定 max_lines/max_chars 可按原顺序分页。每次工具调用都消耗一个完整模型轮——按预期耗时设置 wait_seconds（构建/测试类 180-600 秒），禁止 1-2 秒式反复轮询。取消等待不会杀死任务，请用 terminal_cancel 停止任务。",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 31,
    CatalogPath = "终端/后台任务", ShortDescription = "等待终端任务")]
public sealed class TerminalWaitTool : PuddingToolBase<TerminalWaitArgs, TerminalWaitResult>
{
    private const int TailSize = 80;
    private const int PreviewChars = 3200;
    private readonly ITerminalProcessManager _processManager;
    private readonly PuddingDataPaths? _paths;

    public TerminalWaitTool(ITerminalProcessManager processManager, PuddingDataPaths? paths = null)
    {
        _processManager = processManager;
        _paths = paths;
    }

    protected override async Task<TerminalWaitResult> ExecuteCoreAsync(
        TerminalWaitArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var job = TerminalToolJson.FindJob(_processManager, context, args.JobId);
        if (job is null)
            throw new InvalidOperationException($"terminal job not found in this session: {args.JobId}");

        var fromOffset = Math.Max(0, args.FromOffset ?? 0);
        var waitSeconds = Math.Clamp(args.WaitSeconds ?? 60, 0, 600);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(waitSeconds);
        TerminalOutputSnapshot? snapshot = null;

        do
        {
            snapshot = await _processManager.ReadOutputAsync(
                job.ProcessId,
                fromOffset,
                args.MaxLines ?? TerminalToolJson.DefaultPreviewLines,
                args.MaxChars ?? TerminalToolJson.DefaultPreviewChars,
                ct);

            if (snapshot is null)
                throw new InvalidOperationException($"terminal job disappeared before output could be read: {args.JobId}");

            // 阻塞语义（2026-08-22 能耗修复）：等待任务退出或输出超过预览上限，
            // 不再因“出现任何新输出”提前返回。旧语义把流式构建拆成一堆 200ms
            // 级的完整模型轮——全库 6,040 个纯轮询轮、约 16% 的 token 消耗。
            if (snapshot.Process.Status != TerminalProcessStatus.Running || snapshot.Truncated)
                break;

            if (DateTimeOffset.UtcNow >= deadline)
                break;

            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        } while (true);

        var result = args.MaxLines is null && args.MaxChars is null
            ? await ProjectWaitAsync(snapshot, args.Full, ct)
            : TerminalToolJson.ToOutputDto(snapshot);
        return new TerminalWaitResult
        {
            Result = result,
            NextAction = result.Truncated && result.NextOffset == result.TotalLines
                ? "Preview only. Use terminal_read with handle.read_args for omitted output or terminal_wait with full=true."
                : TerminalToolJson.NextAction(
                    snapshot with { Truncated = result.Truncated, Lines = result.Lines ?? snapshot.Lines },
                    "Job is still running after wait_seconds. Call terminal_wait again with a larger wait_seconds (up to 600) sized to the expected runtime instead of short repeated polls — every tool call costs a full model round. Use terminal_cancel to stop the job.",
                    "Job is no longer running. Use the exit_code and output to continue."),
        };
    }

    // The poll cap is a wake condition, not the end of the log. Page only up to
    // the captured watermark so a streaming writer cannot prolong this wait.
    private async Task<TerminalOutputDto> ProjectWaitAsync(TerminalOutputSnapshot snapshot, bool full, CancellationToken ct)
    {
        var page = snapshot;
        var tail = new Queue<string>(TailSize);
        var errors = new List<string>(3);
        // A missing search executable/file must not turn into "NoMatch" when
        // its diagnostic drops off the tail.
        var search = HarnessToolCompatibilityAdapter.IsExpectedNoMatchExit(
            snapshot.Process.Command, snapshot.Process.ExitCode ?? 0, "");
        string? omittedDiagnostic = null;
        var next = snapshot.Offset;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var line in page.Lines)
            {
                if (next >= snapshot.TotalLines) break;
                if (!full && tail.Count == TailSize)
                {
                    var omitted = tail.Dequeue();
                    if (search && omittedDiagnostic == null &&
                        !HarnessToolCompatibilityAdapter.IsExpectedNoMatchExit(snapshot.Process.Command, 1, omitted))
                        omittedDiagnostic = omitted;
                    if (errors.Count < 3 && (omitted == omittedDiagnostic || IsDiagnostic(omitted)))
                        errors.Add(Clip(omitted, 200));
                }
                tail.Enqueue(line);
                next++;
            }
            if (next >= snapshot.TotalLines) break;
            var slice = await _processManager.ReadOutputAsync(snapshot.Process.ProcessId, next,
                Math.Min(snapshot.TotalLines - next, 1000), 200_000, ct);
            if (slice is null || slice.Offset != next || slice.Lines.Count == 0)
                break; // Reaped job or a single line larger than the manager's hard limit.
            page = slice;
        }

        var lines = tail.ToArray();
        var projected = snapshot with
        {
            Lines = lines, Offset = next - lines.Length, NextOffset = Math.Min(next, snapshot.TotalLines),
            Truncated = next < snapshot.TotalLines
        };
        var dto = TerminalToolJson.ToOutputDto(projected, omittedDiagnostic);
        var path = _paths is null ? null : Path.Combine(_paths.TerminalLogsRoot, snapshot.Process.ProcessId + ".log");
        if (full) return dto with { LogPath = path };

        // Avoid echoing the same text twice as both "lines" and "output".
        var clipped = false;
        if (dto.Output.Length > PreviewChars)
        {
            // Spend spare space on the most recent lines while preserving
            // a recognizable start and end for every line in the preview.
            const int reserved = 32;
            var remaining = PreviewChars;
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var limit = remaining - i * reserved;
                if (lines[i].Length > limit)
                {
                    if (errors.Count < 3 && IsDiagnostic(lines[i]))
                        errors.Add(Clip(lines[i], 200));
                    lines[i] = Clip(lines[i], limit);
                    clipped = true;
                }
                remaining -= lines[i].Length;
            }
        }
        var omittedOutput = projected.Offset > snapshot.Offset || clipped;
        return dto with
        {
            Output = string.Join('\n', lines), Lines = null, LogPath = path,
            ErrorSummary = errors.Count == 0 ? null : errors,
            Truncated = dto.Truncated || omittedOutput,
            Handle = omittedOutput
                ? TerminalToolJson.ToOutputHandle(snapshot with { NextOffset = snapshot.Offset })
                : dto.Handle
        };
    }

    private static string Clip(string line, int limit)
    {
        if (line.Length <= limit) return line;
        var prefix = (limit - 3) / 2;
        var suffix = line.Length - (limit - 3 - prefix);
        if (char.IsHighSurrogate(line[prefix - 1])) prefix--;
        if (char.IsLowSurrogate(line[suffix])) suffix++;
        return line[..prefix] + "..." + line[suffix..];
    }

    private static bool IsDiagnostic(string line) =>
        line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("错误") || line.Contains("失败");

    /// <summary>
    /// terminal_wait 的展示投影声明（tool-owned presentation）：kind=terminal。
    /// 参数里只有 job_id；命令/退出码只在结果 job 快照里，参数阶段不得凭空补 command。
    /// </summary>
    public static ToolPresentationIntent? Present(ToolPresentationInput input)
        => TerminalToolPresentation.Present(input, commandFromArgs: false);
}

/// <summary>Reads a terminal output slice without waiting for new process output.</summary>
/// <remarks>只读轮询：仅读取缓冲输出切片，不执行命令、不写文件。经用户指示（2026-08-27）由 High 降为 Low，归类 AutoAllowed 免运行时审批。</remarks>
[Tool(
    id: "terminal_read",
    name: "Terminal read",
    description: "按 job_id 和 from_offset 读取缓冲的终端输出切片。当 terminal_wait 返回截断句柄时使用。",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 32,
    CatalogPath = "终端/后台任务", ShortDescription = "读取终端输出")]
public sealed class TerminalReadTool : PuddingToolBase<TerminalReadArgs, TerminalWaitResult>
{
    private readonly ITerminalProcessManager _processManager;

    public TerminalReadTool(ITerminalProcessManager processManager)
    {
        _processManager = processManager;
    }

    protected override async Task<TerminalWaitResult> ExecuteCoreAsync(
        TerminalReadArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var job = TerminalToolJson.FindJob(_processManager, context, args.JobId);
        if (job is null)
            throw new InvalidOperationException($"terminal job not found in this session: {args.JobId}");

        // 默认预览（2026-11-20 用户指示）：未显式指定切片参数时只返回「头几行 + 一行省略提示 + 尾几行」。
        // 动机：实测子代理一次任务里 6 次 terminal_read 读入约 70 KB 构建/测试日志，
        // 每读一次都要在后续所有轮次重发，是子代理成本的主要来源之一。
        if (args.FromOffset is null && args.MaxLines is null && args.MaxChars is null)
        {
            var preview = await TryBuildHeadTailPreviewAsync(job.ProcessId, ct);
            if (preview is not null)
                return preview;
        }

        var snapshot = await _processManager.ReadOutputAsync(
            job.ProcessId,
            Math.Max(0, args.FromOffset ?? 0),
            args.MaxLines ?? TerminalToolJson.DefaultReadLines,
            args.MaxChars ?? TerminalToolJson.DefaultReadChars,
            ct);

        if (snapshot is null)
            throw new InvalidOperationException($"terminal job disappeared before output could be read: {args.JobId}");

        return new TerminalWaitResult
        {
            Result = TerminalToolJson.ToOutputDto(snapshot),
            NextAction = TerminalToolJson.NextAction(
                snapshot,
                "Buffered output slice is complete for now. Use terminal_wait to wait for future output.",
                "Buffered output slice is complete and the job is no longer running."),
        };
    }

    /// <summary>默认预览：头 N 行 + 一行省略提示 + 尾 M 行；总行数不超过头尾之和时原样返回。</summary>
    private async Task<TerminalWaitResult?> TryBuildHeadTailPreviewAsync(string processId, CancellationToken ct)
    {
        var head = await _processManager.ReadOutputAsync(
            processId, 0, TerminalToolJson.DefaultPreviewHeadLines, TerminalToolJson.DefaultPreviewReadChars, ct);
        if (head is null)
            return null;

        var total = head.TotalLines;
        var keep = TerminalToolJson.DefaultPreviewHeadLines + TerminalToolJson.DefaultPreviewTailLines;
        if (total <= keep)
        {
            return new TerminalWaitResult
            {
                Result = TerminalToolJson.ToOutputDto(head),
                NextAction = TerminalToolJson.NextAction(
                    head,
                    "Buffered output slice is complete for now. Use terminal_wait to wait for future output.",
                    "Buffered output slice is complete and the job is no longer running."),
            };
        }

        var tailOffset = Math.Max(0, total - TerminalToolJson.DefaultPreviewTailLines);
        var tail = await _processManager.ReadOutputAsync(
            processId, tailOffset, TerminalToolJson.DefaultPreviewTailLines, TerminalToolJson.DefaultPreviewReadChars, ct);

        var omitted = Math.Max(0, tailOffset - head.Lines.Count);
        var notice =
            $"[… {omitted} line(s) omitted of {total} total. " +
            $"Read the full log with terminal_read(job_id=\"{processId}\", from_offset={head.NextOffset}, max_lines=200); " +
            $"keep paginating with next_offset until it reaches total_lines. …]";

        var merged = new List<string>(head.Lines.Count + 1 + (tail?.Lines.Count ?? 0));
        merged.AddRange(head.Lines);
        merged.Add(notice);
        if (tail is not null)
            merged.AddRange(tail.Lines);

        return new TerminalWaitResult
        {
            Result = TerminalToolJson.ToOutputDto(head) with
            {
                Lines = merged,
                Output = string.Join(Environment.NewLine, merged),
                Truncated = true,
                NextOffset = tail?.NextOffset ?? head.NextOffset,
                Handle = TerminalToolJson.ToOutputHandle(head),
            },
            NextAction =
                $"Preview only (head {TerminalToolJson.DefaultPreviewHeadLines} + tail {TerminalToolJson.DefaultPreviewTailLines} " +
                $"of {total} lines). Use terminal_read with from_offset/max_lines to read a specific slice.",
        };
    }
}

/// <summary>Lists terminal job status for the current session.</summary>
/// <remarks>只读轮询：仅列出/查询本会话终端任务状态，不执行命令、不写文件。经用户指示（2026-08-27）由 High 降为 Low，归类 AutoAllowed 免运行时审批。</remarks>
[Tool(
    id: "terminal_status",
    name: "Terminal status",
    description: "列出当前会话的后台终端任务，或按 job_id 检查单个任务。",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 33,
    CatalogPath = "终端/后台任务", ShortDescription = "查终端状态")]
public sealed class TerminalStatusTool : PuddingToolBase<TerminalStatusArgs>
{
    private readonly ITerminalProcessManager _processManager;

    public TerminalStatusTool(ITerminalProcessManager processManager)
    {
        _processManager = processManager;
    }

    protected override Task<ToolExecutionResult> ExecuteCoreAsync(
        TerminalStatusArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var jobs = _processManager.ListProcesses(context.SessionId);
        if (!string.IsNullOrWhiteSpace(args.JobId))
            jobs = jobs
                .Where(p => p.ProcessId.Equals(args.JobId.Trim(), StringComparison.Ordinal))
                .ToList();

        return Task.FromResult(ToolExecutionResult.Ok(TerminalToolJson.Serialize(new
        {
            jobs = jobs.Select(TerminalToolJson.ToJobDto).ToList(),
            count = jobs.Count,
        })));
    }
}

/// <summary>Cancels a running terminal job.</summary>
/// <remarks>仅终止本会话自建的后台 job（FindJob 限定当前 session），不执行新命令、不写文件、不影响其他会话；
/// 经用户指示（2026-09-12）由 High 降为 Low，归类 AutoAllowed 免运行时审批，与 terminal_wait/read/status 同类。
/// 宿主安全不变量不变：进程终止必须经此工具，TerminalSecurity 禁止原始 kill 类命令且 YOLO 亦不豁免。</remarks>
[Tool(
    id: "terminal_cancel",
    name: "Terminal cancel",
    description: "按 job_id 取消正在运行的后台终端任务。【何时用】terminal_start 启动的后台任务失控/卡死或确认不再需要运行时，真正终止它时使用；注意 terminal_wait 超时或取消只是「停止等待」，并不会杀掉任务。【怎么用】传 job_id（terminal_start 返回值或 terminal_status 查询结果）；取消后用 terminal_status 确认任务已退出。【坑】是强杀，未保存进度会丢失；job 必须属于当前会话，否则报 not found；先 terminal_status 确认 job_id 再取消，避免误杀。",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 34,
    CatalogPath = "终端/后台任务", ShortDescription = "取消终端任务")]
public sealed class TerminalCancelTool : PuddingToolBase<TerminalCancelArgs>
{
    private readonly ITerminalProcessManager _processManager;

    public TerminalCancelTool(ITerminalProcessManager processManager)
    {
        _processManager = processManager;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        TerminalCancelArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var job = TerminalToolJson.FindJob(_processManager, context, args.JobId);
        if (job is null)
            return ToolExecutionResult.Fail($"terminal job not found in this session: {args.JobId}");

        var cancelled = await _processManager.KillAsync(job.ProcessId);
        return ToolExecutionResult.Ok(TerminalToolJson.Serialize(new
        {
            job_id = job.ProcessId,
            cancelled,
        }));
    }
}

/// <summary>Sends standard input to a running terminal job.</summary>
[Tool(
    id: "terminal_input",
    name: "Terminal input",
    description: "向运行中的后台终端任务发送一行标准输入（stdin）。【何时用】后台命令在等待交互输入（y/n 确认、提示符、脚本要求输入时）时，向其发送应答时使用。【怎么用】传 job_id（terminal_start 返回或 terminal_status 查询）+ input（要发送的一行文本）；发送后用 terminal_read/terminal_wait 看任务响应。【坑】只发送一行（自动带换行），不支持多行粘贴与方向键/Ctrl 序列等复杂交互；输入会进入进程 stdin 并可能被记录，不要发送密钥等敏感内容；任务已退出或 job 不属于当前会话会报 not found。Send one line of stdin to a running background terminal job by job_id — use to answer interactive prompts (y/n confirmations, scripted input) of a background job; pass job_id + input, then read terminal_read/terminal_wait for the response; a single newline-terminated line only (no multi-line paste, arrow keys, or Ctrl sequences), input may be logged so avoid secrets, and dead or other-session jobs are rejected.",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.High,
    safety: ToolSafetyFlags.RequiresShell,
    SortOrder = 35,
    CatalogPath = "终端/后台任务", ShortDescription = "写入终端输入")]
public sealed class TerminalInputTool : PuddingToolBase<TerminalInputArgs>
{
    private readonly ITerminalProcessManager _processManager;

    public TerminalInputTool(ITerminalProcessManager processManager)
    {
        _processManager = processManager;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        TerminalInputArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var job = TerminalToolJson.FindJob(_processManager, context, args.JobId);
        if (job is null)
            return ToolExecutionResult.Fail($"terminal job not found in this session: {args.JobId}");

        var sent = await _processManager.WriteInputAsync(job.ProcessId, args.Input ?? string.Empty, ct);
        return ToolExecutionResult.Ok(TerminalToolJson.Serialize(new
        {
            job_id = job.ProcessId,
            sent,
        }));
    }
}

public sealed record TerminalStartArgs
{
    [ToolParam("Command line. Runs in the shell selected by `shell` (default auto: pwsh 7 on Windows, bash elsewhere). Put the directory in cwd.")]
    public required string Command { get; init; }

    [ToolParam("Working directory. Default: current runtime directory.")]
    public string? Cwd { get; init; }

    [ToolParam("Shell dialect: auto (default), powershell, pwsh, cmd, bash, wsl. "
        + "auto resolves to pwsh 7 on Windows (identical to the shell tool), bash elsewhere.")]
    public string? Shell { get; init; }

    [ToolParam("Milliseconds to collect the initial result before yielding a running job. Range: 0-10000. Default: 1000. Use 0 for servers/interactive jobs. A completed job needs no terminal_wait.")]
    public int? YieldTimeMs { get; init; }

    [ToolParam("Maximum output lines to include from the start snapshot. Default: 120.")]
    public int? MaxOutputLines { get; init; }

    [ToolParam("Maximum output characters to include from the start snapshot. Default: 4000.")]
    public int? MaxOutputChars { get; init; }
}

public sealed record TerminalWaitArgs
{
    [ToolParam("Terminal job id returned by terminal_start or terminal_execute.")]
    public required string JobId { get; init; }

    [ToolParam("0-based output line offset to read from. Use next_offset from the previous result.")]
    public int? FromOffset { get; init; }

    [ToolParam("Maximum seconds to block waiting for the job to exit or output to exceed the preview cap. Range: 0-600. Default: 60. Size it to the expected command runtime (builds/tests: 180-600); short waits waste full model rounds.")]
    public int? WaitSeconds { get; init; }

    [ToolParam("Return the full buffered increment instead of a compact tail. Default: false. Explicit slice limits take precedence.")]
    public bool Full { get; init; }

    [ToolParam("Read a forward slice instead of the tail. Defaults to 120 lines if only max_chars is supplied.")]
    public int? MaxLines { get; init; }

    [ToolParam("Forward slice character limit. Defaults to 4000 if only max_lines is supplied.")]
    public int? MaxChars { get; init; }
}

public sealed record TerminalStatusArgs
{
    [ToolParam("Optional terminal job id to inspect. When omitted, lists jobs in the current session.")]
    public string? JobId { get; init; }
}

public sealed record TerminalReadArgs
{
    [ToolParam("Terminal job id returned by terminal_start or terminal_execute.")]
    public required string JobId { get; init; }

    [ToolParam("0-based output line offset to read from. Use result.next_offset from terminal_wait or terminal_read.")]
    public int? FromOffset { get; init; }

    [ToolParam("Maximum output lines to return. Default: 200.")]
    public int? MaxLines { get; init; }

    [ToolParam("Maximum output characters to return. Default: 8000.")]
    public int? MaxChars { get; init; }
}

public sealed record TerminalCancelArgs
{
    [ToolParam("Terminal job id to cancel.")]
    public required string JobId { get; init; }
}

public sealed record TerminalInputArgs
{
    [ToolParam("Terminal job id to write to.")]
    public required string JobId { get; init; }

    [ToolParam("One line of stdin to send to the running job.")]
    public string? Input { get; init; }
}

public sealed record TerminalJobDto
{
    [JsonPropertyName("job_id")]
    public required string JobId { get; init; }

    [JsonPropertyName("process_id")]
    public required string ProcessId { get; init; }

    [JsonPropertyName("os_process_id")]
    public int? OsProcessId { get; init; }

    [JsonPropertyName("session_id")]
    public required string SessionId { get; init; }

    [JsonPropertyName("command")]
    public required string Command { get; init; }

    [JsonPropertyName("cwd")]
    public required string Cwd { get; init; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; init; }
}

public sealed record TerminalOutputDto
{
    [JsonPropertyName("job")]
    public required TerminalJobDto Job { get; init; }

    [JsonPropertyName("offset")]
    public int Offset { get; init; }

    [JsonPropertyName("next_offset")]
    public int NextOffset { get; init; }

    [JsonPropertyName("total_lines")]
    public int TotalLines { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("command_failed")]
    public bool CommandFailed { get; init; }

    [JsonPropertyName("output")]
    public required string Output { get; init; }

    [JsonPropertyName("lines"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Lines { get; init; }

    [JsonPropertyName("log_path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LogPath { get; init; }

    [JsonPropertyName("error_summary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ErrorSummary { get; init; }

    [JsonPropertyName("handle")]
    public TerminalOutputHandleDto? Handle { get; init; }

    [JsonPropertyName("recovery")]
    public TerminalRecoveryDto? Recovery { get; init; }
}

public sealed record TerminalOutputHandleDto
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("job_id")]
    public required string JobId { get; init; }

    [JsonPropertyName("offset")]
    public int Offset { get; init; }

    [JsonPropertyName("next_offset")]
    public int NextOffset { get; init; }

    [JsonPropertyName("total_lines")]
    public int TotalLines { get; init; }

    [JsonPropertyName("read_tool")]
    public required string ReadTool { get; init; }

    [JsonPropertyName("read_args")]
    public required TerminalReadArgsDto ReadArgs { get; init; }
}

public sealed record TerminalReadArgsDto
{
    [JsonPropertyName("job_id")]
    public required string JobId { get; init; }

    [JsonPropertyName("from_offset")]
    public int FromOffset { get; init; }
}

public sealed record TerminalRecoveryDto
{
    [JsonPropertyName("blind_rerun_same_command")]
    public bool BlindRerunSameCommand { get; init; }

    [JsonPropertyName("repeat_same_command_requires_reason")]
    public bool RepeatSameCommandRequiresReason { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }

    [JsonPropertyName("instruction")]
    public required string Instruction { get; init; }
}

public sealed record TerminalStartResult
{
    [JsonPropertyName("job")]
    public required TerminalJobDto Job { get; init; }

    [JsonPropertyName("output")]
    public TerminalOutputDto? Output { get; init; }

    [JsonPropertyName("next_action")]
    public required string NextAction { get; init; }

    /// <summary>
    /// yield_time_ms 被夹取时的披露。夹取会改变「这次调用等了多久」的语义，
    /// 只写进服务端日志等于让调用方看不见；为空表示没有发生夹取。
    /// </summary>
    [JsonPropertyName("yield_time_notice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? YieldTimeNotice { get; init; }
}

public sealed record TerminalWaitResult
{
    [JsonPropertyName("result")]
    public required TerminalOutputDto Result { get; init; }

    [JsonPropertyName("next_action")]
    public required string NextAction { get; init; }
}

/// <summary>
/// terminal_start / terminal_wait 的展示投影（presentation）事实提取：
/// 只读参数与结果里既有的 command / cwd / job_id / exit_code 事实，拿不到就不写该键（绝不猜值）。
/// </summary>
internal static class TerminalToolPresentation
{
    /// <param name="commandFromArgs">
    /// terminal_start 的参数里带 command（参数即命令事实源）；terminal_wait 的参数只有 job_id，
    /// 命令只可能来自结果里的 job 快照 —— 参数阶段不得凭空补 command。
    /// </param>
    public static ToolPresentationIntent? Present(ToolPresentationInput input, bool commandFromArgs)
    {
        var args = ToolPresentationArgs.Create(input.Arguments);
        var job = TryReadJob(input.Result);
        var meta = new ToolPresentationMeta();

        meta.AddString("command", job?.Command ?? (commandFromArgs ? args.GetString("command") : null));
        meta.AddString("cwd", job?.Cwd ?? args.GetString("cwd"));
        meta.AddString("job_id", job?.JobId ?? args.GetString("job_id"));
        meta.AddInt("exit_code", job?.ExitCode);

        return new ToolPresentationIntent
        {
            Kind = ToolPresentationIntentKind.Terminal,
            Meta = meta.Build(),
        };
    }

    /// <summary>
    /// 从结果 JSON 读 job 快照：terminal_start = <c>{job:{...}}</c>，
    /// terminal_wait/terminal_read = <c>{result:{job:{...}}}</c>（键名见 <see cref="TerminalJobDto"/>）。
    /// </summary>
    private static (string? JobId, string? Command, string? Cwd, int? ExitCode)? TryReadJob(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } root)
            return null;

        if (!TryGetJob(root, out var job))
            return null;

        var facts = ToolPresentationArgs.Create(job);
        return (
            facts.GetString("job_id"),
            facts.GetString("command"),
            facts.GetString("cwd"),
            facts.GetInt("exit_code"));
    }

    private static bool TryGetJob(JsonElement root, out JsonElement job)
    {
        var facts = ToolPresentationArgs.Create(root);

        var direct = facts.Get("job");
        if (direct is { ValueKind: JsonValueKind.Object } jobElement)
        {
            job = jobElement;
            return true;
        }

        var nested = facts.Get("result");
        if (nested is { ValueKind: JsonValueKind.Object } waitResult)
        {
            var inner = ToolPresentationArgs.Create(waitResult).Get("job");
            if (inner is { ValueKind: JsonValueKind.Object } innerJob)
            {
                job = innerJob;
                return true;
            }
        }

        job = default;
        return false;
    }
}
