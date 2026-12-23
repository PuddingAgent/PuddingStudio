namespace PuddingRuntime.Services.Skills;

/// <summary>
/// 关键词**匹配阶段**的过滤与匹配规则（缺陷卡 c3dd89b5）。
/// <para>
/// 背景：原 <see cref="SkillEnforcerService.EnforceAsync"/> 用 <c>messageLower.Contains(keyword)</c> 纯子串匹配，
/// 无最小长度、无词边界、无停用词、无单回合字节上限；关键词里只要出现 <c>in</c>/<c>on</c>/<c>to</c>/<c>id</c>/<c>os</c>
/// 这类两字母短词或中英文高频虚词，任意消息都会命中，4 天误注入 12.68 MB 上下文。
/// </para>
/// <para>
/// ⛔ 边界纪律：本类型只在**匹配阶段**使用。关键词归一
/// （<c>PuddingCode.Skills.Retrieval.SkillKeywordNormalization.Collect</c>）的语义不得改动 ——
/// G1 盘点报告与 G4 归属探针逐字依赖它；这里不改「技能声明了哪些关键词」，只决定「哪些关键词允许参与匹配」。
/// </para>
/// </summary>
public static class SkillKeywordMatcher
{
    /// <summary>
    /// ASCII 关键词的最小长度：2 字母子串命中整段技能正文是原 bug 的直接来源。
    /// </summary>
    public const int MinimumAsciiKeywordLength = 3;

    /// <summary>
    /// 中英文停用词黑名单（比较大小写不敏感）。
    /// 只挡高频虚词与通用两字母标识，不挡任何具体领域名词（alpha/beta/api/sql 等均可用）。
    /// </summary>
    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        // ── English ──────────────────────────────────────────────
        "a", "an", "the", "and", "or", "but", "if", "then", "else", "of", "to", "in", "on", "at", "by",
        "for", "with", "from", "as", "is", "are", "was", "were", "be", "been", "being", "am",
        "do", "does", "did", "done", "have", "has", "had", "having",
        "it", "its", "this", "that", "these", "those", "i", "me", "my", "we", "our",
        "you", "your", "he", "she", "him", "her", "his", "they", "them", "their",
        "not", "no", "so", "up", "out", "over", "under", "into", "onto", "upon",
        "about", "after", "before", "between", "during", "through", "than", "too", "very",
        "just", "also", "only", "can", "could", "should", "would", "will", "shall", "may", "might", "must",
        "there", "here", "when", "where", "which", "who", "whom", "whose", "what", "why", "how",
        "all", "any", "both", "each", "few", "more", "most", "other", "some", "such", "own", "same",
        "per", "via", "etc", "id", "os", "ok", "vs", "eg", "ie",

        // ── 中文高频虚词 / 代词 / 连词 ───────────────────────────
        "的", "了", "和", "是", "在", "我", "你", "他", "她", "它", "们", "这", "那",
        "就", "都", "也", "还", "又", "很", "与", "及", "或", "把", "被", "让", "给",
        "对", "从", "到", "向", "于", "之", "其", "而", "且", "但", "吧", "呢", "啊",
        "吗", "哦", "嗯", "呀", "嘛", "着", "过", "得", "地", "个",
        "我们", "你们", "他们", "这个", "那个", "什么", "怎么", "如何", "一个", "一下",
        "没有", "不是", "就是", "还是", "已经", "因为", "所以", "如果", "但是", "然后",
        "而且", "可以",
    };

    /// <summary>关键词是否在停用词黑名单中（整词精确匹配，大小写不敏感）。</summary>
    public static bool IsStopword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return false;

        return Stopwords.Contains(keyword.Trim());
    }

    /// <summary>
    /// 关键词是否**允许参与匹配**：非空白、不在停用词表、ASCII 关键词长度 ≥ 3、
    /// 且纯 ASCII 多词短语不能全由停用词组成。
    /// </summary>
    public static bool IsMatchableKeyword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return false;

        var trimmed = keyword.Trim();
        if (Stopwords.Contains(trimmed))
            return false;

        if (!IsAllAscii(trimmed))
            return true;

        if (trimmed.Length < MinimumAsciiKeywordLength)
            return false;

        // 多词 ASCII 短语（以空白分隔）若每个词都是停用词，同样不携带有效信号
        return !AreAllWhitespaceTokensStopwords(trimmed);
    }

    /// <summary>
    /// 关键词是否命中消息。
    /// <list type="bullet">
    /// <item>ASCII 关键词：整词边界匹配（单词字符 = <c>[A-Za-z0-9_]</c>），禁止子串命中；
    /// CJK 等非单词字符视为词边界，因此「用alpha测试」仍能命中 <c>alpha</c>。</item>
    /// <item>含非 ASCII 字符的关键词（中文等）：按不区分大小写的子串匹配
    /// （中文没有空格分词，且中文停用词已由黑名单挡住）。</item>
    /// </list>
    /// </summary>
    public static bool Matches(string? keyword, string? message)
    {
        if (string.IsNullOrEmpty(message) || !IsMatchableKeyword(keyword))
            return false;

        var trimmed = keyword!.Trim();

        if (!IsAllAscii(trimmed))
            return message.Contains(trimmed, StringComparison.OrdinalIgnoreCase);

        var searchFrom = 0;
        while (searchFrom <= message.Length - trimmed.Length)
        {
            var index = message.IndexOf(trimmed, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return false;

            var end = index + trimmed.Length;
            var leftBoundary = !IsAsciiWordChar(trimmed[0])
                || index == 0
                || !IsAsciiWordChar(message[index - 1]);
            var rightBoundary = !IsAsciiWordChar(trimmed[^1])
                || end == message.Length
                || !IsAsciiWordChar(message[end]);

            if (leftBoundary && rightBoundary)
                return true;

            searchFrom = index + 1;
        }

        return false;
    }

    private static bool IsAllAscii(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAscii(c))
                return false;
        }

        return true;
    }

    /// <summary>ASCII 单词字符：<c>[A-Za-z0-9_]</c>（与正则 <c>\w</c> 的 ASCII 部分一致）。</summary>
    private static bool IsAsciiWordChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool AreAllWhitespaceTokensStopwords(string trimmed)
    {
        var anyToken = false;
        foreach (var token in trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            anyToken = true;
            if (!Stopwords.Contains(token))
                return false;
        }

        // 纯空白已在入口挡住；这里保守地视为不可匹配
        return anyToken;
    }
}
