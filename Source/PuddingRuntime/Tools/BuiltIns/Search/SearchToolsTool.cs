using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    description: "浏览、查看已加载或加载已授权工具。action=list 按分类浏览（含每组条目数），action=loaded 查本轮已加载/可见工具，均不加载。传 query 搜索并加载，下轮按完整函数定义调用。",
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
        var descriptorList = descriptors.ToList();
        var action = args.Action?.Trim().ToLowerInvariant() ?? "search";
        if (action == "list")
            return Task.FromResult(ListTools(descriptorList, args.Path?.Trim().Trim('/') ?? "", null, args.Offset ?? 0, args.NamesOnly == true));
        if (action == "loaded")
            return Task.FromResult(ListLoadedTools(descriptorList, context, args.Offset ?? 0));
        if (action != "search" || query.Length == 0)
            throw new InvalidOperationException("用 action=list 浏览目录，action=loaded 查看已加载工具，或用 query 指定工具名或用途。");
        if (query.EndsWith('*'))
            return Task.FromResult(ListTools(descriptorList, "", query[..^1], args.Offset ?? 0, args.NamesOnly == true));
        // Resolve names only against the filtered catalog. A description mentioning a
        // requested ID must not displace that tool or silently load a different one.
        var candidates = descriptorList.Where(d => !d.ToolId.Equals(
            ToolExposurePlanner.SearchToolId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var names = query.Split([' ', '\t', '\r', '\n', ',', '，', '、'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var limit = Math.Clamp(args.MaxResults ?? ToolExposurePlanner.MaxToolsPerSearch,
            1, ToolExposurePlanner.MaxToolsPerSearch);
        var matches = names.Join(candidates, name => name, d => d.ToolId, (_, d) => d,
            StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        if (matches.Count == 0)
        {
            var terms = QueryTermRegex.Matches(query).Select(m => m.Value)
                .Where(term => term.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            matches = candidates.Select(d => (Descriptor: d, Score: Score(d, query, terms)))
                .Where(candidate => candidate.Score > 0)
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Descriptor.SortOrder)
                .ThenBy(candidate => candidate.Descriptor.ToolId, StringComparer.OrdinalIgnoreCase)
                .Take(args.MaxResults is null ? 3 : limit)
                .Select(candidate => candidate.Descriptor)
                .ToList();
        }
        var loadedToolIds = matches.Select(descriptor => descriptor.ToolId).ToArray();
        SearchToolsTelemetry.RecordSearch(
            context.SessionId,
            action,
            query,
            loadedToolIds,
            services.GetService<ILogger<SearchToolsTool>>());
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
                ? "No matching tools were found. Try broader Chinese/English domain keywords, or use action=list to browse categories."
                : "Only loaded_tool_ids were selected. Use their full function definitions on the next round. " +
                  "For missing names, search by purpose before calling them.",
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

    private sealed class GroupAccumulator
    {
        private readonly HashSet<string> _toolIds = new(StringComparer.OrdinalIgnoreCase);
        private int _sampleSortOrder = int.MaxValue;
        private string? _sampleToolId;

        public int Count => _toolIds.Count;
        public string? SampleToolId => _sampleToolId;

        public void Add(ToolDescriptor tool)
        {
            if (!_toolIds.Add(tool.ToolId))
                return;

            if (_sampleToolId is null
                || tool.SortOrder < _sampleSortOrder
                || (tool.SortOrder == _sampleSortOrder
                    && string.Compare(tool.ToolId, _sampleToolId, StringComparison.OrdinalIgnoreCase) < 0))
            {
                _sampleSortOrder = tool.SortOrder;
                _sampleToolId = tool.ToolId;
            }
        }
    }

    private static JsonElement ListTools(IReadOnlyList<ToolDescriptor> descriptors, string path, string? prefix, int offset, bool namesOnly = false)
    {
        // 从可见叶子反推父级。禁止单独查询全局分类表，否则会暴露无权访问的分组。
        var children = new SortedDictionary<string, GroupAccumulator>(StringComparer.OrdinalIgnoreCase);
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
                    var groupPath = slash < 0 ? location : location[..slash];
                    if (!children.TryGetValue(groupPath, out var stats))
                    {
                        stats = new GroupAccumulator();
                        children[groupPath] = stats;
                    }
                    stats.Add(tool);
                    continue;
                }
            }
            if (namesOnly)
            {
                leaves[tool.ToolId] = "";
            }
            else
            {
                var label = tool.ShortDescription ?? tool.Name;
                leaves[tool.ToolId] = label.Length is > 0 and <= 32 && !label.Any(char.IsControl) && label != tool.ToolId
                    ? label : tool.Category.ToString();
            }
        }

        var total = children.Count + leaves.Count;
        if (offset < 0 || offset > total)
            throw new InvalidOperationException("目录位置无效，请从 offset=0 重新查看。");

        var groups = new List<string>();
        var groupDetails = new List<SearchToolsGroupDetail>();
        var catalog = new Dictionary<string, string>();
        var names = namesOnly ? new List<string>() : null;
        // 留出外层字段的空间，整项分页，避免工具结果被截成不完整的 JSON。
        var remaining = ToolResultContextPolicy.MaxInlineUtf8Bytes - 512;
        var entries = children.Select(pair => (
                Key: pair.Key,
                Label: (string?)null,
                Detail: (SearchToolsGroupDetail?)new SearchToolsGroupDetail
                {
                    Path = pair.Key,
                    Count = pair.Value.Count,
                    SampleToolId = pair.Value.SampleToolId,
                }))
            .Concat(leaves.Select(pair => (pair.Key, (string?)pair.Value, (SearchToolsGroupDetail?)null)));
        foreach (var (key, label, detail) in entries.Skip(offset))
        {
            var entryBytes = detail is not null
                ? Size(key) + 3 + JsonSerializer.SerializeToUtf8Bytes(detail, OutputJson).Length + 1
                : namesOnly
                    ? Size(key) + 3
                    : Size(key) + Size(label!) + 6;
            remaining -= entryBytes;
            if (remaining < 0) break;
            if (detail is not null)
            {
                groups.Add(key);
                groupDetails.Add(detail);
            }
            else if (namesOnly)
            {
                names!.Add(key);
            }
            else
            {
                catalog.Add(key, label!);
            }
        }

        var next = offset + groups.Count + (namesOnly ? names!.Count : catalog.Count);
        if (next == offset && next < total)
            throw new InvalidOperationException("单项目录超出显示限制，请按用途搜索。");
        return JsonSerializer.SerializeToElement(new SearchToolsListResult
        {
            LoadedToolIds = Array.Empty<string>(),
            Total = total,
            NextOffset = next < total ? next : null,
            Groups = groups.ToArray(),
            GroupDetails = groupDetails.ToArray(),
            Catalog = catalog,
            Names = namesOnly ? names!.ToArray() : null,
            Message = total == 0 ? "没有可见条目。用 action=list 查看根目录。" :
                namesOnly
                    ? "未加载（纯名称模式）。已知工具名直接传 query=工具名 加载并获取完整用法。"
                    : "未加载。传 action=list 和 path 查看子目录（可加 names_only=true 仅列工具名），传 action=loaded 查已加载工具，传 query=工具名 加载。"
        }, OutputJson);

        static int Size(string value) => JsonEncodedText.Encode(value, OutputJson.Encoder).EncodedUtf8Bytes.Length;
    }

    private JsonElement ListLoadedTools(
        IReadOnlyList<ToolDescriptor> descriptors,
        ToolExecutionContext context,
        int offset)
    {
        var descriptorById = new Dictionary<string, ToolDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in descriptors)
            descriptorById.TryAdd(descriptor.ToolId, descriptor);

        IReadOnlyList<string> sessionToolIds = Array.Empty<string>();
        var sessionManager = services.GetService<AgentSessionManager>();
        if (sessionManager is not null && !string.IsNullOrWhiteSpace(context.SessionId))
        {
            var visibleOrder = sessionManager.GetVisibleToolOrder(context.SessionId);
            if (visibleOrder.Count > 0)
            {
                sessionToolIds = visibleOrder;
            }
            else
            {
                var remembered = sessionManager.GetLoadedToolIds(context.SessionId);
                if (remembered.Count > 0)
                {
                    sessionToolIds = remembered
                        .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visibleDescriptors = new List<ToolDescriptor>();
        foreach (var rawId in sessionToolIds)
        {
            var id = rawId?.Trim();
            if (string.IsNullOrEmpty(id) || !seen.Add(id))
                continue;
            if (descriptorById.TryGetValue(id, out var descriptor))
                visibleDescriptors.Add(descriptor);
        }

        var total = visibleDescriptors.Count;
        if (offset < 0 || offset > total)
            throw new InvalidOperationException("已加载列表位置无效，请从 offset=0 重新查看。");

        var visibleToolIds = new List<string>();
        var matches = new List<SearchToolsMatch>();
        var remaining = ToolResultContextPolicy.MaxInlineUtf8Bytes - 512;
        foreach (var descriptor in visibleDescriptors.Skip(offset))
        {
            var (requiredParams, paramsHint) = ExtractRequiredParams(descriptor);
            var description = descriptor.ShortDescription
                ?? (descriptor.Description.Length > 256 ? descriptor.Description[..256] : descriptor.Description);
            var match = new SearchToolsMatch
            {
                ToolId = descriptor.ToolId,
                Name = descriptor.Name,
                Description = description,
                Category = descriptor.Category.ToString(),
                Source = descriptor.SourceKind,
                RequiredParams = requiredParams,
                ParamsHint = paramsHint,
            };
            var idBytes = JsonEncodedText.Encode(descriptor.ToolId, OutputJson.Encoder).EncodedUtf8Bytes.Length + 3;
            var matchBytes = JsonSerializer.SerializeToUtf8Bytes(match, OutputJson).Length + 1;
            remaining -= idBytes + matchBytes;
            if (remaining < 0)
                break;

            visibleToolIds.Add(descriptor.ToolId);
            matches.Add(match);
        }

        var next = offset + matches.Count;
        if (next == offset && next < total)
            throw new InvalidOperationException("单条已加载工具描述超出显示限制。");

        return JsonSerializer.SerializeToElement(new SearchToolsLoadedResult
        {
            Action = "loaded",
            Total = total,
            NextOffset = next < total ? next : null,
            VisibleToolIds = visibleToolIds.ToArray(),
            Matches = matches.ToArray(),
            Message = total == 0
                ? "当前会话未记录已加载或本轮可见工具。用 action=list 浏览目录，或传 query=工具名 加载。"
                : "只读查询，未触发新加载。以上为当前本轮已加载/可见工具，可直接调用。",
        }, OutputJson);
    }

    // 协作与任务领域的中英文高频别名映射，补充短描述和英文 ToolId 之间的语义鸿沟。
    // 含近期真实会话日志中出现过的零命中/错配查询（如 task_comment、terminal_run、智能体名册）。
    private static readonly Dictionary<string, string[]> QueryAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kanban"] = ["manage_tasks", "task_list", "task_get", "task_claim", "task_update"],
        ["看板"] = ["manage_tasks", "task_list", "task_get", "task_claim", "task_update"],
        ["派单"] = ["manage_tasks", "task_goal_start", "manage_agents"],
        ["认领"] = ["task_claim", "task_list", "task_get", "task_update"],
        // 真实日志高频猜测的 manage_tasks 子动作名
        ["task_comment"] = ["manage_tasks"],
        ["task_comments"] = ["manage_tasks"],
        ["task_submit_verification"] = ["manage_tasks"],
        ["task_detail"] = ["task_get", "manage_tasks"],
        ["task_assign"] = ["manage_tasks"],
        ["task_close"] = ["manage_tasks"],
        ["task_cancel"] = ["manage_tasks"],
        ["task_reopen"] = ["manage_tasks"],
        ["crew"] = ["manage_agents"],
        ["施工队"] = ["manage_agents"],
        ["队员"] = ["manage_agents"],
        ["智能体名册"] = ["list_agents", "agent_status"],
        ["agent_setting"] = ["agent_status", "sleep"],
        ["多智能体"] = ["manage_agents", "spawn_sub_agent", "list_agents", "send_message", "hub_peek_peer", "hub_steer_peer"],
        ["协作"] = ["list_agents", "hub_peek_peer", "hub_steer_peer", "send_message"],
        ["插话"] = ["hub_steer_peer", "spawn_sub_agent"],
        ["peek"] = ["hub_peek_peer", "query_sub_agents"],
        ["subagent"] = ["spawn_sub_agent", "query_sub_agents"],
        ["子代理"] = ["spawn_sub_agent", "query_sub_agents"],
        ["委派"] = ["spawn_sub_agent", "smart_plan", "smart_develop", "smart_explore", "smart_research", "smart_review", "smart_test", "smart_deploy"],
        ["todo"] = ["todo_read", "todo_write", "todo_check"],
        ["待办"] = ["todo_read", "todo_write", "todo_check"],
        ["拆解"] = ["todo_write", "todo_read", "todo_check", "smart_plan"],
        ["清单"] = ["todo_read", "todo_write", "todo_check"],
        ["inbox"] = ["receive_messages", "send_message"],
        ["收件箱"] = ["receive_messages", "send_message"],
        ["飞书"] = ["list_feishu_recipients", "send_message"],
        ["feishu"] = ["list_feishu_recipients", "send_message"],
        ["handoff"] = ["context_handoff", "manage_pipeline"],
        ["交接"] = ["context_handoff", "manage_pipeline"],
        ["pipeline"] = ["manage_pipeline"],
        ["流水线"] = ["manage_pipeline"],
        ["工作流"] = ["manage_pipeline", "event_subscribe"],
        ["workflow"] = ["manage_pipeline", "event_subscribe"],
        ["goal"] = ["goal_read", "goal_update", "goal_start", "goal_pause", "goal_resume", "goal_cancel", "task_goal_start"],
        ["目标"] = ["goal_read", "goal_update", "goal_start", "goal_pause", "goal_resume", "goal_cancel", "task_goal_start"],
        ["心跳"] = ["sleep", "agent_status"],
        ["休眠"] = ["sleep"],
        // 真实日志高频猜测的终端执行名
        ["terminal_run"] = ["terminal_start", "shell"],
        ["terminal_execute"] = ["terminal_start", "shell"],
        ["run_command"] = ["shell", "terminal_start"],
        ["pwsh"] = ["shell", "terminal_start"],
        ["powershell"] = ["shell", "terminal_start"],
    };

    // 高泛化动词/前缀词在 ToolId 子串匹配中容易造成噪声（例如 "list" 把 keyvault_list/list_dir 排到 list_agents 前面）。
    private static readonly HashSet<string> GenericQueryTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "list", "get", "set", "run", "read", "write", "execute", "command", "user", "stop", "cancel",
    };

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
        if (descriptor.CatalogPath?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            score += 180;
        if (descriptor.Category.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
            score += 150;
        if (QueryAliases.TryGetValue(query, out var directAliases)
            && directAliases.Contains(descriptor.ToolId, StringComparer.OrdinalIgnoreCase))
            score += 250;

        foreach (var term in terms)
        {
            var isGeneric = GenericQueryTerms.Contains(term);
            var idWeight = isGeneric ? 15 : 80;
            var nameWeight = isGeneric ? 10 : 60;
            var descWeight = isGeneric ? 5 : 30;
            if (descriptor.ToolId.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += idWeight;
            if (descriptor.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += nameWeight;
            if (descriptor.ShortDescription?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                score += isGeneric ? 10 : 50;
            if (descriptor.Description.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += descWeight;
            if (descriptor.CatalogPath?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                score += 35;
            if (descriptor.Category.ToString().Contains(term, StringComparison.OrdinalIgnoreCase))
                score += 20;
            if (QueryAliases.TryGetValue(term, out var termAliases)
                && termAliases.Contains(descriptor.ToolId, StringComparer.OrdinalIgnoreCase))
                score += 120;
        }

        return score;
    }
}

public sealed record SearchToolsArgs
{
    [ToolParam("list 只浏览目录，loaded 查本轮已加载/可见工具（均不加载），search 搜索并加载（默认）。")]
    public string? Action { get; init; }

    [ToolParam("list 时传 groups 中的完整路径，省略从根目录开始。")]
    public string? Path { get; init; }

    [ToolParam("* 列全部，前缀* 列一组，均不加载。用空格或逗号分隔工具名，按顺序加载最多 8 个。查用途时请单独传关键词。")]
    public string? Query { get; init; }

    [ToolParam("列目录或查已加载列表时用返回的 next_offset 续查，默认 0。")]
    public int? Offset { get; init; }

    [ToolParam("按用途词加载的工具数，1–8，默认 3。")]
    public int? MaxResults { get; init; }

    [ToolParam("list 或 query=* 时为 true 则仅返回工具名称数组（names），省略短描述以节省 tokens。")]
    public bool? NamesOnly { get; init; }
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

public sealed record SearchToolsGroupDetail
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("sample_tool_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SampleToolId { get; init; }
}

public sealed record SearchToolsListResult
{
    [JsonPropertyName("loaded_tool_ids")]
    public required string[] LoadedToolIds { get; init; }

    [JsonPropertyName("total")]
    public required int Total { get; init; }

    [JsonPropertyName("next_offset")]
    public int? NextOffset { get; init; }

    [JsonPropertyName("groups")]
    public required string[] Groups { get; init; }

    [JsonPropertyName("group_details")]
    public required SearchToolsGroupDetail[] GroupDetails { get; init; }

    [JsonPropertyName("catalog")]
    public required Dictionary<string, string> Catalog { get; init; }

    [JsonPropertyName("names")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Names { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }
}

public sealed record SearchToolsLoadedResult
{
    [JsonPropertyName("action")]
    public required string Action { get; init; }

    [JsonPropertyName("total")]
    public required int Total { get; init; }

    [JsonPropertyName("next_offset")]
    public int? NextOffset { get; init; }

    [JsonPropertyName("visible_tool_ids")]
    public required string[] VisibleToolIds { get; init; }

    [JsonPropertyName("matches")]
    public required SearchToolsMatch[] Matches { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }
}
