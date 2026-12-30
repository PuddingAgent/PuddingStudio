using System.Text.RegularExpressions;

namespace PuddingMemoryEngine.Services;

/// <summary>Local, extractive classification. Never infer a rule from a progress report.</summary>
public sealed partial record CatalogEntry(string Topic, string Kind, string Title, string Body, bool Important)
{
    private static readonly (string Topic, string[] Words)[] Subjects =
    [
        ("01 界面与交互", ["界面", "前端", "布局", "按钮", "气泡", "WinUI", "WebView", "侧栏", "样式", "输入框", "UI "]),
        ("02 记忆与检索", ["记忆", "召回", "检索", "embedding", "向量", "全文搜索", "AutoDream"]),
        ("03 模型与上下文", ["上下文", "模型", "推理", "token", "provider", "压缩", "LLM"]),
        ("04 智能体与调度", ["Agent", "智能体", "调度", "工作流", "任务", "队列", "心跳", "技能"]),
        ("05 数据与存储", ["SQLite", "数据库", "索引", "存储", "数据表", "持久化", "缓存"]),
        ("06 通信与集成", ["网络", "连接", "接口", "认证", "飞书", "钉钉", "消息", "HTTP", "WebSocket"]),
        ("07 环境与交付", ["进程", "命令", "终端", "环境", "构建", "编译", "部署", "启动", "Windows", "Guardian", "测试", "依赖", "路径"]),
        ("08 开发规范", ["代码库", "验收", "判据", "回归", "验证", "证据", "断言", "规程", "规范", "代码", "文档", "命名", "提交", "分支", "目录"])
    ];

    public static string Subject(string text) => Subjects.Select(pair => (pair.Topic,
            Score: pair.Words.Sum(word => text.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1 : 0)))
        .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Select(x => x.Topic).FirstOrDefault() ?? "09 通用知识";

    [GeneratedRegex(@"(?i)(?:\b(?:git|dotnet|pnpm|npm|powershell|pwsh|cmd|grep|rg)\s+|\b(?:Get|Set|Copy|Remove|Invoke|Start|Stop|Move|New|Add|Test|Select|Write|Read)-[A-Z]+|终端执行|工作目录[:：]|退出码|\bcommit\b|\b[\da-f]{7,}\b|turnid|sessionid|sk-|password|密钥|密码|bearer\s|api[_ -]?key|令牌|[a-z]:[\\/]|https?://|\d{4}[-/]\d{1,2}[-/]\d{1,2}|本轮|本次|已完成|已提交|已交付|测试通过|个测试|下一步|进度汇报|流水账|任务书写|已修复|已推送|已部署|已合并|今日完成|进度更新|心跳汇报|待确认|待办|猜测|可能是|尚未|未验证|未解决|待验证|推测|怀疑)")]
    private static partial Regex Noise();

    [GeneratedRegex(@"^(?:[\s#>*·•\-]+|\d{1,2}[.、)）]\s*)+")]
    private static partial Regex Prefix();

    [GeneratedRegex(@"(?:用户(?:明确要求|长期偏好|明确偏好|明确规定|偏好|明确指定|长期要求)|长期约定|长期规则|永久规则|项目约定|架构约束|团队约定|设计原则|架构原则|处置原则|固定规则|强制约定|以后统一|一律使用)")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^(?:根因|原因定位|问题根因|故障原因|根本原因)(?:是|为|[:：])\s*(.+)$")]
    private static partial Regex Cause();

    [GeneratedRegex(@"^(?:修复方法|解决方案|解决方法|解决办法|正确做法|修复方式|修复方案|规避方法|修复|对策|解法)(?:是|为|[:：])\s*(.+)$")]
    private static partial Regex Remedy();

    [GeneratedRegex(@"^(?:正确做法|正确用法|正确方式|关键教训|核心教训|通用教训|经验教训|教训|避坑|强制规则|规则|正确路径|最佳实践|约定)(?:[：:]|是)\s*(.+)$")]
    private static partial Regex Lesson();

    public static bool IsLog(string value) => Noise().IsMatch(value) ||
        value.Contains("TASK_COMPLETED", StringComparison.OrdinalIgnoreCase);

    private static string Clean(string value) => Prefix().Replace(value.Trim().Replace("**", ""), "").Trim();

    public static string Heading(string value)
    {
        var text = Clean(value).Replace("`", "").Trim('【', '】', ' ', '。');
        var end = text.IndexOfAny(['。', '；', '\n', '\r', '！']);
        if (end > 4) text = text[..end];
        if (text.Length <= 48) return text;
        var boundary = text.LastIndexOfAny(['，', '、', ' ', '：'], 47);
        return text[..(boundary >= 18 ? boundary : 47)].TrimEnd() + "…";
    }

    public static CatalogEntry? Extract(string body)
    {
        if (body.Length is < 10 or > 12000 || body.StartsWith("[终端执行记录]")) return null;
        var paragraphs = body.Split(['\n', '。', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Clean).Take(100).ToList();
        foreach (var text in paragraphs)
        {
            if (text.Length is < 14 or > 190 || IsLog(text) || text.Contains('?') || text.Contains('？')) continue;
            var match = Rule().Match(text);
            if (!match.Success || match.Index > 6 || text.Length - match.Index - match.Length < 9) continue;
            var preference = match.Value.StartsWith("用户");
            var fact = text[(match.Index+match.Length)..].TrimStart('：', ':', ' ', '，');
            if (fact.Length < 9 || fact.StartsWith("不要记住") || fact.Contains("临时")) continue;
            return new(Subject(text), preference ? "01 用户偏好" : "02 长期约定", Heading(fact), text, preference);
        }

        // Cause and fix must be adjacent, complete statements. Never combine arbitrary
        // paragraphs from a long troubleshooting session into a purported solution.
        for (var i = 0; i + 1 < paragraphs.Count; i++)
        {
            var a = Cause().Match(paragraphs[i]);
            var b = Remedy().Match(paragraphs[i+1]);
            if (!a.Success || !b.Success || IsLog(a.Value) || IsLog(b.Value)) continue;
            var cause = a.Groups[1].Value.Trim();
            var remedy = b.Groups[1].Value.Trim();
            if (cause.Length is < 12 or > 180 || remedy.Length is < 12 or > 240 || cause == remedy) continue;
            return new(Subject(cause + remedy), "03 排障经验", Heading(cause),
                $"**根因**\n\n{cause}\n\n**解决方法**\n\n{remedy}", false);
        }
        foreach (var text in paragraphs)
        {
            var matched = Lesson().Match(text);
            var advice = matched.Groups[1].Value.Trim();
            if (!matched.Success || advice.EndsWith("——") || advice.Length is < 20 or > 210 || IsLog(advice) ||
                advice.IndexOfAny(['?', '？', '①', '②', '|', '…']) >= 0 ||
                !new[] { "必须", "不要", "应当", "需要", "应先", "避免", "不能", "禁止", "先", "才能", "否则", "始终" }
                    .Any(advice.Contains)) continue;
            return new(Subject(advice), "05 实践方法", Heading(advice), advice, false);
        }
        return null;
    }
}
