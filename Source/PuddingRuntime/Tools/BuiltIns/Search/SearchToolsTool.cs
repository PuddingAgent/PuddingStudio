using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Searches the permission-filtered runtime catalog. The returned ids are consumed by the Agent
/// loop and exposed as ordinary top-level function definitions on the following LLM round.
/// </summary>
[Tool(
    id: "search_tools",
    name: "search_tools",
    description: "浏览或加载已授权工具。action=list 从根目录开始，path 传返回的分类路径逐层查看，不加载。传 query 搜索并加载，下轮按完整函数定义调用。",
    category: ToolCategory.Query,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe,
    SortOrder = 0,
    CatalogPath = "工具与技能/发现", ShortDescription = "列出或加载工具")]
public sealed class SearchToolsTool(IServiceProvider services) : PuddingToolBase<SearchToolsArgs, JsonElement>
{
    // 保留中文短用途，避免 JSON 的 Unicode 转义吃掉目录预算。
    private static readonly JsonSerializerOptions OutputJson = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.CjkUnifiedIdeographs),
    };
    private static readonly Regex QueryTermRegex = new(
        @"[\p{L}\p{N}_-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    protected override Task<JsonElement> ExecuteCoreAsync(
        SearchToolsArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var query = args.Query?.Trim() ?? string.Empty;
        // Resolve lazily: SearchToolsTool itself is part of the registry, so constructor injection
        // of IPuddingToolRegistry would create a singleton dependency cycle.
        var registry = services.GetRequiredService<IPuddingToolRegistry>();
        var descriptors = registry.ListAvailable(context.CapabilityPolicy, context)
            .Where(d => context.DiscoverableToolIds is null || context.DiscoverableToolIds.Contains(d.ToolId));
        // run_code is a private turn binding. Include its description in this dispatch's
        // search and browse results without registering a globally executable tool.
        var program = PtcProgramTool.HybridDescriptor;
        if (context.DiscoverableToolIds?.Contains(program.ToolId) == true &&
            context.ExecutionIdentity?.Kind == PuddingCode.Runtime.RuntimeExecutionKind.ConversationTurn &&
            context.CapabilityPolicy is { } policy && PtcProgramTool.AllowedByRole(policy) &&
            registry.GetTool(program.ToolId, context) is null)
            descriptors = descriptors.Append(program);
        var action = args.Action?.Trim().ToLowerInvariant() ?? "search";
        if (action == "list")
            return Task.FromResult(ListTools(descriptors, args.Path?.Trim().Trim('/') ?? "", null, args.Offset ?? 0));
        if (action != "search" || query.Length == 0)
            throw new InvalidOperationException("用 action=list 浏览目录，或用 query 指定工具名或用途。");
        if (query.EndsWith('*'))
            return Task.FromResult(ListTools(descriptors, "", query[..^1], args.Offset ?? 0));
        // 2026-08-22 能耗治理：默认 8/上限 20 会把每次搜索的全部命中永久装载，
        // 长会话棘轮到 50+ 工具、每轮 3.4 万 schema tokens。收紧为默认 3/上限 8；
        // 精确 tool_id 查询仍按 1000 分优先命中，不受影响。
        var maxResults = Math.Clamp(args.MaxResults ?? 3, 1, 8);
        var terms = QueryTermRegex.Matches(query)
            .Select(match => match.Value)
            .Where(term => term.Length > 1)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var matches = descriptors
            .Where(descriptor => !descriptor.ToolId.Equals(
                ToolExposurePlanner.SearchToolId,
                StringComparison.OrdinalIgnoreCase))
            .Select(descriptor => new
            {
                Descriptor = descriptor,
                Score = Score(descriptor, query, terms),
            })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Descriptor.SortOrder)
            .ThenBy(candidate => candidate.Descriptor.ToolId, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(candidate => candidate.Descriptor)
            .ToList();

        // 目录给出精确名称后，只加载目标，避免把长描述中提及它的工具也带进来。
        if (matches.Count > 1 && matches[0].ToolId.Equals(query, StringComparison.OrdinalIgnoreCase))
            matches.RemoveRange(1, matches.Count - 1);
        var loadedToolIds = matches.Select(descriptor => descriptor.ToolId).ToArray();
        var result = new SearchToolsResult
        {
            Query = query,
            LoadedToolIds = loadedToolIds,
            Matches = matches.Select(descriptor =>
            {
                var (requiredParams, paramsHint) = ExtractRequiredParams(descriptor);
                return new SearchToolsMatch
                {
                    ToolId = descriptor.ToolId,
                    Name = descriptor.Name,
                    Description = descriptor.ShortDescription ?? descriptor.Description,
                    Category = descriptor.Category.ToString(),
                    Source = descriptor.SourceKind,
                    RequiredParams = requiredParams,
                    ParamsHint = paramsHint,
                };
            }).ToArray(),
            Message = loadedToolIds.Length == 0
                ? "No matching tools were found. Try broader English domain/action keywords."
                : "The matching tool definitions will be exposed on the next model round.",
        };

        return Task.FromResult(JsonSerializer.SerializeToElement(result, OutputJson));
    }

    internal const int MaxRequiredParamCount = 16;
    internal const int MaxRequiredParamsTotalChars = 256;

    internal static (string[] RequiredParams, string? ParamsHint) ExtractRequiredParams(ToolDescriptor descriptor)
    {
        var rawRequired = descriptor.Parameters?.Required;
        if (rawRequired is null || rawRequired.Count == 0)
            return ([], null);

        var selected = new List<string>(Math.Min(rawRequired.Count, MaxRequiredParamCount));
        var hintChars = 0;
        foreach (var raw in rawRequired)
        {
            if (selected.Count >= MaxRequiredParamCount)
                break;
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name))
                continue;
            var addition = selected.Count == 0 ? name.Length : name.Length + 2;
            if (hintChars + addition > MaxRequiredParamsTotalChars)
                break;
            selected.Add(name);
            hintChars += addition;
        }

        if (selected.Count == 0)
            return ([], null);

        var array = selected.ToArray();
        return (array, string.Join(", ", array));
    }

    private static JsonElement ListTools(IEnumerable<ToolDescriptor> descriptors, string path, string? prefix, int offset)
    {
        // 从可见叶子反推父级。禁止单独查询全局分类表，否则会暴露无权访问的分组。
        var children = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var leaves = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parent = path.Length == 0 ? "" : path + "/";
        foreach (var tool in descriptors)
        {
            if (prefix is not null)
            {
                if (!tool.ToolId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            }
            else
            {
                var location = MainAgentToolBriefs.PathOf(tool);
                if (!location.Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    if (!location.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) continue;
                    var slash = location.IndexOf('/', parent.Length);
                    children.Add(slash < 0 ? location : location[..slash]);
                    continue;
                }
            }
            var label = tool.ShortDescription ?? tool.Name;
            leaves[tool.ToolId] = label.Length is > 0 and <= 32 && !label.Any(char.IsControl) && label != tool.ToolId
                ? label : tool.Category.ToString();
        }

        var total = children.Count + leaves.Count;
        if (offset < 0 || offset > total)
            throw new InvalidOperationException("目录位置无效，请从 offset=0 重新查看。");

        var groups = new List<string>();
        var catalog = new Dictionary<string, string>();
        // 留出外层字段的空间，整项分页，避免工具结果被截成不完整的 JSON。
        var remaining = ToolResultContextPolicy.MaxInlineUtf8Bytes - 384;
        var entries = children.Select(group => (Key: group, Label: (string?)null))
            .Concat(leaves.Select(pair => (pair.Key, (string?)pair.Value)));
        foreach (var (key, label) in entries.Skip(offset))
        {
            remaining -= Size(key) + (label == null ? 3 : Size(label) + 6);
            if (remaining < 0) break;
            if (label == null) groups.Add(key);
            else catalog.Add(key, label);
        }

        var next = offset + groups.Count + catalog.Count;
        if (next == offset && next < total)
            throw new InvalidOperationException("单项目录超出显示限制，请按用途搜索。");
        return JsonSerializer.SerializeToElement(new
        {
            loaded_tool_ids = Array.Empty<string>(),
            total,
            next_offset = next < total ? (int?)next : null,
            groups,
            catalog,
            message = total == 0 ? "没有可见条目。用 action=list 查看根目录。" :
                "未加载。传 action=list 和 path 查看子目录，传 query=工具名 加载。"
        }, OutputJson);

        static int Size(string value) => JsonEncodedText.Encode(value, OutputJson.Encoder).EncodedUtf8Bytes.Length;
    }

    private static int Score(ToolDescriptor descriptor, string query, IReadOnlyList<string> terms)
    {
        var score = 0;
        if (descriptor.ToolId.Equals(query, StringComparison.OrdinalIgnoreCase))
            score += 1_000;
        if (descriptor.ToolId.Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 400;
        if (descriptor.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 300;
        if (descriptor.ShortDescription?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            score += 250;
        if (descriptor.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 200;
        if (descriptor.Category.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 150;

        foreach (var term in terms)
        {
            if (descriptor.ToolId.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += 80;
            if (descriptor.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += 60;
            if (descriptor.Description.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += 30;
            if (descriptor.Category.ToString().Contains(term, StringComparison.OrdinalIgnoreCase))
                score += 20;
        }

        return score;
    }
}

public sealed record SearchToolsArgs
{
    [ToolParam("list 只浏览，search 搜索并加载（默认）。")]
    public string? Action { get; init; }

    [ToolParam("list 时传 groups 中的完整路径，省略从根目录开始。")]
    public string? Path { get; init; }

    [ToolParam("* 列全部，前缀* 列一组，均不加载。原样工具名或简短用途词用于加载。")]
    public string? Query { get; init; }

    [ToolParam("仅列目录时用返回的 next_offset 续查，默认 0。")]
    public int? Offset { get; init; }

    [ToolParam("按用途词加载的工具数，1–8，默认 3。")]
    public int? MaxResults { get; init; }
}

public sealed record SearchToolsResult
{
    [JsonPropertyName("query")]
    public required string Query { get; init; }

    [JsonPropertyName("loaded_tool_ids")]
    public required string[] LoadedToolIds { get; init; }

    [JsonPropertyName("matches")]
    public required SearchToolsMatch[] Matches { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }
}

public sealed record SearchToolsMatch
{
    [JsonPropertyName("tool_id")]
    public required string ToolId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("category")]
    public required string Category { get; init; }

    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("required_params")]
    public required string[] RequiredParams { get; init; }

    [JsonPropertyName("params_hint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParamsHint { get; init; }
}
