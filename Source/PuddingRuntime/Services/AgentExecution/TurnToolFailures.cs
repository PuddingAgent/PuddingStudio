using PuddingRuntime.Services.Skills;
using System.Text;

namespace PuddingRuntime.Services;

internal sealed class TurnToolFailures(AgentTurnOrchestrator services)
{
    /// <summary>
    /// Records execution facts that must survive beyond the LLM's natural-language summary.
    ///
    /// The child Agent may later explain a failed tool call in friendly prose, but sub-agent
    /// orchestration needs mechanical facts to decide terminal status, archive diagnostics,
    /// and tell the parent Agent whether the output it sees is complete or truncated.
    /// </summary>
    internal sealed class ToolExecutionFacts
    {
        public int FailureCount { get; private set; }
        public int TrailingFailureCount { get; private set; }
        public int OutputTruncatedCount { get; private set; }
        public long OutputChars { get; private set; }
        public string? FirstFailureSummary { get; private set; }

        public void Observe(string? toolName, bool success, string? output, string? error)
        {
            OutputChars += output?.Length ?? 0;
            OutputChars += error?.Length ?? 0;
            TrailingFailureCount = success ? 0 : TrailingFailureCount + 1;

            if (!success)
            {
                FailureCount++;
                FirstFailureSummary ??= BuildToolFailureSummary(toolName, error, output);
            }

            if (LooksLikeTruncatedToolOutput(output) || LooksLikeTruncatedToolOutput(error))
                OutputTruncatedCount++;
        }

        private static bool LooksLikeTruncatedToolOutput(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            return value.Contains("... (截断", StringComparison.OrdinalIgnoreCase)
                || value.Contains("…[截断]", StringComparison.OrdinalIgnoreCase)
                || value.Contains("[...truncated]", StringComparison.OrdinalIgnoreCase)
                || value.Contains("... [truncated]", StringComparison.OrdinalIgnoreCase)
                || value.Contains("truncated at", StringComparison.OrdinalIgnoreCase)
                || value.Contains("lines truncated", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 把异常折叠成「类型名: 消息」的一行文本，供失败摘要使用。
    ///
    /// 只取类型名与消息这两个**已确证的事实**，不拼接堆栈：调用点手里有异常对象，
    /// 但堆栈字面量对父代理是不可执行的噪声，而「没有堆栈」也不应被写成「无堆栈」。
    ///
    /// 区分异常与退出码对父代理是可执行信息：退出码意味着「换命令/换参数重试」，
    /// 异常类型意味着「工具实现本身有问题」。改动前两者在摘要里是无法区分的。
    /// </summary>
    internal static string BuildExceptionError(System.Exception ex)
    {
        var typeName = ex.GetType().Name;
        var message = ex.Message;
        if (string.IsNullOrWhiteSpace(message))
            return typeName;

        return $"{typeName}: {message}";
    }

    /// <summary>
    /// 工具异常在「事件 / 审计」出口的文本形态。
    ///
    /// 与 <see cref="BuildExceptionError"/> 同一口径（类型名 + 消息），只按出口预算截断。
    /// 这两个出口此前各自写着 <c>Truncate(ex.Message, 500)</c>，于是同一次异常在失败摘要里
    /// 带类型名、在事件载荷里却没有——同一事实两种说法，消费方无从对齐。
    ///
    /// 类型名位于头部，截断取头部，因此不会被截掉：它是区分「进程退出码」与
    /// 「工具实现抛异常」的唯一依据。
    /// </summary>
    internal static string BuildToolExceptionDetail(System.Exception ex, int maxLen)
        => AgentTurnOrchestrator.Truncate(BuildExceptionError(ex), maxLen);

    /// <summary>
    /// 构造失败工具的一句话摘要，交给父代理与归档诊断使用。
    ///
    /// 设计要点：<paramref name="error"/> 仍是第一顺位（它表达「失败原因」的语义），但
    /// <paramref name="output"/> 不再被丢弃。原因是很多工具把错误细节合并进了 output ——
    /// 例如 <c>HostShellExecutor</c> 的 Error 只有裸退出码 <c>exit code 1</c>，
    /// 真正的 stderr 在 Output 里。只取 error 会让摘要退化成仅剩退出码，父代理据此无从判断。
    ///
    /// 取 output 的**尾部**：命令行错误的现场通常在输出末尾。
    /// output 为空时输出与改动前逐字相同（零行为变化）。
    /// </summary>
    internal static string BuildToolFailureSummary(string? toolName, string? error, string? output)
    {
        var name = toolName ?? "tool";

        if (!string.IsNullOrWhiteSpace(error))
        {
            if (string.IsNullOrWhiteSpace(output))
                return $"{name}: {AgentTurnOrchestrator.Truncate(error!, 512)}";

            return AgentTurnOrchestrator.Truncate($"{name}: {error} | 输出尾部: {Tail(output!, 400)}", 512);
        }

        if (!string.IsNullOrWhiteSpace(output))
            return $"{name}: {AgentTurnOrchestrator.Truncate(output!, 512)}";

        return $"{name}: unknown tool failure";
    }

    /// <summary>
    /// 取字符串尾部 <paramref name="maxLen"/> 个字符，超长时前置省略标记。
    /// 与 <see cref="Truncate"/>（取头部）互补；两者都不改变入参对象。
    /// </summary>
    internal static string Tail(string s, int maxLen)
    {
        if (maxLen <= 0)
            return string.Empty;

        return s.Length <= maxLen ? s : "…" + s[^maxLen..];
    }

    /// <summary>
    /// 构建工具失败消息，包含熔断预警信息——提醒 Agent 连续失败会触发熔断，引导其申请权限。
    /// </summary>
    internal string BuildToolFailurePayload(
        string toolName, SkillResult result, string sessionId, bool isPermissionError)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"❌ Tool '{toolName}' FAILED (exit={result.ExitCode})");
        sb.AppendLine($"   Error: {result.Error}");
        AppendFailureOutput(sb, result.Output);

        // ── 熔断预警 ──
        var status = services._runtimeControl?.GetStatus(sessionId).Session;
        var windowErrors = status?.WindowErrorCount ?? 0;
        var sameFp = status?.SameFingerprintCount ?? 0;

        if (windowErrors >= 3 && isPermissionError)
        {
            var remaining = Math.Max(5 - windowErrors, 0);
            if (remaining <= 1)
                sb.AppendLine($"   ⛔ FUSE WARNING: {sameFp} similar rejections in recent window. " +
                    $"Only {remaining} more will trigger session fuse. STOP retrying — call request_tool_approval now.");
            else
                sb.AppendLine($"   ⚠️ Note: {sameFp} similar rejections recently. " +
                    $"Call request_tool_approval(tool_id=\"{toolName}\", purpose=\"...\") to request authorization.");
        }
        else if (!isPermissionError)
        {
            sb.AppendLine(BuildFailureSuggestion(result.Error));
        }

        return sb.ToString();
    }

    /// <summary>
    /// 把工具自身的输出补进失败回执。
    /// 失败时 <c>Error</c> 往往只有退出码，真正的原因在 stdout/stderr 里；
    /// 不回传会逼调用方重跑一次命令去取，等于为同一份信息付两次成本。
    /// 空输出不产出任何内容，避免给失败回执添加无意义的空行。
    /// </summary>
    internal static void AppendFailureOutput(StringBuilder sb, string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return;
        sb.AppendLine("   Output:");
        sb.AppendLine(output);
    }

    /// <summary>
    /// 不含熔断预警的失败回执（旧版执行路径使用）。
    /// 与 <see cref="BuildToolFailurePayload"/> 共享头三行，保证两条路径的失败信息一致。
    /// </summary>
    internal static string BuildFailurePayloadWithoutFuse(string toolName, SkillResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"❌ Tool '{toolName}' FAILED (exit={result.ExitCode})");
        sb.AppendLine($"   Error: {result.Error}");
        AppendFailureOutput(sb, result.Output);
        sb.AppendLine(BuildFailureSuggestion(result.Error));
        return sb.ToString();
    }

    /// <summary>
    /// 按失败原因给出可执行的下一步建议。
    /// 对每类失败都回同一句「检查参数约束」会让超时后的 Agent 继续去改参数——方向
    /// 完全错误，白费一轮；路径误用同理。只有无法归因的失败才回落到通用建议。
    /// </summary>
    internal static string BuildFailureSuggestion(string? error)
    {
        const string TimedOutSuggestion =
            "   💡 Suggestion: This tool enforces a hard timeout. For long-running work use " +
            "terminal_start + terminal_wait (wait up to 600s), or pass a larger timeout_seconds.";

        const string DirectoryMisuseSuggestion =
            "   💡 Suggestion: 'directory' must be a folder, not a file. Pass the containing folder, " +
            "or use 'pattern' to match content inside it.";

        // 9009（cmd）与 127（sh/bash）是 shell 自己定义的可执行性失败，不是被调命令的退出码，
        // 因此可以安全归因；而 exit code 1 / 2 之类的语义属于命令本身，仍走通用建议。
        // 两种成因：名字找不到；名字能找到但无法执行（Windows 的 Store 别名桩，如 python.exe → 9009）。
        const string CommandNotFoundSuggestion =
            "   💡 Suggestion: exit code 9009 (cmd) / 127 (sh) means the shell could not execute the " +
            "command. Check the command name and PATH, and pick the shell= that matches the " +
            "syntax you wrote (cmd vs pwsh vs wsl). A name that PATH does resolve can still fail this " +
"way: on Windows 'python' is normally a Microsoft Store App Execution Alias stub that " +
"reports 9009 — use the real launcher ('py') or the interpreter's absolute path.";

        const string FallbackSuggestion =
            "   💡 Suggestion: Check the tool's parameter constraints. " +
            "If the tool has access restrictions, try an alternative approach.";

        if (string.IsNullOrWhiteSpace(error)) return FallbackSuggestion;
        if (error.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return TimedOutSuggestion;
        if (error.Contains("is a file, not a directory", StringComparison.OrdinalIgnoreCase)) return DirectoryMisuseSuggestion;
        if (IsCommandNotFound(error)) return CommandNotFoundSuggestion;
        return FallbackSuggestion;
    }

    /// <summary>
    /// 整串相等比较，不用 <c>Contains</c>：<c>1271</c> 这类真实命令退出码不能被误判成
    /// 「找不到命令」，否则建议会把用户引到 PATH 上去查一个根本不存在的环境问题。
    /// </summary>
    internal static bool IsCommandNotFound(string error)
    {
        var trimmed = error.Trim();
        return trimmed.Equals("exit code 9009", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("exit code 127", StringComparison.OrdinalIgnoreCase);
    }
}
