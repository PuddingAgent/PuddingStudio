using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingMemoryEngine.Data;

namespace PuddingRuntime.Services;

/// <summary>
/// 潜意识召回管道 — 「两条腿走路」的 Track 1。
///
/// 入站短接 → 30 秒缓存 → 限时混合检索与覆盖过滤 → 本地分层或限时 Flash 裁决 → 截断注入。
/// </summary>
public sealed class SubconsciousRecallPipeline
{
    private readonly IMemoryRecallService _memoryRecall;
    private readonly PuddingMemoryEngine.Services.AutoDreamService? _dreams;
    private readonly IMemoryLlmClient _memoryLlmClient;
    private readonly ILLMConfigResolver? _llmConfigResolver;
    private readonly SessionSummaryStore? _summaryStore;
    private readonly ILogger<SubconsciousRecallPipeline> _logger;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 50 });

    private readonly PuddingDataPaths _paths;
    private readonly MemoryCache _summaryCache = new(new MemoryCacheOptions { SizeLimit = 8 * 1024 * 1024 });
    private readonly int _searchTimeoutMs;
    private readonly int _flashTimeoutMs;
    private readonly double _highThreshold;
    private readonly double _lowThreshold;
    private readonly string[] _receiptPrefixes;

    // P1-2 T5：压缩覆盖过滤器（可选构造注入）。null 时 covered 过滤 no-op（保持旧构造兼容，不抛异常）。
    private readonly CompactionCoverageFilter? _coverageFilter;

    // Session 级状态（通过 agentInstanceId 隔离）
    private readonly ConcurrentDictionary<string, SessionRecallState> _sessionStates = new();

    // 中文停用词表
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "的","了","是","在","我","有","和","就","不","人","都","一","一个",
        "上","也","很","到","说","要","去","你","会","着","没有","看","好",
        "自己","这","他","她","它","们","那","什么","怎么","哪里","哪",
        "还","被","把","让","对","从","与","或","及","但","而","所",
        "这个","那个","可以","已经","能","能够","会","应该","需要",
        "比较","因为","所以","如果","虽然","然而","不过","并且",
        "现在","今天","昨天","明天","之前","之后","时候","时候",
        "非常","特别","真的","确实","一直","只是","还是","就是",
        "进行","使用","通过","根据","关于","对于","为了",
        "the","is","a","an","in","on","at","to","of","for","and","or",
        "this","that","it","be","are","was","were","will","would",
        "could","should","can","may","have","has","had","do","does",
        "not","no","if","we","you","he","she","they","but","with",
    };

    public SubconsciousRecallPipeline(
        IMemoryRecallService memoryRecall,
        IMemoryLlmClient memoryLlmClient,
        ILogger<SubconsciousRecallPipeline> logger,
        SessionSummaryStore? summaryStore = null,
        ILLMConfigResolver? llmConfigResolver = null,
        IDbContextFactory<MemoryDbContext>? memoryDbFactory = null,
        PuddingMemoryEngine.Services.AutoDreamService? dreams = null,
        IConfiguration? configuration = null,
        PuddingDataPaths? dataPaths = null)
    {
        _memoryRecall = memoryRecall;
        _dreams = dreams;
        _memoryLlmClient = memoryLlmClient;
        _logger = logger;
        _summaryStore = summaryStore;
        _llmConfigResolver = llmConfigResolver;
        _paths = dataPaths ?? PuddingDataPaths.FromRoot(
            Environment.GetEnvironmentVariable("PUDDING_DATA_ROOT") ?? "data");

        var options = configuration?.GetSection($"{SubconsciousOptions.SectionName}:Recall");
        _searchTimeoutMs = int.TryParse(options?["SearchTimeoutMs"], out var search) && search > 0 ? search : 500;
        _flashTimeoutMs = int.TryParse(options?["FlashTimeoutMs"], out var flash) && flash > 0 ? flash : 2000;
        _lowThreshold = ReadThreshold(options?["LowThreshold"], 0.25);
        _highThreshold = ReadThreshold(options?["HighThreshold"], 0.78);
        if (_lowThreshold >= _highThreshold)
            (_lowThreshold, _highThreshold) = (0.25, 0.78);
        _receiptPrefixes = options?.GetSection("ReceiptPrefixes").Get<string[]>()?
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray()
            ?? ["【任务回执】", "【状态确认】", "[任务回执]", "[状态确认]", "任务回执：", "状态确认："];

        _coverageFilter = memoryDbFactory is null ? null : new CompactionCoverageFilter(memoryDbFactory);
    }

    private static double ReadThreshold(string? value, double fallback) =>
        double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var score)
            && score is >= 0 and <= 1 ? score : fallback;

    private static string ExtractBody(string text)
    {
        text = text.Trim();
        if (text.StartsWith("[pudding-message ", StringComparison.Ordinal))
        {
            var end = text.IndexOf('\n');
            if (end > 0 && text.AsSpan(0, end).TrimEnd().EndsWith("]"))
                return text[(end + 1)..].Trim();
        }

        if (text.StartsWith('{') && text.Contains("\"pudding-message\"", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.String
                    && schema.ValueEquals("pudding-message")
                    && root.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.Object
                    && context.TryGetProperty("text", out var body) && body.ValueKind == JsonValueKind.String)
                    return body.GetString()!.Trim();
            }
            catch (JsonException) { /* 非信封仍按原文处理。 */ }
        }
        return text;
    }

    /// <summary>
    /// 判断是否需要检索，若需要则返回精炼的上下文增强内容。
    /// null = 不需要注入（透明跳过）。
    /// </summary>
    public async Task<string?> RunAsync(
        string userMessage,
        string workspaceId,
        string agentInstanceId,
        bool isFirstMessage,
        CancellationToken ct,
        string? inboundSourceKind = null,
        string? inboundSourceId = null)
    {
        // 在首轮重置、缓存与话题检测之前短接，心跳不占用真实对话轮次。
        if (string.Equals(inboundSourceKind, "system", StringComparison.OrdinalIgnoreCase)
            && string.Equals(inboundSourceId, "heartbeat", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(userMessage) || string.IsNullOrWhiteSpace(workspaceId))
            return null;

        userMessage = ExtractBody(userMessage);
        if (userMessage.StartsWith("── 系统心跳 ──", StringComparison.Ordinal)
            || _receiptPrefixes.Any(prefix => userMessage.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return null;
        var explicitRecall = HasExplicitRecallCue(userMessage);
        if (userMessage.Length <= 12 && !explicitRecall)
            return null;

        var state = _sessionStates.GetOrAdd($"{workspaceId.Length}:{workspaceId}:{agentInstanceId}", _ => new SessionRecallState());

        // 冷启动首条消息：HISTORICAL-CONTEXT 已覆盖，跳过 AUGMENT
        if (isFirstMessage)
        {
            state.Reset();
            return null;
        }

        // 缓存命中检查：相同规范化输入 → 相同输出
        var cacheKey = (nameof(SubconsciousRecallPipeline), workspaceId, agentInstanceId, userMessage, _dreams?.Revision);
        if (_cache.TryGetValue<string>(cacheKey, out var cached) && cached is not null)
            return cached;

        // 话题转换检测：关键词重叠度 < 30% → 强制触发
        var keywords = ExtractKeywords(userMessage);
        var topicChanged = state.LastKeywords.Count > 0
            && CalculateOverlap(state.LastKeywords, keywords) < 0.3;
        var forceRecall = topicChanged || state.ConsecutiveNoRecall >= 5;
        state.LastKeywords = keywords;

        string? Skip()
        {
            state.ConsecutiveNoRecall++;
            return null;
        }

        try
        {
            if (keywords.Count < 2 && !forceRecall && !explicitRecall)
                return Skip();
            // “上次”“继续”等短指令可能被分词器丢弃，不能发空查询。
            var query = keywords.Count == 0 ? userMessage : string.Join(" ", keywords);
            var (hits, timedOut) = await HybridSearchAsync(query, workspaceId, agentInstanceId, ct);
            if (hits.Count == 0)
                return Skip();

            var score = hits[0].Score;
            FlashRecallResult? decision;
            if (timedOut)
            {
                // 只信任已完成覆盖过滤的高分结果，不再开启第二阶段。
                if (score < _highThreshold) return Skip();
                decision = Top(2);
            }
            else if (explicitRecall || score >= _highThreshold)
            {
                decision = Top(3);
            }
            else if (score < _lowThreshold && !forceRecall)
            {
                return Skip();
            }
            else
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(_flashTimeoutMs);
                var token = budget.Token;
                try
                {
                    decision = await Task.Run(() => FlashJudgeAndRankAsync(
                        userMessage, workspaceId, agentInstanceId, hits, forceRecall, token), token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && ex is OperationCanceledException or TimeoutException)
                {
                    LogTimeout("flash", _flashTimeoutMs);
                    timedOut = true;
                    // 高阈值已直通。Flash 超时只保留灰区上半段，低分强制召回也不盲注。
                    if (score < (_lowThreshold + _highThreshold) / 2) return Skip();
                    decision = Top(2);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (decision is not { NeedRecall: true })
                return Skip();

            var content = BuildAugmentContent(decision, hits, forceRecall ? 1000 : 2000);
            if (string.IsNullOrWhiteSpace(content))
                return Skip();

            state.ConsecutiveNoRecall = 0;
            if (!timedOut)
                _cache.Set(cacheKey, content, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30),
                    Size = 1,
                });
            return content;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SubconsciousRecall] Pipeline failed, skip augment");
            state.ConsecutiveNoRecall++;
            return null;
        }
    }

    private static FlashRecallResult Top(int count) =>
        new() { NeedRecall = true, RelevantIds = Enumerable.Range(1, count).ToList() };

    private void LogTimeout(string stage, int budgetMs) =>
        _logger.LogWarning("subconscious_recall.timeout stage={Stage} budget_ms={BudgetMs}", stage, budgetMs);

    // ═══════════════════════════════════════════════════════════════
    // Step 1: 纯算法关键词提取（无 LLM 开销）
    // ═══════════════════════════════════════════════════════════════

    private static List<string> ExtractKeywords(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new List<string>();

        // 启发式中英文分词：按常见分隔符切分
        var segments = new List<string>();
        var current = new System.Text.StringBuilder();

        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || ",.!?;:，。！？；：、()（）[]【】\"'\"".Contains(c))
            {
                if (current.Length >= 2) segments.Add(current.ToString());
                current.Clear();
            }
            else if (IsCjk(c))
            {
                // 中文字符：每 2~4 个字组成一个词元候选
                if (current.Length >= 4)
                {
                    segments.Add(current.ToString());
                    current.Clear();
                }
                current.Append(c);
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length >= 2) segments.Add(current.ToString());

        // 去停用词、去重、按优先级排列
        var results = segments
            .Select(s => s.Trim())
            .Where(s => s.Length >= 2 && !StopWords.Contains(s) && !StopWords.Contains(s.ToLowerInvariant()))
            .GroupBy(s => s.ToLowerInvariant())
            .Select(g => (Term: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .Take(5)
            .Select(x => x.Term)
            .ToList();

        return results.Count >= 2 ? results : results.Where(s => s.Length >= 3).Take(3).ToList();
    }

    private static bool IsCjk(char c)
        => (c >= 0x4E00 && c <= 0x9FFF)
        || (c >= 0x3400 && c <= 0x4DBF)
        || (c >= 0xF900 && c <= 0xFAFF);

    // ═══════════════════════════════════════════════════════════════
    // Step 2: 混合搜索
    // ═══════════════════════════════════════════════════════════════

    private async Task<(List<SearchHit> Hits, bool TimedOut)> HybridSearchAsync(
        string query, string workspaceId, string agentInstanceId, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_searchTimeoutMs);
        var token = budget.Token;

        // SQLite 和目录枚举可能同步阻塞，WaitAsync 也要覆盖到第一次 await 之前。
        // 两路独立完成，超时后只合并已完成的快照，不读取仍在写入的集合。
        var memory = Task.Run(() => SearchMemoryAsync(query, workspaceId, agentInstanceId, token), token);
        var summaries = _summaryStore is null
            ? Task.FromResult(new List<SearchHit>())
            : Task.Run(() => SearchDailySummariesAsync(agentInstanceId, query, token), token);
        var timedOut = false;
        try
        {
            await Task.WhenAll(memory, summaries).WaitAsync(token);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is OperationCanceledException or TimeoutException)
        {
            timedOut = true;
            LogTimeout("search", _searchTimeoutMs);
        }

        ct.ThrowIfCancellationRequested();
        IEnumerable<SearchHit> hits = memory.IsCompletedSuccessfully ? memory.Result : [];
        if (summaries.IsCompletedSuccessfully)
            hits = hits.Concat(summaries.Result);

        return (hits.OrderByDescending(h => h.Score)
            .DistinctBy(h => ComputeFingerprint(h.Content)).Take(15).ToList(), timedOut);
    }

    private async Task<List<SearchHit>> SearchMemoryAsync(
        string query, string workspaceId, string agentInstanceId, CancellationToken ct)
    {
        try
        {
            var result = await _memoryRecall.RecallAsync(query, workspaceId: workspaceId,
                agentInstanceId: agentInstanceId, topK: 15, ct: ct);
            ct.ThrowIfCancellationRequested();

            // MemoryRecallService 的 RRF k=60。章节同时在 FTS5、向量排第一时
            // 达到 (1 + 0.7) / 61。用固定上界，不能按本轮最大值把弱命中也抬到 1。
            var stats = result.HitStats;
            var hasRrf = stats.LibraryHits + stats.FactsHits + stats.PreferencesHits
                + stats.VectorHits + stats.ChunkVectorHits > 0;
            const double maxRrf = 1.7 / 61;
            var scale = hasRrf && result.Items.All(item => item.RelevanceScore <= maxRrf + 1e-12)
                ? 1 / maxRrf : 1.0;
            var hits = result.Items.Take(15).Select(item => new SearchHit
            {
                Source = "memory",
                Content = item.Snippet,
                Score = Math.Clamp(item.RelevanceScore * scale, 0, 1),
                SourceMessageId = item.SourceMessageId,
                CanonicalContentHash = item.CanonicalContentHash,
            }).ToList();
            return await FilterCoveredAndDedupeAsync(hits, agentInstanceId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is not (OperationCanceledException or TimeoutException))
        {
            _logger.LogDebug(ex, "[SubconsciousRecall] Memory recall failed, continue");
            return [];
        }
    }

    private async Task<List<SearchHit>> SearchDailySummariesAsync(
        string agentInstanceId, string query, CancellationToken ct)
    {
        var results = new List<SearchHit>();
        try
        {
            var root = _paths.AgentInstanceSessionSummaryRoot(agentInstanceId);
            if (!Directory.Exists(root)) return results;
            var keywords = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            foreach (var day in Directory.GetDirectories(root).OrderDescending().Take(7))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var content in await ReadDayAsync(day, ct))
                {
                    var matches = keywords.Count(k => content.Contains(k, StringComparison.OrdinalIgnoreCase));
                    if (matches > 0)
                        results.Add(new SearchHit
                        {
                            Source = "daily-summary",
                            Content = TruncateText(content, 400),
                            Score = 0.9 * matches / keywords.Length,
                        });
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "[SubconsciousRecall] Summary search failed, skip");
        }
        return results.OrderByDescending(r => r.Score).Take(10).ToList();
    }

    // 按日期目录缓存原文，查询词变化时重新打分。目录时间戳未反映原地改写时由 TTL 兜底。
    private async Task<List<string>> ReadDayAsync(string day, CancellationToken ct)
    {
        var key = (day, Directory.GetLastWriteTimeUtc(day));
        if (_summaryCache.TryGetValue<List<string>>(key, out var cached) && cached is not null)
            return cached;

        var contents = new List<string>(5);
        var complete = true;
        foreach (var file in Directory.GetFiles(day, "*.summary.md").OrderDescending().Take(5))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                contents.Add(await File.ReadAllTextAsync(file, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                complete = false;
            }
        }
        ct.ThrowIfCancellationRequested();
        if (complete)
            _summaryCache.Set(key, contents, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60),
                Size = 1 + contents.Sum(text => (long)text.Length * sizeof(char)),
            });
        return contents;
    }

    // ═══════════════════════════════════════════════════════════════
    // Step 3: Flash 单次调用（Judge + Rank 合一）
    // ═══════════════════════════════════════════════════════════════

    private async Task<FlashRecallResult?> FlashJudgeAndRankAsync(
        string userMessage,
        string workspaceId,
        string agentInstanceId,
        List<SearchHit> hits,
        bool forceRecall,
        CancellationToken ct)
    {
        if (hits.Count == 0) return null;

        var itemsText = string.Join("\n",
            hits.Select((h, i) =>
                $"[{i + 1}] ({h.Source}) {TruncateText(h.Content, 200)}"));

        const string rules = """
            你是记忆检索助手。判断是否需要从历史记录检索信息，并挑出最相关的条目。

            ## 判断规则
            需要检索（need_recall=true）：
            - 提到"之前、上次、继续、回顾、讨论过、上次说、记得"
            - 问题需要历史背景才能回答
            - 无法判断时 → 默认需要

            不需要检索（need_recall=false）：
            - 简单应答（你好、谢谢、好的、明白了）
            - 全新话题，与历史完全无关

            ## 输出格式（严格 JSON，不要其他内容）
            relevant_ids 最多 5 个编号，不需要检索时返回空数组。
            {"need_recall":true,"relevant_ids":[1,2],"reason":"一句话理由"}
            """;
        var directive = forceRecall ? "\n本轮强制需要检索，need_recall 必须为 true。" : "";
        var prompt = $"{rules}{directive}\n\n## 用户当前问题\n\"{userMessage}\"\n\n## 搜索结果\n{itemsText}";

        try
        {
            string response;
            if (_llmConfigResolver is null)
            {
                response = await _memoryLlmClient.ChatAsync(
                    "你是记忆检索助手。严格按JSON格式输出判断结果。",
                    prompt,
                    tools: null,
                    ct: ct);
            }
            else
            {
                var route = await _llmConfigResolver.ResolveRoleAsync(
                    workspaceId,
                    agentInstanceId,
                    AgentLlmRoleIds.Subconscious,
                    ct);
                var memoryConfig = new PuddingCode.Platform.MemoryLlmConfig(
                    route.Config.Endpoint,
#pragma warning disable CS0618
                    route.Config.ApiKey,
#pragma warning restore CS0618
                    route.ModelId)
                {
                    ProviderId = route.ProviderId,
                    ProfileId = route.ProfileId,
                    WorkspaceId = workspaceId,
                    SessionId = $"subconscious-recall:{agentInstanceId}",
                    AgentInstanceId = agentInstanceId,
                    Stage = "subconscious-recall",
                };
                response = await _memoryLlmClient.ChatWithConfigAsync(
                    "你是记忆检索助手。严格按JSON格式输出判断结果。",
                    prompt,
                    memoryConfig,
                    tools: null,
                    ct: ct);
            }

            if (string.IsNullOrWhiteSpace(response))
                return forceRecall ? Top(5) : null;

            // 尝试提取 JSON
            var jsonStart = response.IndexOf('{');
            var jsonEnd = response.LastIndexOf('}');
            if (jsonStart >= 0 && jsonEnd > jsonStart)
            {
                var json = response[jsonStart..(jsonEnd + 1)];
                var result = ParseFlashRecallResult(json);
                if (result?.RelevantIds?.Count > 0)
                {
                    var filteredIds = result.RelevantIds
                        .Where(id => id >= 1 && id <= hits.Count)
                        .Distinct()
                        .Take(5)
                        .ToList();
                    return result with { RelevantIds = filteredIds };
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is not (OperationCanceledException or TimeoutException))
        {
            _logger.LogDebug(ex, "[SubconsciousRecall] Flash judgment failed");
        }

        return forceRecall ? Top(3) : null;
    }

    private static bool HasExplicitRecallCue(string text)
        => text.Contains("之前", StringComparison.OrdinalIgnoreCase)
           || text.Contains("上次", StringComparison.OrdinalIgnoreCase)
           || text.Contains("继续", StringComparison.OrdinalIgnoreCase)
           || text.Contains("回顾", StringComparison.OrdinalIgnoreCase)
           || text.Contains("讨论", StringComparison.OrdinalIgnoreCase)
           || text.Contains("记得", StringComparison.OrdinalIgnoreCase)
           || text.Contains("remember", StringComparison.OrdinalIgnoreCase)
           || text.Contains("previous", StringComparison.OrdinalIgnoreCase)
           || text.Contains("continue", StringComparison.OrdinalIgnoreCase);

    private static FlashRecallResult? ParseFlashRecallResult(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var needRecall = TryGetBoolean(root, "need_recall")
                         ?? TryGetBoolean(root, "needRecall")
                         ?? TryGetBoolean(root, "NeedRecall")
                         ?? false;
        var ids = TryGetIntArray(root, "relevant_ids")
                  ?? TryGetIntArray(root, "relevantIds")
                  ?? TryGetIntArray(root, "RelevantIds")
                  ?? [];
        var reason = TryGetString(root, "reason") ?? TryGetString(root, "Reason") ?? string.Empty;
        return new FlashRecallResult
        {
            NeedRecall = needRecall,
            RelevantIds = ids,
            Reason = reason,
        };
    }

    private static bool? TryGetBoolean(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static List<int>? TryGetIntArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return null;

        var result = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var id))
                result.Add(id);
        }

        return result;
    }

    private static string? TryGetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // ═══════════════════════════════════════════════════════════════
    // Step 4: 截断 + 格式化
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// P1-2 T5：在注入内容组装（<see cref="BuildAugmentContent"/>）之前过滤召回片段。
    /// 1) covered 过滤：CanonicalContentHash 命中当前 session 最新压缩覆盖集合（CoveredHashes）的片段直接丢弃
    ///    （压缩摘要已覆盖原文，避免「摘要 + 原文 + 召回片段」同源重复，方案 §9 去重规则）；
    /// 2) 同轮 hash 去重：同一 source hash 的多个 chunk 同轮只保留 1 条（Score 高者优先）；
    /// 3) CompactionCoverageFilter 不可用（无 factory / 无 manifest / 加载失败）时仅做 hash 去重，
    ///    covered 过滤自动降级 no-op，不抛异常、不阻断召回（方案风险表 #2 的三层保证：T3 查询侧为主，此处为管道内兜底）。
    /// 过滤发生在结构化 SearchHit 层，不修改注入文本格式（方案风险 #5：文本级 hash 校验留 T6/后续）。
    /// </summary>
    private async Task<List<SearchHit>> FilterCoveredAndDedupeAsync(
        List<SearchHit> hits,
        string sessionKey,
        CancellationToken ct)
    {
        if (hits.Count == 0) return hits;

        var coverage = CompactionCoverage.Empty;
        if (_coverageFilter is not null)
        {
            try
            {
                coverage = await _coverageFilter.LoadAsync(sessionKey, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // 覆盖加载失败不阻断召回：降级为仅 hash 去重（防御性过滤保持 no-op 语义）。
                _logger.LogDebug(ex, "[SubconsciousRecall] Coverage load failed, skip covered filtering");
            }
        }

        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filtered = new List<SearchHit>(hits.Count);
        foreach (var hit in hits.OrderByDescending(h => h.Score))
        {
            if (hit.CanonicalContentHash is { Length: > 0 } hash)
            {
                if (coverage.CoveredHashes.Contains(hash))
                    continue; // covered：压缩摘要已覆盖，不再注入原文片段
                if (!seenHashes.Add(hash))
                    continue; // 同轮 hash 去重：同一 source 只注入 1 条
            }

            filtered.Add(hit);
        }

        return filtered;
    }

    private static string BuildAugmentContent(
        FlashRecallResult flashResult,
        List<SearchHit> hits,
        int maxTokens)
    {
        var selectedIndices = flashResult.RelevantIds ?? new List<int>();
        if (selectedIndices.Count == 0) return string.Empty;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("--- LAYER: L6-CONTEXT-AUGMENT ---");
        sb.AppendLine("[SYSTEM] 以下是从记忆库中检索到的相关历史信息：");

        var totalEstTokens = 50; // header
        const int maxPerItem = 350;
        var added = 0;

        foreach (var idx in selectedIndices)
        {
            if (idx < 1 || idx > hits.Count) continue;
            if (totalEstTokens >= maxTokens) break;

            var hit = hits[idx - 1];
            var content = TruncateText(hit.Content, maxPerItem);
            var estTokens = content.Length / 4 + 1;

            if (totalEstTokens + estTokens > maxTokens && added > 0) break;

            sb.AppendLine($"- [{hit.Source}] {content}");
            totalEstTokens += estTokens;
            added++;
        }

        if (added == 0) return string.Empty;

        sb.AppendLine("[SYSTEM] 上下文增强结束 —— 请结合以上信息和用户当前问题回复。");
        return sb.ToString();
    }

    // ═══════════════════════════════════════════════════════════════
    // 辅助方法
    // ═══════════════════════════════════════════════════════════════

    private static double CalculateOverlap(List<string> a, List<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var intersection = a.Intersect(b, StringComparer.OrdinalIgnoreCase).Count();
        return (double)intersection / Math.Max(a.Count, b.Count);
    }

    private static string ComputeFingerprint(string text)
        => (text.Length > 60 ? text[..60] : text).GetHashCode().ToString();

    private static string TruncateText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        return text[..maxChars] + "...";
    }

    // ═══════════════════════════════════════════════════════════════
    // 数据模型
    // ═══════════════════════════════════════════════════════════════

    private sealed class SessionRecallState
    {
        public int ConsecutiveNoRecall;
        public List<string> LastKeywords = new();

        public void Reset()
        {
            ConsecutiveNoRecall = 0;
            LastKeywords.Clear();
        }
    }

    private sealed class SearchHit
    {
        public string Source { get; init; } = "";
        public string Content { get; init; } = "";
        public double Score { get; init; }

        /// <summary>源消息 ID（P1-2 T5 同源去重锚点；非会话消息路为 null）。</summary>
        public string? SourceMessageId { get; init; }

        /// <summary>内容规范化 SHA-256（小写 hex）；covered 过滤 / 同轮去重的确定性依据。</summary>
        public string? CanonicalContentHash { get; init; }
    }

    private sealed record FlashRecallResult
    {
        [JsonPropertyName("need_recall")]
        public bool NeedRecall { get; init; }

        [JsonPropertyName("relevant_ids")]
        public List<int> RelevantIds { get; init; } = new();

        [JsonPropertyName("reason")]
        public string Reason { get; init; } = "";
    }
}
