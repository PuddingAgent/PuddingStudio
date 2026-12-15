namespace PuddingHarnessAudit;

public sealed record Cohort(string ProviderId, string ModelId, string HarnessVersion);
public sealed record Metrics(int Turns, double MeanRounds, double? HarnessTax, double? SpillRate,
    double? CacheHitRatio, double? ToolFailureRate, double SteeringRate, double RetryRate);
public sealed record Finding(string Detector, string Subject, int Hits, int Samples, string Conclusion);
public sealed record AuditGroup(Cohort Key, Metrics Metrics, Finding[] Findings);
public sealed record ModelVersionDiff(Cohort A, Cohort B, Metrics Baseline, Metrics Candidate);
public sealed record AuditReport(AuditGroup[] Groups, ModelVersionDiff[] Comparisons, int SkippedLines);
public sealed record AuditOptions(int QuietDays = 7, double TaxThreshold = .30, double CacheDrop = .30,
    int MinimumFailures = 3, double FailureThreshold = .20);

public static class HarnessAnalyzer
{
    public static AuditReport Analyze(IEnumerable<HarnessTurn> turns, AuditOptions? options = null,
        int skippedLines = 0)
    {
        var o = options ?? new();
        if (o.QuietDays < 1 || o.MinimumFailures < 1 || o.TaxThreshold is < 0 or > 1 ||
            o.CacheDrop is <= 0 or > 1 || o.FailureThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(options));

        var groups = turns.GroupBy(t => new Cohort(t.ProviderId, t.ModelId, t.HarnessVersion))
            .OrderBy(g => g.Key.ProviderId, StringComparer.Ordinal)
            .ThenBy(g => g.Key.ModelId, StringComparer.Ordinal)
            .ThenBy(g => g.Key.HarnessVersion, StringComparer.Ordinal)
            .Select(g =>
            {
                var rows = g.OrderBy(t => t.CompletedAt).ToArray();
                return new AuditGroup(g.Key, Measure(rows), [
                    .. SpillBounce(rows), .. HarnessTax(rows, o), .. DeadOrNoisyHook(rows, o),
                    .. CacheThrash(rows, o), .. ToolFriction(rows, o)]);
            }).ToArray();
        return new(groups, [], skippedLines);
    }

    // Hold the provider and the other axis fixed. Never pool unrelated versions.
    public static ModelVersionDiff[] Compare(AuditGroup[] groups, bool byModel, string a, string b)
    {
        string Axis(Cohort k) => byModel ? k.ModelId : k.HarnessVersion;
        return (from x in groups where Axis(x.Key) == a
                from y in groups where Axis(y.Key) == b && x.Key.ProviderId == y.Key.ProviderId &&
                    (byModel ? x.Key.HarnessVersion == y.Key.HarnessVersion : x.Key.ModelId == y.Key.ModelId)
                select new ModelVersionDiff(x.Key, y.Key, x.Metrics, y.Metrics)).ToArray();
    }

    private static double? Ratio(double numerator, double denominator) => denominator > 0 ? numerator / denominator : null;
    private static double Local(HarnessTurn t) => (double)(t.ContextAssembleMs ?? 0) + (t.LlmPrepareMs ?? 0) + (t.CompactionMs ?? 0);

    private static Metrics Measure(HarnessTurn[] turns)
    {
        var local = turns.Sum(Local);
        var tools = turns.Sum(t => (double)t.Tools.Length);
        var usage = turns.SelectMany(t => t.Rounds).Where(r => r.CacheHitRatio.HasValue).ToArray();
        return new(turns.Length, turns.Average(t => t.RoundCount),
            Ratio(local, local + turns.Sum(t => (double)t.ModelMs)),
            Ratio(turns.Sum(t => t.ToolSpills.Length), tools),
            Ratio(usage.Sum(r => (double)r.CachedTokens!.Value), usage.Sum(r => (double)r.PromptTokens!.Value)),
            Ratio(turns.Sum(t => t.ToolFailureCount), tools),
            turns.Count(t => t.Steering) / (double)turns.Length, turns.Count(t => t.Retries > 0) / (double)turns.Length);
    }

    private static IEnumerable<Finding> SpillBounce(HarnessTurn[] turns)
    {
        foreach (var g in turns.SelectMany(t => t.ToolSpills).GroupBy(s => (s.Tool, s.LimitBytes)))
        {
            var bounced = g.Where(s => s.ReadBack || s.Reran).ToArray();
            if (bounced.Length == 0) continue;
            var limit = g.Key.LimitBytes / 1024d;
            var trial = Math.Ceiling(Math.Min(limit * 2, bounced.Max(s => s.OriginalBytes) / 1024d));
            var advice = trial > limit ? $"建议试验将 {limit:0.##} KiB 放宽到 {trial} KiB，复核缓存和轮数。" : "请检查字符上限。";
            yield return new("SpillBounce", g.Key.Tool, bounced.Length, g.Count(),
                $"截断后两轮内回读 {bounced.Count(s => s.ReadBack)} 次，重跑 {bounced.Count(s => s.Reran)} 次。{advice}");
        }
    }

    private static IEnumerable<Finding> HarnessTax(HarnessTurn[] turns, AuditOptions o)
    {
        var slow = turns.Where(t => Ratio(Local(t), Local(t) + t.ModelMs) > o.TaxThreshold).ToArray();
        if (slow.Length == 0) yield break;
        var stages = new Dictionary<string, double>
        {
            ["llm.prepare"] = slow.Sum(t => (double)(t.LlmPrepareMs ?? 0)),
            ["compaction"] = slow.Sum(t => (double)(t.CompactionMs ?? 0))
        };
        foreach (var t in slow)
        {
            foreach (var (name, ms) in t.ContextStagesMs)
                stages[name] = stages.GetValueOrDefault(name) + ms;
            stages["context.other"] = stages.GetValueOrDefault("context.other") +
                Math.Max(0, (t.ContextAssembleMs ?? 0) - t.ContextStagesMs.Values.Sum(ms => (double)ms));
        }
        var top = stages.Where(s => s.Value > 0).OrderByDescending(s => s.Value).Take(3)
            .Select(s => $"{s.Key} {s.Value} ms");
        yield return new("HarnessTax", "耗时", slow.Length, turns.Length,
            $"本地耗时占比超过 {o.TaxThreshold:P0}。这些回合累计耗时最高的阶段为 {string.Join("、", top)}。");
    }

    private static IEnumerable<Finding> DeadOrNoisyHook(HarnessTurn[] turns, AuditOptions o)
    {
        var last = turns[^1].CompletedAt.UtcDateTime.Date;
        var recent = turns.Where(t => (last - t.CompletedAt.UtcDateTime.Date).Days < o.QuietDays).ToArray();
        var hits = recent.SelectMany(t => t.GuardrailHits.Select(h => h.RuleId)
            .Concat(t.HookInterventions.Select(h => h.Hook + "/" + h.RuleId))).ToHashSet();
        foreach (var g in recent.SelectMany(t => t.EvaluatedRules.Distinct().Select(id => (id, t))).GroupBy(x => x.id))
            if (!hits.Contains(g.Key) && g.Select(x => x.t.CompletedAt.UtcDateTime.Date).Distinct().Count() == o.QuietDays)
                yield return new("DeadOrNoisyHook", g.Key, 0, g.Count(),
                    $"连续 {o.QuietDays} 个 UTC 日有评估但无命中，建议复核适用范围后再决定是否停用。");

        var followUps = from t in turns from h in t.HookInterventions
                        where h.RewroteOutput && h.ErrorFingerprint != null
                        let next = t.Tools.FirstOrDefault(u => u.Tool == h.Tool && u.Round > h.Round && u.Round <= h.Round + 2)
                        where next != null
                        select (id: h.Hook + "/" + h.RuleId, repeated: !next.Success && next.ErrorFingerprint == h.ErrorFingerprint);
        foreach (var g in followUps.GroupBy(x => x.id))
        {
            var repeats = g.Count(x => x.repeated);
            if (repeats >= o.MinimumFailures && repeats * 2 >= g.Count())
                yield return new("DeadOrNoisyHook", g.Key, repeats, g.Count(),
                    "提示后两轮内再次调用同一工具，仍出现相同错误。建议复核提示是否可执行。");
        }
    }

    private static IEnumerable<Finding> CacheThrash(HarnessTurn[] turns, AuditOptions o)
    {
        var drops = new Dictionary<string, int>();
        int pairs = 0;
        foreach (var session in turns.GroupBy(t => t.SessionKey))
        {
            double? previous = null;
            foreach (var round in session.SelectMany(t => t.Rounds))
            {
                if (previous is { } before && round.CacheHitRatio is { } after)
                {
                    pairs++;
                    if (before - after >= o.CacheDrop)
                    {
                        var cause = round.Changes.Length > 0 ? string.Join(" + ", round.Changes.Distinct().Order())
                            : round.PrefixChanged == true ? "prefix_changed" : "原因未知";
                        drops[cause] = drops.GetValueOrDefault(cause) + 1;
                    }
                }
                previous = round.CacheHitRatio;
            }
        }
        foreach (var (cause, count) in drops)
            yield return new("CacheThrash", cause, count, pairs,
                $"同会话相邻请求的缓存命中率下降至少 {o.CacheDrop * 100:0.#} 个百分点。仅列同轮变化，因果关系待验证。");
    }

    private static IEnumerable<Finding> ToolFriction(HarnessTurn[] turns, AuditOptions o)
    {
        foreach (var tool in turns.SelectMany(t => t.Tools).GroupBy(t => t.Tool))
        foreach (var g in tool.Where(t => !t.Success).GroupBy(t => t.ErrorFingerprint ?? "unknown"))
        {
            var rate = g.Count() / (double)tool.Count();
            if (g.Count() >= o.MinimumFailures && rate >= o.FailureThreshold)
                yield return new("ToolFriction", $"{tool.Key}/{g.Key}", g.Count(), tool.Count(),
                    $"该错误占工具调用的 {rate:P1}。请先核对工具说明、参数约定和运行环境。");
        }
    }
}
