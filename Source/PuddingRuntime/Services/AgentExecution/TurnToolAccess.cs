using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services;

internal sealed class TurnToolAccess(AgentTurnOrchestrator services)
{
    /// <summary>
    /// 拦截未绑定/受限渠道发送者的工具调用，并返回包含 Agent 标识与分渠道修复路径的可操作错误提示。
    /// </summary>
    internal static bool DenyGuestToolCall(
        MessageOrigin? origin,
        string name,
        out SkillResult result,
        string? agentId = null)
    {
        result = null!;
        if (origin?.AllowsToolInvocation(name) != false)
            return false;
        result = new SkillResult
        {
            Success = false,
            Output = "",
            Error = FormatGuestToolDenialMessage(origin, name, agentId),
            ExitCode = 1,
        };
        return true;
    }

    internal static string FormatGuestToolDenialMessage(
        MessageOrigin origin,
        string toolName,
        string? agentId = null)
    {
        var agentLabel = string.IsNullOrWhiteSpace(agentId) ? "当前 Agent" : $"Agent「{agentId.Trim()}」";
        var channel = origin.ChannelType?.Trim().ToLowerInvariant();
        var messageType = origin.MessageType?.Trim().ToLowerInvariant() ?? string.Empty;

        if (channel == "web-chat" || messageType == "web.chat")
        {
            return $"工具「{toolName}」调用被拒绝：{agentLabel} 的 Chat 页面渠道信任当前为「受限」。" +
                   "请管理员前往「工作区 → 渠道管理 → 渠道信任 → Chat 页面」，选择该 Agent 并将渠道信任设为「信任已登录且可写此工作区的用户」。";
        }

        if (channel is "dingtalk" or "dingtalk-group" || messageType.StartsWith("dingtalk.", StringComparison.Ordinal))
        {
            return $"工具「{toolName}」调用被拒绝：{agentLabel} 的钉钉群聊渠道信任当前为「受限」或当前发送者未绑定。" +
                   "请管理员前往「工作区 → 渠道管理 → 渠道信任 → 钉钉群聊」，选择该 Agent 并将渠道信任设为「仅信任已绑定的成员」，绑定当前钉钉账号至有工作区写权限的 Pudding 用户。";
        }

        if (channel == "feishu" || messageType.StartsWith("feishu.", StringComparison.Ordinal))
        {
            return $"工具「{toolName}」调用被拒绝：{agentLabel} 的飞书渠道信任当前为「受限」或当前发送者未绑定。" +
                   "请管理员前往「工作区 → 渠道管理 → 渠道信任」，选择该 Agent 及对应飞书渠道并将渠道信任设为「仅信任已绑定的成员」，绑定当前飞书账号至有工作区写权限的 Pudding 用户（飞书开发工具权限仅支持私聊）。";
        }

        if (channel == "slack" || messageType.StartsWith("slack.", StringComparison.Ordinal))
        {
            return $"工具「{toolName}」调用被拒绝：{agentLabel} 的 Slack 渠道信任当前为「受限」或当前发送者未绑定。" +
                   "请管理员前往「工作区 → 渠道管理 → 渠道信任」，选择该 Agent 及对应 Slack 渠道并将渠道信任设为「仅信任已绑定的成员」，绑定当前 Slack 账号至有工作区写权限的 Pudding 用户。";
        }

        var channelLabel = string.IsNullOrWhiteSpace(origin.ChannelType) ? "当前渠道" : origin.ChannelType.Trim();
        return $"工具「{toolName}」调用被拒绝：{agentLabel} 在渠道「{channelLabel}」的渠道信任当前为「受限」或当前发送者未绑定。" +
               "请管理员前往「工作区 → 渠道管理 → 渠道信任」，为该 Agent 和对应消息来源配置信任模式并绑定有工作区写权限的 Pudding 用户。";
    }

    /// <summary>
    /// 检查工具权限。High 权限需要用户确认。
    /// 返回 true 表示可以继续执行，false 表示被阻止。
    /// V1: High 权限直接拒绝并记录日志；V2: 等待用户通过前端确认。
    /// </summary>
    internal async Task<bool> CheckToolPermissionAsync(IAgentSkill skill, string sessionId, CancellationToken ct)
    {
        if (skill.PermissionLevel != ToolPermissionLevel.High)
            return true;

        services._logger.LogWarning("[Permission] High-risk tool '{SkillId}' needs user confirmation for session {SessionId}",
            skill.SkillId, sessionId);

        // 流式路径：发送权限请求事件到前端
        if (services._eventBus is not null)
        {
            await services._eventBus.EmitAsync(new StreamingEvent
            {
                Type = "agent.permission_required",
                Data = new
                {
                    tool = skill.SkillId,
                    permission = "high",
                    message = $"Agent 请求执行高危操作: {skill.Name}。是否允许？",
                },
            }, ct);
        }

        // 记录审批请求 activity
        var permStartedAt = DateTimeOffset.UtcNow;
        try
        {
            await services.Telemetry.RecordActivityAsync(
                trace: null,
                component: RuntimeActivityComponents.ToolRunner,
                operation: "approve_tool",
                status: RuntimeActivityStatuses.Started,
                startedAt: permStartedAt,
                endedAt: null,
                durationMs: null,
                summary: $"Tool permission check for '{skill.SkillId}' (High).",
                metadata: new Dictionary<string, string>
                {
                    ["tool_name"] = skill.SkillId,
                    ["permission_level"] = "High",
                    ["session_id"] = sessionId,
                },
                error: null,
                ct: CancellationToken.None);

            // V1: 简化处理 — 记录日志，返回 false 阻止执行
            // V2: 等待用户通过前端确认（实现许可 token 机制）
            await services.Telemetry.RecordActivityAsync(
                trace: null,
                component: RuntimeActivityComponents.ToolRunner,
                operation: "approve_tool",
                status: RuntimeActivityStatuses.Failed,
                startedAt: permStartedAt,
                endedAt: DateTimeOffset.UtcNow,
                durationMs: (long)(DateTimeOffset.UtcNow - permStartedAt).TotalMilliseconds,
                summary: $"Tool '{skill.SkillId}' denied — High permission requires user confirmation.",
                metadata: new Dictionary<string, string>
                {
                    ["tool_name"] = skill.SkillId,
                    ["permission_level"] = "High",
                    ["approval_result"] = "denied",
                    ["session_id"] = sessionId,
                },
                error: null,
                ct: CancellationToken.None);
            return false;
        }
        catch
        {
            // Activity 记录失败不阻断权限判定
            return false;
        }
    }
}
