using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingCode.Tools;

/// <summary>Runtime action requested by a user-authored tool authorization command.</summary>
public enum ToolAuthorizationAction
{
    Authorize,
    Deny,
    Revoke,
}

/// <summary>High-level slash command category recognized by the system layer.</summary>
public enum SystemCommandKind
{
    Authorization,
    Help,
    Compact,
    Memory,
    Status,
    Stop,
    Mode,
    EmergencyStop,
    Resume,
    Yolo,
    WhoAmI,
    Goal,
    Effort,
}

/// <summary>Action parsed from a user-authored slash command before routing.</summary>
public enum SystemCommandAction
{
    Authorize,
    Deny,
    Revoke,
    Help,
    Run,
}

/// <summary>Lifetime for a runtime tool authorization grant.</summary>
public enum ToolAuthorizationScope
{
    Timed,
    Once,
    Session,
    Permanent,
}

/// <summary>Parsed system slash command that must originate from a real user message.</summary>
public sealed record SystemCommand
{
    public required string RawText { get; init; }
    public required SystemCommandAction Action { get; init; }
    public required SystemCommandKind CommandKind { get; init; }
    public required string TargetId { get; init; }
    public ToolAuthorizationScope Scope { get; init; } = ToolAuthorizationScope.Timed;
    public TimeSpan Duration { get; init; } = ToolAuthorizationDefaults.DefaultDuration;

    public ToolAuthorizationCommand ToToolAuthorizationCommand()
        => new()
        {
            RawText = RawText,
            Action = Action switch
            {
                SystemCommandAction.Authorize => ToolAuthorizationAction.Authorize,
                SystemCommandAction.Deny => ToolAuthorizationAction.Deny,
                SystemCommandAction.Revoke => ToolAuthorizationAction.Revoke,
                _ => throw new InvalidOperationException($"System command action '{Action}' is not a tool authorization action."),
            },
            ToolId = TargetId,
            Scope = Scope,
            Duration = Duration,
        };
}

/// <summary>Parsed tool authorization command ready to be applied by the authorization service.</summary>
public sealed record ToolAuthorizationCommand
{
    public required string RawText { get; init; }
    public required ToolAuthorizationAction Action { get; init; }
    public required string ToolId { get; init; }
    public ToolAuthorizationScope Scope { get; init; } = ToolAuthorizationScope.Timed;
    public TimeSpan Duration { get; init; } = ToolAuthorizationDefaults.DefaultDuration;
}

/// <summary>Execution identity used to apply or verify tool authorization.</summary>
public sealed record ToolAuthorizationContext
{
    public required string WorkspaceId { get; init; }
    public required string SessionId { get; init; }
    public required string AgentInstanceId { get; init; }
    public required string UserId { get; init; }
    public required string ToolId { get; init; }
    public string? ArgumentsHash { get; init; }
}

/// <summary>Result returned to callers after applying a user authorization command.</summary>
public sealed record ToolAuthorizationCommandResult
{
    public required bool Handled { get; init; }
    public required string Message { get; init; }
}

/// <summary>Result of checking whether a high-risk tool call may proceed.</summary>
public sealed record ToolAuthorizationCheckResult
{
    public required bool IsAuthorized { get; init; }
    public required string Message { get; init; }
}

/// <summary>High-risk tool authorization service used by platform chat and runtime tool execution.</summary>
public interface IToolAuthorizationService
{
    Task<ToolAuthorizationCommandResult> ApplyCommandAsync(
        ToolAuthorizationCommand command,
        ToolAuthorizationContext context,
        CancellationToken ct = default);

    Task<ToolAuthorizationCheckResult> CheckAsync(
        ToolAuthorizationContext context,
        ToolDescriptor descriptor,
        CancellationToken ct = default);

    string BuildRequiredMessage(string toolId, ToolDescriptor? descriptor = null);
}

/// <summary>Default values and user-facing English command examples for tool authorization.</summary>
public static class ToolAuthorizationDefaults
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(10);

    public static string BuildAuthorizeCommand(string toolId, string suffix = "10m")
        => $"/authorize {NormalizeToolId(toolId)} {suffix}";

    public static string BuildRequiredMessage(string toolId, ToolDescriptor? descriptor = null)
    {
        var normalized = NormalizeToolId(toolId);
        var displayName = descriptor?.Name ?? normalized;
        return
            $"Runtime approval required for high-risk tool '{normalized}' ({displayName}). " +
            $"Recommended next step for the agent: call request_tool_approval with tool_id='{normalized}' and the exact planned arguments. " +
            "Use manual human authorization only as a fallback when automatic approval is unavailable or requires a human decision. " +
            "Fallback /authorize commands: " +
            $"{BuildAuthorizeCommand(normalized)}, " +
            $"{BuildAuthorizeCommand(normalized, "once")}, " +
            $"{BuildAuthorizeCommand(normalized, "session")}, " +
            $"{BuildAuthorizeCommand(normalized, "permanent")}.";
    }

    public static string BuildHelpMessage(string? commandName = null)
    {
        var normalized = NormalizeToolId(commandName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "System commands:" + Environment.NewLine + Environment.NewLine +
                   "- `/help` - Show system command help." + Environment.NewLine +
                   "- `/whoami` - Show the current Feishu sender open_id." + Environment.NewLine +
                   "- `/authorize <tool> [10m|1h|once|session|permanent]` - Manually grant runtime authorization for a high-risk tool when automatic approval cannot be used." + Environment.NewLine +
                   "- `/deny <tool>` - Deny authorization and clear active grants for that tool." + Environment.NewLine +
                   "- `/revoke <tool>` - Revoke active grants for that tool." + Environment.NewLine +
                   "- `/status` - Show runtime, session, model, tool, safety, resource, and recovery status." + Environment.NewLine +
                   "- `/resume` - Resume this conversation after repeated errors without replaying previous requests." + Environment.NewLine +
                   "- `/stop` - Stop the current session." + Environment.NewLine +
                   "- `/stop all` - Stop all active sessions." + Environment.NewLine +
                   "- `/mode` - Show current runtime mode." + Environment.NewLine +
                   "- `/mode safe` - Enter safe mode and block Agent/Tool execution." + Environment.NewLine +
                   "- `/mode normal` - Exit safe mode." + Environment.NewLine +
                   "- `/mode list` - List runtime modes and examples." + Environment.NewLine +
                   "- `/estop` - Emergency stop the backend after writing a best-effort response." + Environment.NewLine +
                   "- `/compact` - Compact the current session context and refresh the current-day agent summary." + Environment.NewLine +
                   "- `/memory` - Manage or write memories. Current feature is not implemented." + Environment.NewLine +
                   "- `/goal` - Show the persistent goal status for this conversation." + Environment.NewLine +
                   "- `/goal <objective> [--rounds N]` - Start a persistent goal (1-256 iterations)." + Environment.NewLine +
                   "- `/goal pause|resume|cancel|edit|replace|clear` - Control the persistent goal." + Environment.NewLine +
                   "- `/effort` - Show the reasoning effort stored for this Agent." + Environment.NewLine +
                   "- `/effort high|max|auto` - Set this Agent's reasoning effort (auto = follow the model default).";
        }

        return normalized switch
        {
            "authorize" => "Help for `/authorize`:" + Environment.NewLine + Environment.NewLine +
                           "- `/authorize <tool> [10m|1h|once|session|permanent]` - Manual fallback for granting runtime authorization when automatic approval cannot be used." + Environment.NewLine +
                           "- `/authorize shell` - Grant shell for 10 minutes." + Environment.NewLine +
                           "- `/authorize file_write once` - Grant the next file write call." + Environment.NewLine +
                           "- `/authorize file_patch session` - Grant file patching for this session." + Environment.NewLine +
                           "- `/authorize shell once` - Grant shell for the next call in this session." + Environment.NewLine +
                           "- `/authorize shell session` - Grant shell for this session." + Environment.NewLine +
                           "- `/authorize shell permanent` - Grant shell permanently for this user and agent.",
            "deny" => "Help for `/deny`:" + Environment.NewLine + Environment.NewLine +
                      "- `/deny <tool>` - Deny authorization and clear active grants for that tool.",
            "revoke" => "Help for `/revoke`:" + Environment.NewLine + Environment.NewLine +
                        "- `/revoke <tool>` - Revoke active grants for that tool.",
            "compact" => "Help for `/compact`:" + Environment.NewLine + Environment.NewLine +
                         "- `/compact` - Compact the current session context and refresh the current-day agent summary.",
            "memory" => "Help for `/memory`:" + Environment.NewLine + Environment.NewLine +
                        "- `/memory` - Manage or write memories. Current feature is not implemented.",
            "status" => "Help for `/status`:" + Environment.NewLine + Environment.NewLine +
                        "- `/status` - Show the current Runtime, Session, Agent, Model, Skill, Tool, Safety, Resource, and Recovery snapshot.",
            "resume" => "Help for `/resume`:" + Environment.NewLine + Environment.NewLine +
                        "- `/resume` - Clear this conversation's error counter after a fault. Previous requests are not replayed.",
            "whoami" => "Help for `/whoami`:" + Environment.NewLine + Environment.NewLine +
                         "- `/whoami` - Show the current Feishu sender open_id. This command is read-only and does not require privileged-user access.",
            "stop" => "Help for `/stop`:" + Environment.NewLine + Environment.NewLine +
                      "- `/stop` - Stop the current session." + Environment.NewLine +
                      "- `/stop all` - Stop all active sessions.",
            "mode" => "Help for `/mode`:" + Environment.NewLine + Environment.NewLine +
                      "- `/mode` - Show current runtime mode." + Environment.NewLine +
                      "- `/mode safe` - Enter safe mode." + Environment.NewLine +
                      "- `/mode normal` - Exit safe mode." + Environment.NewLine +
                      "- `/mode list` - List modes and examples.",
            "estop" => "Help for `/estop`:" + Environment.NewLine + Environment.NewLine +
                       "- `/estop` - Emergency stop the backend process after best-effort audit/log snapshot.",
            "effort" => "Help for `/effort`:" + Environment.NewLine + Environment.NewLine +
                        "- `/effort` - Show the reasoning effort currently stored for this Agent." + Environment.NewLine +
                        "- `/effort high` - Deep thinking (same as the `深入` option in the chat panel)." + Environment.NewLine +
                        "- `/effort max` - Maximum depth (same as the `极致` option)." + Environment.NewLine +
                        "- `/effort auto` - Clear the stored value and follow the model default." + Environment.NewLine +
                        "The value is per-Agent and shared by every channel, so a setting made in Feishu also applies in the desktop chat panel.",
            "goal" => "Help for `/goal`:" + Environment.NewLine + Environment.NewLine +
                      "- `/goal` - Show the persistent goal status (same as `/goal status`)." + Environment.NewLine +
                      "- `/goal <objective> [--rounds N]` - Start (set) a persistent goal; --rounds must be 1-256, default 256." + Environment.NewLine +
                      "- `/goal set <objective> [--rounds N]` - Explicit form of goal creation; conflicts with an existing non-terminal goal." + Environment.NewLine +
                      "- `/goal edit <objective>` - Change the objective, keeping goal identity and consumed budget." + Environment.NewLine +
                      "- `/goal replace <objective> [--rounds N]` - Cancel the current goal and create a new one." + Environment.NewLine +
                      "- `/goal pause [reason]` - Pause autonomous continuation." + Environment.NewLine +
                      "- `/goal resume` - Resume a paused or blocked goal (never resets consumed iterations)." + Environment.NewLine +
                      "- `/goal cancel [reason]` - Cancel the goal with an auditable terminal state." + Environment.NewLine +
                      "- `/goal clear` - Clear the goal banner display; never deletes events, iterations, or artifacts.",
            _ => $"Unknown system command '/{normalized}'. Send /help for available commands.",
        };
    }

    public static string NormalizeToolId(string value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToLowerInvariant();

    public static string ComputeArgumentsHash(string? argumentsJson)
    {
        if (string.IsNullOrEmpty(argumentsJson))
            return string.Empty;

        var canonical = CanonicalizeArgumentsJson(argumentsJson);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash);
    }

    private static string CanonicalizeArgumentsJson(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteCanonicalJson(document.RootElement, writer);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return argumentsJson;
        }
    }

    private static void WriteCanonicalJson(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJson(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonicalJson(item, writer);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

}

/// <summary>
/// Parses strict English slash commands from user-authored chat messages.
/// Callers are responsible for only passing messages whose role is user.
/// </summary>
public static partial class SystemCommandParser
{
    /// <summary>
    /// Privileged commands may change runtime state, authorization, durable memory,
    /// or active execution. External channels must authorize their user before
    /// dispatching them. Help and status remain read-only.
    /// </summary>
    public static bool RequiresPrivilege(SystemCommand command)
        => command.CommandKind is not SystemCommandKind.Help
            and not SystemCommandKind.Status
            and not SystemCommandKind.WhoAmI;

    public static bool TryParse(string? rawText, out SystemCommand command)
    {
        command = default!;

        if (string.IsNullOrWhiteSpace(rawText))
            return false;

        var text = rawText.Trim();
        if (!text.StartsWith("/", StringComparison.Ordinal))
            return false;

        if (string.Equals(text, "/help", StringComparison.OrdinalIgnoreCase))
        {
            command = new SystemCommand
            {
                RawText = text,
                Action = SystemCommandAction.Help,
                CommandKind = SystemCommandKind.Help,
                TargetId = string.Empty,
            };
            return true;
        }

        var commandHelpMatch = CommandHelpRegex().Match(text);
        if (commandHelpMatch.Success)
        {
            command = new SystemCommand
            {
                RawText = text,
                Action = SystemCommandAction.Help,
                CommandKind = SystemCommandKind.Help,
                TargetId = ToolAuthorizationDefaults.NormalizeToolId(commandHelpMatch.Groups["command"].Value),
            };
            return true;
        }

        // ADR-074 /goal：objective 是自由文本（可中文/多行），不能经过通用参数清洗；
        // 完整 grammar 由 PuddingCode.Goals.GoalCommandTextParser 在应用服务层解析。
        var goalMatch = GoalCommandRegex().Match(text);
        if (goalMatch.Success)
        {
            command = new SystemCommand
            {
                RawText = text,
                Action = SystemCommandAction.Run,
                CommandKind = SystemCommandKind.Goal,
                TargetId = "goal",
            };
            return true;
        }

        var systemCommandMatch = SystemCommandRegex().Match(text);
        if (systemCommandMatch.Success)
        {
            var commandName = ToolAuthorizationDefaults.NormalizeToolId(systemCommandMatch.Groups["command"].Value);
            var argument = ToolAuthorizationDefaults.NormalizeToolId(
                systemCommandMatch.Groups["argument"].Success
                    ? systemCommandMatch.Groups["argument"].Value
                    : string.Empty);
            if (!IsValidSystemCommandArgument(commandName, argument))
                return false;

            command = new SystemCommand
            {
                RawText = text,
                Action = SystemCommandAction.Run,
                TargetId = string.IsNullOrWhiteSpace(argument) ? commandName : argument,
                CommandKind = commandName switch
                {
                    "compact" => SystemCommandKind.Compact,
                    "memory" => SystemCommandKind.Memory,
                    "status" => SystemCommandKind.Status,
                    "stop" => SystemCommandKind.Stop,
                    "mode" => SystemCommandKind.Mode,
                    "estop" => SystemCommandKind.EmergencyStop,
                    "resume" => SystemCommandKind.Resume,
                    "yolo" => SystemCommandKind.Yolo,
                    "whoami" => SystemCommandKind.WhoAmI,
                    "effort" => SystemCommandKind.Effort,
                    _ => throw new InvalidOperationException($"Unsupported system command '{commandName}'."),
                },
            };
            return true;
        }

        var match = AuthorizationCommandRegex().Match(text);
        if (!match.Success)
            return false;

        var verb = match.Groups["verb"].Value.ToLowerInvariant();
        var toolId = ToolAuthorizationDefaults.NormalizeToolId(match.Groups["tool"].Value);
        if (string.IsNullOrWhiteSpace(toolId))
            return false;

        var action = verb switch
        {
            "authorize" => SystemCommandAction.Authorize,
            "deny" => SystemCommandAction.Deny,
            "revoke" => SystemCommandAction.Revoke,
            _ => throw new InvalidOperationException($"Unsupported authorization command '{verb}'."),
        };

        var scope = ToolAuthorizationScope.Timed;
        var duration = ToolAuthorizationDefaults.DefaultDuration;
        var qualifier = match.Groups["qualifier"].Success
            ? match.Groups["qualifier"].Value.Trim()
            : string.Empty;

        if (action == SystemCommandAction.Authorize && !string.IsNullOrWhiteSpace(qualifier))
        {
            if (string.Equals(qualifier, "once", StringComparison.OrdinalIgnoreCase))
            {
                scope = ToolAuthorizationScope.Once;
            }
            else if (string.Equals(qualifier, "session", StringComparison.OrdinalIgnoreCase))
            {
                scope = ToolAuthorizationScope.Session;
            }
            else if (string.Equals(qualifier, "permanent", StringComparison.OrdinalIgnoreCase))
            {
                scope = ToolAuthorizationScope.Permanent;
            }
            else if (TryParseDuration(qualifier, out var parsedDuration))
            {
                scope = ToolAuthorizationScope.Timed;
                duration = parsedDuration;
            }
            else
            {
                return false;
            }
        }
        else if (action != SystemCommandAction.Authorize && !string.IsNullOrWhiteSpace(qualifier))
        {
            return false;
        }

        command = new SystemCommand
        {
            RawText = text,
            Action = action,
            TargetId = toolId,
            CommandKind = SystemCommandKind.Authorization,
            Scope = scope,
            Duration = duration,
        };
        return true;
    }

    private static bool TryParseDuration(string value, out TimeSpan duration)
    {
        duration = default;
        var match = DurationRegex().Match(value.Trim());
        if (!match.Success)
            return false;

        if (!int.TryParse(match.Groups["amount"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            || amount <= 0)
        {
            return false;
        }

        duration = match.Groups["unit"].Value.ToLowerInvariant() switch
        {
            "m" or "min" or "mins" or "minute" or "minutes" => TimeSpan.FromMinutes(amount),
            "h" or "hour" or "hours" => TimeSpan.FromHours(amount),
            _ => default,
        };
        return duration > TimeSpan.Zero;
    }

    [GeneratedRegex(@"^/(?<verb>authorize|deny|revoke)\s+(?<tool>[a-zA-Z0-9_]+)(?:\s+(?<qualifier>[a-zA-Z0-9]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizationCommandRegex();

    private static bool IsValidSystemCommandArgument(string commandName, string argument)
        => commandName switch
        {
            "compact" or "memory" or "status" or "estop" or "resume" or "whoami" => string.IsNullOrWhiteSpace(argument),
            "stop" => string.IsNullOrWhiteSpace(argument) || string.Equals(argument, "all", StringComparison.Ordinal),
            // 用户 2026-09-19：/yolo 三种形态 —— 无参数（持久完全访问）、
            // <n>s|<n>m|<n>h（临时授权）、off|auto|revoke（撤销）。
            // 此前 yolo 被归入「不接受参数」组，导致 `/yolo 5m`、`/yolo off`
            // 被判非法并落到 "Unknown Pudding command" —— 功能实际不可用。
            "yolo" => string.IsNullOrWhiteSpace(argument)
                      || string.Equals(argument, "off", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(argument, "auto", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(argument, "revoke", StringComparison.OrdinalIgnoreCase)
                      || YoloDurationRegex().IsMatch(argument),
            "mode" => string.IsNullOrWhiteSpace(argument)
                      || argument is "safe" or "normal" or "list",
            // 用户 2026-10-25：/effort 无参数只回显当前档位；带参数写入该 Agent 的
            // 显式档位（high / max），auto 表示清除、回到模型默认。
            // low / none / medium 刻意不接受：产品只暴露 high 与 max。
            "effort" => string.IsNullOrWhiteSpace(argument)
                        || argument is "high" or "max" or "auto" or "default",
            _ => false,
        };

    [GeneratedRegex(@"^/(?<command>compact|memory|status|stop|mode|estop|resume|yolo|whoami|effort)(?:\s+(?<argument>[a-zA-Z0-9_]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex SystemCommandRegex();

    /// <summary>
    /// `/yolo &lt;n&gt;s|&lt;n&gt;m|&lt;n&gt;h` 的时长语法。
    /// 与 SystemCommandHandler.ParseYoloDuration 保持同一口径（分钟/小时之外的秒也支持）；
    /// 上面那个 DurationRegex 只认 m/h，不可复用。
    /// </summary>
    [GeneratedRegex(@"^[0-9]+[smh]$", RegexOptions.IgnoreCase)]
    private static partial Regex YoloDurationRegex();

    [GeneratedRegex(@"^/goal(?:\s[\s\S]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GoalCommandRegex();

    [GeneratedRegex(@"^/(?<command>[a-zA-Z0-9_-]+)\s+-help$", RegexOptions.IgnoreCase)]
    private static partial Regex CommandHelpRegex();

    [GeneratedRegex(@"^(?<amount>[0-9]+)(?<unit>m|min|mins|minute|minutes|h|hour|hours)$", RegexOptions.IgnoreCase)]
    private static partial Regex DurationRegex();
}
