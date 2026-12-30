using PuddingGrep;

namespace PuddingCode.Tools.Retrieval;

/// <summary>Translate the retrieval contract to a reusable L1 matcher before starting a scan.</summary>
public sealed class RetrievalMatcher
{
    internal GrepMatcher Engine { get; }

    private RetrievalMatcher(RetrievalMatchMode mode, RetrievalCaseMode caseMode, GrepMatcher matcher)
    {
        Mode = mode;
        CaseMode = caseMode;
        Engine = matcher;
    }

    /// <summary>匹配模式。</summary>
    public RetrievalMatchMode Mode { get; }

    /// <summary>大小写模式。</summary>
    public RetrievalCaseMode CaseMode { get; }

    /// <summary>
    /// 创建匹配器。失败时 <paramref name="matcher"/> 为 null，且 <paramref name="contractError"/>
    /// 给出可读原因（非法正则时包含原始 pattern）。
    /// </summary>
    public static bool TryCreate(
        RetrievalMatchMode mode,
        RetrievalCaseMode caseMode,
        string query,
        TimeSpan regexTimeout,
        out RetrievalMatcher? matcher,
        out string? contractError)
    {
        matcher = null;
        contractError = null;

        if (mode is not (RetrievalMatchMode.Literal or RetrievalMatchMode.Regex))
        {
            contractError = $"unsupported match mode: {mode}";
            return false;
        }

        if (caseMode is not (RetrievalCaseMode.Sensitive or RetrievalCaseMode.Insensitive))
        {
            contractError = $"unsupported case mode: {caseMode}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            contractError = "query is required";
            return false;
        }

        if (mode == RetrievalMatchMode.Regex)
        {
            if (regexTimeout <= TimeSpan.Zero && regexTimeout != Timeout.InfiniteTimeSpan)
            {
                contractError = $"regexTimeout must be positive: {regexTimeout}";
                return false;
            }

            try
            {
                var regex = GrepMatcher.ForRegex(query, caseMode == RetrievalCaseMode.Sensitive, regexTimeout);
                matcher = new RetrievalMatcher(mode, caseMode, regex);
            }
            catch (ArgumentException ex)
            {
                contractError = $"invalid regex pattern '{query}': {ex.Message}";
                return false;
            }
        }
        else
        {
            matcher = new RetrievalMatcher(mode, caseMode,
                GrepMatcher.ForLiteral(query, caseMode == RetrievalCaseMode.Sensitive));
        }

        return true;
    }

    public RetrievalMatchOutcome TryMatch(string? line, CancellationToken ct) => Engine.TryMatch(line, ct) switch
    {
        GrepMatchOutcome.Matched => RetrievalMatchOutcome.Match,
        GrepMatchOutcome.NoMatch => RetrievalMatchOutcome.NoMatch,
        GrepMatchOutcome.Timeout => RetrievalMatchOutcome.Timeout,
        _ => throw new InvalidOperationException("Unknown grep result.")
    };

    public bool IsMatch(string line) => TryMatch(line, CancellationToken.None) == RetrievalMatchOutcome.Match;
}
