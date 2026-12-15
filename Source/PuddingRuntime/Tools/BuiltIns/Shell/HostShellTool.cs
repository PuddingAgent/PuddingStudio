using System.Diagnostics;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingRuntime.Services;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Executes a command directly on the host through a selected shell mode.
/// Supports three-tier safety: workspace safe commands auto-approve,
/// agent-private directory commands require reason, external paths require approval.
/// </summary>
[Tool(
    id: "shell",
    name: "Shell 命令执行",
    description: "执行短命令并直接返回输出。auto 在 Windows 上是 PowerShell，在其他系统上是 Bash。CMD 语法（cd /d、set VAR=value）必须显式 shell=cmd；目录放 working_directory。需要真实 Unix/Linux 语义时显式 shell=wsl（不保证安装 rg），内容检索优先 search_grep。在 Agent 私有目录运行时需提供 reason。Execute a short command on the host with an explicit shell dialect.",
    category: ToolCategory.Execute,
    permission: ToolPermissionLevel.High,
    safety: ToolSafetyFlags.RequiresShell,
    CatalogPath = "终端/命令", ShortDescription = "执行短命令")]
public sealed class HostShellTool : PuddingToolBase<HostShellToolArgs>
{
    private readonly PuddingDataPaths _dataPaths;
    private readonly AuditLogger _audit;
    private readonly ILogger<HostShellTool> _logger;
    private readonly ITerminalCommandPolicy _commandPolicy;

    public HostShellTool(
        PuddingDataPaths dataPaths,
        AuditLogger audit,
        ILogger<HostShellTool> logger,
        ITerminalCommandPolicy? commandPolicy = null)
    {
        _dataPaths = dataPaths;
        _audit = audit;
        _logger = logger;
        _commandPolicy = commandPolicy ?? DefaultTerminalCommandPolicy.Instance;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        HostShellToolArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var zone = OperationZoneClassifier.ClassifyShellCommand(
            args.Command, args.WorkingDirectory,
            _dataPaths, context.WorkspaceId, context.AgentInstanceId);

        // 级别 2：Agent 私有目录 → 需要 reason
        if (zone == OperationZone.AgentPrivate && string.IsNullOrWhiteSpace(args.Reason))
        {
            _audit.Write(zone, "shell", context.AgentInstanceId,
                args.Command, args.Reason, false, 0, context.Trace);
            return ToolExecutionResult.Fail(
                "Running commands in agent private directory requires a 'reason' parameter. Please explain the purpose.");
        }

        var sw = Stopwatch.StartNew();
        var result = await HostShellExecutor.ExecuteAsync(
            new HostShellRequest
            {
                Command = args.Command,
                Shell = args.Shell,
                WorkingDirectory = args.WorkingDirectory ?? context.WorkingDirectory,
                TimeoutSeconds = args.TimeoutSeconds,
            },
            _logger,
            ct,
            _commandPolicy);

        var expectedNoMatch = HarnessToolCompatibilityAdapter.IsExpectedNoMatchExit(
            args.Command,
            result.ExitCode,
            result.Output);
        var effectiveSuccess = result.Success || expectedNoMatch;

        _audit.Write(zone, "shell", context.AgentInstanceId,
            args.Command, args.Reason, effectiveSuccess, sw.ElapsedMilliseconds, context.Trace);

        var output = result.Output;
        if (expectedNoMatch)
        {
            const string noMatchMessage =
                "[status=no_match exit_code=1] rg/grep completed normally and found no matches.";
            output = string.IsNullOrWhiteSpace(output)
                ? noMatchMessage
                : output + "\n" + noMatchMessage;
        }
        var tailLines = args.TailLines ?? 0;
        if (tailLines > 0 && !string.IsNullOrEmpty(output))
        {
            var lines = output.Split('\n');
            if (lines.Length > tailLines)
                output = $"[truncated: showing last {tailLines} of {lines.Length} lines]\n"
                    + string.Join("\n", lines.Skip(lines.Length - tailLines));
        }

        // 2026-08-22 模型倾向适配：模型天然爱用 shell 探查文件（本 run 94.8% 的成功
        // shell 是 Get-ChildItem/Select-String/Get-Content）。用返回值教育比工具描述教育
        // 有效——一句提示把下一次调用引导到零噪声、带游标的专用工具。
        var tip = BuildSpecializedToolTip(args.Command);
        if (tip is not null && (effectiveSuccess || HarnessToolCompatibilityAdapter.IsRipgrepCommand(args.Command)))
            output = string.IsNullOrEmpty(output) ? tip : output + "\n" + tip;

        return new ToolExecutionResult
        {
            Success = effectiveSuccess,
            Output = output,
            Error = expectedNoMatch ? null : result.Error,
            ExitCode = result.ExitCode,
            Status = expectedNoMatch ? ToolResultStatuses.NoMatch : null,
        };
    }

    /// <summary>
    /// 根据命令首词追加「下次用专用工具」提示。
    /// <para>
    /// 2026-11-15 更正（推翻 2026-11-14 的旧说明）：
    /// 子代理的默认工具面不是「PreloadToolIds 三元集」，而是 <c>ToolProfileConfig.SubAgent</c>
    /// （含 list_dir / code_outline / shell 等）；只有调用方显式传 tools 时才收窄。
    /// 旧注释称「list_dir 既不在 CoreToolIds、也不在子代理预加载集」是错的——实跑里子代理
    /// 直接调到了 list_dir 并拿到 152 KB 结果（run_20261115_020749 之前的 ace9d229 那次）。
    /// 因此 dir → list_dir 的提示本就可执行，本方法恢复该映射，并同时点名 file_search
    /// 供「目录 + 模式」列举使用。回归测试改为从 <c>ToolProfileConfig.SubAgent</c> 这个单一真源
    /// 取集合，不再维护一份会腐烂的硬编码三元集。
    /// internal 以便单测直接验证（沿用本仓 InternalsVisibleTo 约定）。
    /// </para>
    /// </summary>
    internal static string? BuildSpecializedToolTip(string command)
    {
        var first = command.TrimStart().Split(' ', 2).FirstOrDefault()?.TrimEnd(':').ToLowerInvariant();
        return first switch
        {
            "select-string" or "sls" or "grep" or "findstr" or "rg" =>
                "Tip: use `search_grep` next time — regex content search with clean output and no quoting pitfalls.",
            "get-childitem" or "gci" or "dir" or "ls" =>
                "Tip: use `list_dir` next time (single directory) or `file_search` (directory + pattern) — structured, noise-filtered results without table-format noise.",
            "get-content" or "gc" or "cat" or "type" =>
                "Tip: use `file_read` next time — line-windowed reads with offset/limit and stable metadata.",
            "test-path" =>
                "Tip: use `file_search` (directory + pattern) or `file_read` (first lines) to check existence with structured output.",
            _ => null,
        };
    }
}

public sealed record HostShellToolArgs
{
    [ToolParam("Set working_directory and use paths relative to it. The cd /d prefix requires shell=cmd. Windows PowerShell 5.1 does not support && or ||. To run the next step on success, use if ($?) { ... } or check the first result before a separate call.")]
    public required string Command { get; init; }

    [ToolParam("Shell mode: auto, wsl, bash, cmd, powershell, or pwsh. auto resolves on Windows to pwsh (PowerShell 7) > Windows PowerShell 5.1 > cmd, and on other systems to bash > sh. CMD syntax requires shell=cmd; auto does not detect the command dialect.")]
    public string? Shell { get; init; }

    [ToolParam("Host working directory. Default: current runtime directory. If this points at the workspace directory, command paths should be relative to that directory or absolute, not prefixed again with the workspace path.")]
    public string? WorkingDirectory { get; init; }

    [ToolParam("Timeout in seconds, 1-600. Default: 30.")]
    public int? TimeoutSeconds { get; init; }

        [ToolParam("Reason for running this command. Required when running in agent private directories.")]
    public string? Reason { get; init; }

    [ToolParam("Return only the last N lines of output. Useful for build/test commands with large output. Default: 0 (return all).")]
    public int? TailLines { get; init; }
}
