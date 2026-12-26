using System.Text;
using System.Text.RegularExpressions;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntime.Services;

/// <summary>Deterministic boot projection. Never modifies the underlying user documents.</summary>
internal static class MainAgentContext
{
    internal static bool Applies(ContextRequest r) => r.LoadedToolIds != null
        && r.DelegationDepth is not > 0 && !r.SessionId.Contains("-sub-", StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(r.ConfigurationAgentInstanceId) || r.ConfigurationAgentInstanceId == r.AgentInstanceId);

    // PATH visibility is not authorization or proof of a working WSL distribution.
    // Only check named launchers. No shell execution or disclosure of the user's PATH.
    private static readonly Lazy<string> EnvironmentHint = new(() =>
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Trim('"')).Where(d => Path.IsPathFullyQualified(d) && !d.StartsWith(@"\\")).ToArray();
        bool Has(string name) => dirs.Any(d => OperatingSystem.IsWindows()
            ? File.Exists(Path.Combine(d, name + ".exe")) || File.Exists(Path.Combine(d, name + ".cmd"))
            : File.Exists(Path.Combine(d, name)));
        var installed = new[] { "pwsh", "powershell", "cmd", "wsl", "bash", "sh", "git", "rg", "dotnet",
            "node", "pnpm", "npm", "py", "python", "python3", "go", "cargo", "java", "docker" }.Where(Has);
        return $"Shell参数={string.Join("/", HostShellResolver.SupportedShells.Order(StringComparer.Ordinal))}；" +
               $"PATH可见={string.Join(",", installed)}。pwsh=PowerShell 7；WSL需确认发行版。";
    });

    internal static string Host => EnvironmentHint.Value;

    internal static string Workspace(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\"))
            return "";
        var markers = new[] { "AGENTS.md", "code_map.md", "README.md", "global.json", "Directory.Build.props",
            "pnpm-lock.yaml", "package.json", "pyproject.toml", "go.mod", "Cargo.toml" }
            .Where(n => File.Exists(Path.Combine(root, n))).ToList();
        if (Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git"))) markers.Add("Git");
        return markers.Count == 0 ? "" : "工作目录入口=" + string.Join(",", markers);
    }

    // Explicit admin instructions are never passed through this projection.
    private static readonly Regex Protected = new(
        @"必须|不得|禁止|严禁|强制|安全|只读|永不|绝不|授权|审批|敏感|密钥|隐私|不许|切勿|不可|务必|确认|用户裁定|红线|护栏|不要|不能|\b(must|never|do not|always|only|deny|forbidden|approval|permission|secret|privacy|safety|security)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Only procedural sections of the instance AGENTS file are eligible. Unknown
    // sections use the ordinary projection. Explicit boundaries stay in the stable prefix.
    private static readonly Regex Boundary = new(
        @"不得|禁止|严禁|安全|只读|永不|绝不|授权|权限|审批|敏感|密钥|隐私|凭证|令牌|密码|不许|切勿|不可|确认|红线|护栏|不要|不能|泄露|外发|删除|破坏|风险|同意|许可|\b(never|do not|deny|forbidden|approval|permission|secret|privacy|safety|security|consent|password|credential|token|delete)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly (string[] Headings, string[] Triggers)[] Procedures =
    [
        (["子代理", "委派", "模型分工", "协作", "派发", "delegation"],
            ["子代理", "委派", "协作", "分工", "派发", "多智能体", "subagent", "sub-agent", "delegate"]),
        (["代码", "开发", "检索工具", "缺陷修复", "项目导航", "架构", "git", "编译", "构建", "部署", "发布", "build"],
            ["代码", "开发", "项目", "仓库", "修复", "编译", "构建", "提交", "部署", "发布", "测试", "重构", "git", "build", "deploy", "patch", "debug"]),
        (["图片", "音频", "语音", "多模态", "视频"],
            ["图片", "图像", "截图", "音频", "语音", "配图", "多模态", "视频", "image", "audio", "video"]),
        (["钉钉", "群聊", "企业内部群"], ["钉钉", "群聊", "群里", "群消息", "dingtalk"])
    ];

    private static int Procedure(string heading)
    {
        for (var index = 0; index < Procedures.Length; index++)
            if (Procedures[index].Headings.Any(name => heading.Contains(name, StringComparison.OrdinalIgnoreCase)))
                return index;
        return -1;
    }

    private static bool KeepProcedure(string line) => Boundary.IsMatch(line)
        || (Conditional.IsMatch(line) && Protected.IsMatch(line));

    internal static string ProcedureHints(string? agents, string userMessage)
    {
        if (string.IsNullOrWhiteSpace(agents) || agents.Length <= 600 || string.IsNullOrWhiteSpace(userMessage)) return "";
        var active = Procedures.Select(p => p.Triggers.Any(t =>
            userMessage.Contains(t, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!active.Contains(true)) return "";

        var hints = new StringBuilder();
        string? heading = null;
        var inFence = false;
        foreach (var raw in agents.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (Fence(line)) { inFence = !inFence; continue; }
            if (inFence || line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                var topic = Procedure(line);
                heading = topic >= 0 && active[topic] ? line : null;
                continue;
            }
            if (heading == null || KeepProcedure(line) || !Protected.IsMatch(line)) continue;
            if (hints.Length + heading.Length + line.Length > 1200) continue;
            if (heading.Length > 0) hints.AppendLine(heading);
            heading = "";
            hints.AppendLine(raw);
        }
        return hints.Length == 0 ? "" : "[AGENTS 专项摘录，执行前查完整约定]\n" + hints;
    }

    private static bool Fence(string line) =>
        line.StartsWith("\u0060\u0060\u0060", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal);

    private static readonly Regex Conditional = new(
        @"除非|仅当|否则|例外|前提|若|如果|当.{0,20}时|只有|仅限|一律|始终|切记|允许|禁止|严禁|授权|敏感|隐私|密钥|审批|凭证|令牌|密码|[“”「」]|\b(if|unless|except|when|secret|approval|permission)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Never cut inside a sentence, a table, quoted text, or through a multi-sentence
    // condition/exception. Preserve the lead so an obligation retains its subject.
    private static string CondenseParagraph(string raw)
    {
        if (raw.Length < 120 || !raw.Contains('。') || raw.Contains('|') || Conditional.IsMatch(raw)) return raw;
        var parts = raw.Split('。');
        if (parts.Length < 4 || parts.Any(p => p.Count(c => c == (char)96) % 2 != 0)) return raw;
        var sb = new StringBuilder();
        var gap = false;
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i > 0 && !Protected.IsMatch(part) && !Boundary.IsMatch(part))
            {
                if (part.Length > 0) gap = true;
                continue;
            }
            if (gap) sb.Append('…');
            gap = false;
            sb.Append(part);
            if (i + 1 < parts.Length) sb.Append('。');
        }
        if (gap) sb.Append('…');
        return sb.Length + 32 < raw.Length ? sb.ToString() : raw;
    }

    internal static string Project(string? text, string document, int introChars, bool allowBrief)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (!allowBrief || text.Length <= introChars + 240) return text;
        var output = new StringBuilder();
        var skipped = 0;
        var specialized = false;
        var inFence = false;
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var fence = Fence(line);
            var heading = !inFence && line.StartsWith('#');
            if (heading && document == "AGENTS") specialized = Procedure(line) >= 0;
            var protectedLine = specialized ? KeepProcedure(line) : Protected.IsMatch(line);
            if ((!specialized && output.Length < introChars) || protectedLine || inFence || fence ||
                heading && line.Length < 96)
            {
                var projected = document == "AGENTS" && !heading && !inFence && !fence
                    ? CondenseParagraph(raw) : raw;
                if (projected != raw) skipped++;
                output.AppendLine(projected);
            }
            else skipped++;
            if (fence) inFence = !inFence;
        }
        if (skipped == 0) return text;
        if (document == "AGENTS")
            output.Append("开发、提交、构建部署、委派、群聊和多模态操作前，先查对应专项规则。");
        output.Append($"[已精简 {document}，涉及本节先用 agent_skill(action=guidance,query={document}) 读完整约定。]");
        return output.ToString();
    }

    internal static string UniqueBlocks(string text, string? already = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var blocks = text.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var block in blocks)
        {
            var trimmed = block.Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed) ||
                (trimmed.Length >= 24 && already?.Contains(trimmed, StringComparison.Ordinal) == true)) continue;
            result.Add(block);
        }
        return result.Count == blocks.Length ? text : string.Join("\n\n", result);
    }

    // The memory service has already sorted summary, then important/recent pages.
    // Prefer whole records. Never write the projection back to the owner's library.
    internal static string OrganizePinned(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<string>();
        foreach (var row in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var key = row.Trim();
            if (key.Length == 0 || !seen.Add(key)) continue;
            rows.Add(row);
        }
        return string.Join("\n", rows);
    }

    // Preserve the source and all continuation lines of each retrieved record. An anchor
    // in a pinned note or recent user-visible recall is sufficient to avoid another copy.
    internal static string FilterRecall(string source, string pinned, IReadOnlyList<ChatMessage> history, int limit)
    {
        if (!source.Contains("--- LAYER: L6-CONTEXT-AUGMENT ---", StringComparison.Ordinal))
            return UniqueBlocks(source, pinned);
        var text = source.ReplaceLineEndings("\n");
        var start = text.IndexOf("\n- [", StringComparison.Ordinal);
        var end = text.LastIndexOf("\n[SYSTEM]", StringComparison.Ordinal);
        if (start < 0 || end <= start) return UniqueBlocks(source, pinned);
        var header = text[..start];
        var footer = text[end..];
        var recent = history.Reverse().Where(m => m.Role == ChatRole.User).Take(5)
            .Select(m => m.Content).Where(t => t?.Contains("L6-CONTEXT-AUGMENT", StringComparison.Ordinal) == true).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var records = new StringBuilder();
        var budget = limit - PuddingCode.Platform.ContextUsageSnapshotStore.CountTokens(header + footer);
        foreach (var item in text[(start + 4)..end].Split("\n- [", StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = item.IndexOf("] ", StringComparison.Ordinal);
            var body = item[(cut < 0 ? 0 : cut + 2)..].Trim();
            if (body.Length == 0 || !seen.Add(body)) continue;
            if (body.Length >= 24 && (pinned.Contains(body, StringComparison.Ordinal)
                || recent.Any(t => t!.Contains(body, StringComparison.Ordinal)))) continue;
            var entry = "\n- [" + item.TrimEnd();
            var size = PuddingCode.Platform.ContextUsageSnapshotStore.CountTokens(entry);
            if (size > budget) continue;
            records.Append(entry);
            budget -= size;
        }
        return records.Length == 0 ? "" : header + records + footer;
    }

    internal static string Roster(string text, int limit)
    {
        if (PuddingCode.Platform.ContextUsageSnapshotStore.CountTokens(text) <= limit) return text;
        const string more = "其余成员及实时状态请查智能体名册。";
        var output = new StringBuilder();
        var remaining = limit - PuddingCode.Platform.ContextUsageSnapshotStore.CountTokens(more);
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var cost = PuddingCode.Platform.ContextUsageSnapshotStore.CountTokens(line + "\n");
            if (cost > remaining) break;
            output.AppendLine(line);
            remaining -= cost;
        }
        return output.Append(more).ToString();
    }

    internal static string Situational(ContextRequest r)
    {
        var sb = new StringBuilder();
        bool Needs(params string[] names) => names.Any(t => r.UserMessage?.Contains(t, StringComparison.OrdinalIgnoreCase) == true);
        if (Needs("记忆", "偏好", "记住", "习惯", "memory"))
            sb.AppendLine("整理记忆先查既有约定，按主题合并同义项，保留来源和更正；冲突以最近明确指令为准。勿将临时任务、敏感值写入长期记忆。");
        if (Needs("语音", "朗读", "voice", "send_voice")) SystemPromptBuilder.AppendVoiceOutputProtocol(sb);
        if (Needs("语音", "录音", "音频", "audio", "asr", ".wav", ".mp3", ".m4a")) SystemPromptBuilder.AppendAudioInputProtocol(sb);
        if (Needs("图片", "图像", "海报", "绘图", "画图", "生图", "配图", "image", "插画", "照片", "截图"))
            SystemPromptBuilder.AppendImageOutputProtocol(sb);
        if (Needs("代码", "编译", "修复", "开发", "补丁", "改文件", "patch", "build", "终端", "shell"))
            sb.AppendLine("按需查找文件编辑和终端工具，长日志按片段读取。");
        if (Needs("协作", "委派", "智能体", "派发", "agent"))
            sb.AppendLine("名册只作寻址，派发前核对当前状态与职责；按需用 search_tools 查找子代理（spawn_sub_agent/smart_*）或施工队（manage_agents）。");
        if (Needs("协作", "同伴", "插话", "插嘴", "纠偏", "peek"))
            sb.AppendLine("用 search_tools 找 hub_peek_peer 查看同伴进度、hub_steer_peer 给同伴提建议。对子代理用 query_sub_agents 的 peek 和 spawn_sub_agent 的 steer。排队后请勿反复发送或轮询。");
        if (Needs("任务", "看板", "认领", "派单", "task", "kanban"))
            sb.AppendLine("任务看板：名下任务用 search_tools 找 task_list/task_get/task_claim/task_update；跨智能体管理找 manage_tasks。");
        if (Needs("待办", "拆解", "清单", "todo"))
            sb.AppendLine("拆解待办：用 search_tools 找 todo_read/todo_write/todo_check，按作用域维护。");
        if (Needs("目标", "长任务", "暂停", "恢复", "交接", "goal", "handoff"))
            sb.AppendLine("目标与交接：私有 goal.md 用 goal_read/goal_update，会话状态机用 goal_start/pause/resume/cancel，跨轮摘要用 context_handoff。");
        if (Needs("流水线", "工作流", "订阅", "事件", "pipeline", "workflow"))
            sb.AppendLine("编排与事件：用 search_tools 找 manage_pipeline、event_subscribe。");
        if (Needs("消息", "通知", "飞书", "收件箱", "inbox", "message"))
            sb.AppendLine("消息协作：先用 list_agents（或 list_feishu_recipients）取地址，再用 send_message/receive_messages。");
        if (r.SessionHistory.Any(m => m.IsContextSummary || (m.Role != ChatRole.Tool &&
            m.Content?.Contains(ContextSummaryMarkers.WarmPrefixCheckpoint, StringComparison.Ordinal) == true)))
            sb.AppendLine("恢复工作：以最近用户更正为准，核对交接中的目标、进度、证据、阻塞和下一步。核实已完成的外部操作再决定是否重试。");
        return sb.ToString();
    }
}
