using System.Text;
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
    CatalogPath = "任务与工作流/目标", ShortDescription = "读取目标")]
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
                    var (content, truncated) = ReadWithSizeLimit(agentGoalPath);
                    _logger.LogDebug("[GoalRead] Read agent goal.md agent={Agent} size={Size} truncated={Truncated}",
                        agentInstanceId, content.Length, truncated);
                    return new GoalReadResult
                    {
                        Status = "ok",
                        AgentInstanceId = agentInstanceId,
                        Path = "agents/" + agentInstanceId + "/goal.md",
                        Content = content,
                        Truncated = truncated,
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
            var (content, truncated) = ReadWithSizeLimit(wsGoalPath);
            _logger.LogDebug("[GoalRead] Read workspace goal.md workspace={Workspace} size={Size} truncated={Truncated}",
                workspaceId, content.Length, truncated);
            return new GoalReadResult
            {
                Status = "ok",
                WorkspaceId = workspaceId,
                Path = "workspaces/" + workspaceId + "/goal.md",
                Content = content,
                Truncated = truncated,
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
        var fileInfo = new FileInfo(filePath);
        var totalBytes = fileInfo.Length;

        if (totalBytes <= ReadLimitBytes)
        {
            return (File.ReadAllText(filePath, Encoding.UTF8), false);
        }

        // 读取尾部 ReadLimitBytes 字节
        var buffer = new byte[ReadLimitBytes];
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(Math.Max(0, totalBytes - ReadLimitBytes), SeekOrigin.Begin);
        var bytesRead = fs.Read(buffer, 0, ReadLimitBytes);

        // 跳过起始位置可能的残缺 UTF-8 字节（多字节字符的续字节以 10xxxxxx 开头）
        var start = 0;
        while (start < bytesRead && (buffer[start] & 0xC0) == 0x80)
            start++;

        var tailContent = Encoding.UTF8.GetString(buffer, start, bytesRead - start);

        // 尽量在第一个换行符之后开始，保留完整行
        var newlineIdx = tailContent.IndexOf('\n');
        if (newlineIdx >= 0 && newlineIdx < tailContent.Length - 1)
            tailContent = tailContent[(newlineIdx + 1)..];

        var totalKB = totalBytes / 1024.0;
        var warning = $"[goal.md 共 {totalKB:F1} KB，超过读取上限 {ReadLimitBytes / 1024.0:F0} KB，以下为文件最近内容。"
            + "建议整理或归档历史内容到 memory/ 或记忆库，并用 goal_update 覆盖写回"
            + "（如当前未加载 goal_update，请先调用 search_tools(query=\"goal_update\") 加载；"
            + "覆盖模式传 content_base64=\"<UTF-8 内容的 Base64>\"，追加模式传 append，二者至少传其一）。]\n\n";

        return (warning + tailContent, true);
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
}
