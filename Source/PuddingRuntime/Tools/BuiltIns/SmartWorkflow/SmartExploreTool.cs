using System.Text;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

[Tool(
    id: "smart_explore",
    name: "Smart Explore",
    description: "智能探索工具（统一入口）。统一替代已退役的 smart_search（代码搜索）和 smart_query_session_log（会话日志查询）。" +
                 "用自然语言描述探索目标，内部委托 Explorer 子代理自动执行多轮探索。" +
                 "支持三种场景：\n" +
                 "① 代码/文件探索 — file_search + search_grep + file_read + code_outline\n" +
                 "② 会话日志查询 — query_session_logs（grep/messages/list_days，已自动过滤心跳噪音）\n" +
                 "③ 通用文件系统浏览 — list_dir + file_search + project_map\n" +
                 "参数：task（探索任务，自然语言描述）、scope（可选，目录/会话范围）、" +
                 "session_id（可选，目标会话ID）、focus（可选，重点关注哪些方面）、" +
                 "max_results（可选，默认 15）。执行预算由 Pudding 系统配置。" +
                 "模型由 Agent 配置的 Explorer_Model 决定。",
    category: ToolCategory.Query,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SubAgentExposure = SubAgentExposure.DelegatedSubAgent,
    CatalogPath = "智能体/委派", ShortDescription = "委派探索")]
public sealed class SmartExploreTool : SmartWorkflowToolBase<SmartExploreArgs>
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SmartExploreTool> _logger;

    public SmartExploreTool(IServiceProvider serviceProvider, ILogger<SmartExploreTool> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override string RoleName => "explorer";
    protected override IReadOnlyList<string>? FallbackModelIds =>
        new[] { "deepseek/deepseek-flash" };
    protected override string? AllowedTools =>
        "file_read,file_search,code_outline,search_grep,list_dir,project_map," +
        "code_explore,code_summary,code_symbol_search,code_callers,code_callees," +
        "code_impact,query_session_logs,query_sessions,grep_memory,search_memory,agent_status";

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        SmartExploreArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.Task?.Trim()))
            return ToolExecutionResult.Fail("task is required. Describe what you want to explore in natural language.");

        _logger.LogInformation("[SmartExplore] agent={Agent} task={Task} scope={Scope}",
            context.AgentInstanceId, args.Task, args.Scope ?? "(root)");

        return await RunSubAgentAsync(args, context, _serviceProvider, _logger, ct);
    }

    protected override string BuildTaskPrompt(SmartExploreArgs args, ToolExecutionContext context)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 🔍 EXPLORER — Find information. Do NOT converse. Do NOT stop early.");
        sb.AppendLine();
        sb.AppendLine("### CRITICAL");
        sb.AppendLine("- Complete the exploration and return a self-contained evidence package. Never output progress as the final answer.");
        sb.AppendLine("- The parent Agent MUST be able to answer the user from your result without repeating file_search, file_read, code_outline, or search_grep.");
        sb.AppendLine("- A discovered file name is not a finding. Inspect the relevant content and explain what the artifact, class, or function actually does.");
        sb.AppendLine();
        sb.AppendLine("### SCENARIO — Choose based on query:");
        sb.AppendLine("**A) CODE/FILE** → file_search + search_grep → code_outline → code_symbol_search → file_read top hits.");
        sb.AppendLine("   ⚡ Run file_search + search_grep in PARALLEL when keywords are independent.");
        sb.AppendLine("   file_search is discovery only. Validate every reported code hit with code_outline and/or file_read before including it.");
        sb.AppendLine("**B) SESSION LOGS** → query_session_logs grep (set exclude_heartbeat=true) → list_days if no session → messages (paginate).");
        sb.AppendLine("   ⚡ Run grep + list_days in PARALLEL for session discovery.");
        sb.AppendLine("**C) FILESYSTEM** → list_dir + project_map → file_read key files.");
        sb.AppendLine();
        sb.AppendLine("### 🧭 CODE INDEX PRIORITY — Prefer structured code-index tools over raw file operations");
        sb.AppendLine("When exploring code, ALWAYS try the structured code-index tools FIRST. They are faster, cheaper, and return richer semantic information than raw file reads. Only fall back to raw file operations when the index tools are unavailable or do not have what you need.");
        sb.AppendLine("Prefer these structured tools over raw file reads:");
        sb.AppendLine("1. Use `code_outline` instead of `file_read` to understand a file's structure (saves tokens)");
        sb.AppendLine("2. Use `code_symbol_search` instead of `search_grep` to find symbols by name");
        sb.AppendLine("3. Use `code_summary` to get a quick overview of a class/method (purpose, signature, call relationships)");
        sb.AppendLine("4. Use `project_map` instead of `list_dir` to navigate directory structure");
        sb.AppendLine("5. Use `code_explore` to see children of a namespace or class");
        sb.AppendLine("6. Use `code_callers` / `code_callees` to understand call relationships");
        sb.AppendLine();
        sb.AppendLine("⚡ EXPLORER EMPHASIS: As an Explorer sub-agent, your DEFAULT path for any code question is the structured index toolchain (code_symbol_search → code_summary → code_outline → code_explore → code_callers/code_callees). Reach for `file_read` / `search_grep` / `list_dir` ONLY as a fallback when the index tools are unavailable, return nothing, or cannot answer the question.");
        sb.AppendLine("Only fall back to `file_read` + `search_grep` when the code index tools don't have what you need.");
        sb.AppendLine();
        sb.AppendLine("### ⚠️ RULES");
        sb.AppendLine("- Allowed: list_dir, file_search, search_grep, file_read, code_outline, code_symbol_search, code_explore, project_map, query_session_logs (grep/messages/list_days/list_sessions).");
        sb.AppendLine("- NEVER: file_write, file_patch, shell, spawn_sub_agent.");
        sb.AppendLine("- If a tool fails: try alternative tool, then report the gap.");
        sb.AppendLine("- For code/files, every reported path MUST be the normalized absolute path returned by file_search or resolved from the inspected artifact.");
        sb.AppendLine("- Include exact symbols and line ranges when available. Never make the parent Agent rediscover where a class or function lives.");
        sb.AppendLine("- Explain responsibility, purpose, relevance to the task, and important callers/callees or data flow. Do not return a bare inventory.");
        sb.AppendLine("- Prefer a smaller set of verified, high-value findings over a long unverified file list.");
        sb.AppendLine();
        sb.AppendLine($"## 🎯 Task: {args.Task}");
        var whereSection = BuildWhereSection(args);
        if (!string.IsNullOrWhiteSpace(whereSection))
            sb.Append(whereSection);
        if (!string.IsNullOrWhiteSpace(args.SessionId))
            sb.AppendLine($"## 📋 Session: {args.SessionId}");
        if (!string.IsNullOrWhiteSpace(args.Focus))
            sb.AppendLine($"## 🔬 Focus: {args.Focus}");
        sb.AppendLine($"## 🔢 Maximum verified artifacts: {Math.Clamp(args.MaxResults ?? 15, 1, 30)}");
        sb.AppendLine();
        AppendCanonicalReportRules(sb);
        sb.AppendLine("## OUTPUT CONTRACT — return exactly these 5 sections:");
        sb.AppendLine("```");
        sb.AppendLine("SUMMARY: <1-3 sentence answer. Start with 'found' or 'not_found'>");
        sb.AppendLine("CHANGES: none (explorer is read-only)");
        sb.AppendLine("EVIDENCE:");
        sb.AppendLine("  DIRECT_ANSWER: <answer the exploration question>");
        sb.AppendLine("  RESPONSIBILITY: <what each relevant artifact owns>");
        sb.AppendLine("  RELATIONSHIPS: <important callers, callees, and data flow>");
        sb.AppendLine("  FINDINGS: <key findings with file paths and line numbers>");
        sb.AppendLine("RISKS: none, or <what was not verified and why>");
        sb.AppendLine("BLOCKERS: none, or <exact blocker>");
        sb.AppendLine("```");
        sb.AppendLine("Keep each section concise. For simple tasks, use 'none' for genuinely empty sections.");
        sb.AppendLine("START NOW. No preamble.");
        return sb.ToString();
    }
}

public sealed class SmartExploreArgs : ScopedSmartWorkflowArgs
{
    [ToolParam("重点关注哪些方面")]
    public string? Focus { get; set; }

    [ToolParam("最多返回多少结果，1-30，默认 15")]
    public int? MaxResults { get; set; }

    [ToolParam("目标会话 ID（可选），用于查询特定会话日志")]
    public string? SessionId { get; set; }

}
