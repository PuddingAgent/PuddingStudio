using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Tools;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services.Tools;

/// <summary>
/// Search GitHub repositories, code, issues, and commits through the GitHub REST API.
/// Used to verify official documentation, dependency compatibility, and community discussions
/// before making code decisions — avoiding the "judge by memory" trap.
/// </summary>
[Tool(
    id: "github_search",
    name: "GitHub Search",
    description: "通过 GitHub REST API 搜索 GitHub 仓库、代码、issue 与提交（commit）。返回标题、URL 与描述。【何时用】技术选型/依赖调研时验证库是否存在、活跃度、issue 与兼容性讨论；查找示例代码、已知问题或版本信息时使用——避免凭记忆判断。【怎么用】传 query，支持 qualifier（如 language:cs、org:dotnet、repo:owner/name）；type 选 repositories/code/issues/commits/topics（默认 repositories），max_results 控制数量（1-100）。【坑】未配置 github.token 时匿名调用受速率限制；code 类型搜索需要 token 且仅覆盖默认分支；返回为标题/URL/描述，详情需用 http_fetch 打开链接。",
    category: ToolCategory.Network,
    permission: ToolPermissionLevel.Low,
    safety: ToolSafetyFlags.ReadOnly | ToolSafetyFlags.ConcurrencySafe | ToolSafetyFlags.RequiresNetwork,
    SortOrder = 56,
    CatalogPath = "网络/网页搜索", ShortDescription = "搜索GitHub")]
public sealed class GitHubSearchTool : PuddingToolBase<GitHubSearchArgs>
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly HashSet<string> s_validSearchTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "repositories", "code", "issues", "commits", "topics"
    };

    private readonly IWebClient _webClient;
    private readonly PuddingDataPaths _paths;
    private readonly ILogger<GitHubSearchTool> _logger;

    public GitHubSearchTool(
        IWebClient webClient,
        ILogger<GitHubSearchTool> logger)
        : this(webClient, ResolveDefaultDataPaths(), logger)
    {
    }

    public GitHubSearchTool(
        IWebClient webClient,
        PuddingDataPaths paths,
        ILogger<GitHubSearchTool> logger)
    {
        _webClient = webClient;
        _paths = paths;
        _logger = logger;
    }

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        GitHubSearchArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var query = args.Query?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query))
            return ToolExecutionResult.Fail("Query is required.");

        var searchType = NormalizeSearchType(args.Type);
        var maxResults = Math.Clamp(args.MaxResults ?? 10, 1, 100);

        var config = LoadConfig();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Accept"] = "application/vnd.github.v3+json",
            ["User-Agent"] = PuddingUserAgent.Value,
        };

        if (!string.IsNullOrWhiteSpace(config.Token))
            headers["Authorization"] = $"Bearer {config.Token.Trim()}";

        var encodedQuery = Uri.EscapeDataString(query);
        var endpoint = $"{config.BaseUrl}/search/{searchType}?q={encodedQuery}&per_page={maxResults}";

        _logger.LogInformation(
            "[GitHubSearchTool] agent={Agent} type={Type} query={Query}",
            context.AgentInstanceId, searchType, query);

        try
        {
            var response = await _webClient.SendAsync(new WebClientRequest
            {
                Url = endpoint,
                Method = "GET",
                Headers = headers,
                TimeoutSeconds = config.TimeoutSeconds,
            }, ct);

            return ParseResponse(response, query, searchType);
        }
        catch (TaskCanceledException)
        {
            return ToolExecutionResult.Fail("GitHub search request timed out.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GitHubSearchTool] request failed agent={Agent}", context.AgentInstanceId);

            return ToolExecutionResult.Fail(DescribeRequestFailure(ex));
        }
    }

    /// <summary>
    /// 把网络层异常翻译成「能不能重试 + 改做什么」。
    /// </summary>
    /// <remarks>
    /// 只回 <c>Exception.Message</c> 不够：调用方看到裸的「SSL connection could not be
    /// established」只能选择盲目重试。复用 <c>http_fetch</c> 已在用的分类器，让两个工具的
    /// 同一类失败给出同一种可操作结论。
    /// </remarks>
    internal static string DescribeRequestFailure(Exception exception)
    {
        var failure = HttpFetchFailureClassifier.ClassifyException(exception);

        // TLS/DNS 阻断是这类环境里的常见形态：GitHub API 不可达，但仓库文件仍能取
        // （实测 raw.githubusercontent.com 正常）。分类器的提示默认指向「取内容」，
        // 这里为检索场景补一句替代搜索源。
        var hint = failure.Kind is HttpFetchFailureKind.TlsHandshake or HttpFetchFailureKind.DnsFailure
            ? failure.Hint + " For search specifically, use anysearch_search or doubao_search."
            : failure.Hint;

        return $"GitHub search request failed: {failure.Summary} | {hint}";
    }

    private GitHubSearchConfig LoadConfig()
    {
        var path = _paths.SystemConfigFile("search.providers.json");
        if (!File.Exists(path))
            return GitHubSearchConfig.Default;

        try
        {
            var json = File.ReadAllText(path);
            var root = JsonSerializer.Deserialize<SearchProvidersConfig>(json, s_jsonOptions);
            return root?.GitHub ?? GitHubSearchConfig.Default;
        }
        catch
        {
            return GitHubSearchConfig.Default;
        }
    }

    private static ToolExecutionResult ParseResponse(
        WebClientResponse response, string query, string searchType)
    {
        if (response.StatusCode is 403)
            return ToolExecutionResult.Fail(
                "GitHub API rate limit exceeded. " +
                "Configure a GitHub token in search.providers.json to increase the limit (unauthenticated: 10 req/min, authenticated: 30 req/min).");
        if (response.StatusCode is 422)
            return ToolExecutionResult.Fail(
                $"GitHub validation failed — check query syntax. Only the first 5 qualifiers (language:, org:, repo:) are supported per query.");

        GitHubSearchApiResponse? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize<GitHubSearchApiResponse>(response.Body, s_jsonOptions);
        }
        catch
        {
            // Non-JSON error response
        }

        if (response.StatusCode is < 200 or > 299)
        {
            var message = payload?.Message ?? Truncate(response.Body, 512);
            return ToolExecutionResult.Fail($"HTTP {response.StatusCode}: {message}");
        }

        if (payload is null)
            return ToolExecutionResult.Fail("GitHub returned invalid JSON.");

        if (payload.TotalCount == 0)
            return ToolExecutionResult.Ok($"GitHub {searchType} search for: \"{query}\"\n\n(no results)");

        var items = payload.Items ?? [];
        var sb = new StringBuilder();
        sb.AppendLine($"GitHub {searchType} search for: \"{query}\"");
        sb.AppendLine($"total_count={payload.TotalCount} incomplete_results={payload.IncompleteResults}");
        sb.AppendLine();

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            sb.AppendLine(BuildItemLine(i + 1, item, searchType));
        }

        return ToolExecutionResult.Ok(sb.ToString().TrimEnd());
    }

    private static string BuildItemLine(int index, GitHubSearchItem item, string searchType)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{index}. {item.FullName ?? item.Name ?? "(untitled)"}");

        if (!string.IsNullOrWhiteSpace(item.HtmlUrl))
            sb.AppendLine($"   URL: {item.HtmlUrl}");

        if (!string.IsNullOrWhiteSpace(item.Description))
            sb.AppendLine($"   Description: {item.Description}");

        switch (searchType)
        {
            case "repositories":
                if (item.StargazersCount.HasValue)
                    sb.Append($"   Stars: {item.StargazersCount.Value}");
                if (!string.IsNullOrWhiteSpace(item.Language))
                    sb.Append($" | Language: {item.Language}");
                if (item.UpdatedAt.HasValue)
                    sb.Append($" | Updated: {item.UpdatedAt.Value:yyyy-MM-dd}");
                break;
            case "issues":
                if (!string.IsNullOrWhiteSpace(item.State))
                    sb.Append($"   State: {item.State}");
                if (item.UpdatedAt.HasValue)
                    sb.Append($" | Updated: {item.UpdatedAt.Value:yyyy-MM-dd}");
                break;
            case "code":
                if (!string.IsNullOrWhiteSpace(item.Repository?.FullName))
                    sb.Append($"   Repository: {item.Repository.FullName}");
                if (!string.IsNullOrWhiteSpace(item.Path))
                    sb.Append($" | Path: {item.Path}");
                break;
        }

        sb.AppendLine();
        return sb.ToString().TrimEnd();
    }

    private static string NormalizeSearchType(string? type)
    {
        var value = type?.Trim();
        if (string.IsNullOrWhiteSpace(value))
            return "repositories";

        return s_validSearchTypes.Contains(value) ? value.ToLowerInvariant() : "repositories";
    }

    private static PuddingDataPaths ResolveDefaultDataPaths()
    {
        var root = Environment.GetEnvironmentVariable("PUDDING_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(AppContext.BaseDirectory, "data");

        return PuddingDataPaths.FromRoot(root);
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
            return value ?? string.Empty;

        return value[..maxChars] + $"... (truncated at {maxChars} chars)";
    }
}

public sealed record GitHubSearchArgs
{
    [ToolParam("Search query. Supports GitHub qualifiers like language:cs, org:dotnet, repo:owner/name.")]
    public required string Query { get; init; }

    [ToolParam("Search type: repositories, code, issues, commits, or topics. Default: repositories.")]
    public string? Type { get; init; }

    [ToolParam("Number of results to return, 1-100. Default: 10.")]
    [JsonPropertyName("max_results")]
    public int? MaxResults { get; init; }
}

internal sealed record SearchProvidersConfig
{
    [JsonPropertyName("github")]
    public GitHubSearchConfig? GitHub { get; init; }
}

internal sealed record GitHubSearchConfig
{
    public const string DefaultBaseUrl = "https://api.github.com";

    public static readonly GitHubSearchConfig Default = new();

    public bool Enabled { get; init; } = true;
    public string BaseUrl { get; init; } = DefaultBaseUrl;
    public string? Token { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
}

internal sealed record GitHubSearchApiResponse
{
    [JsonPropertyName("total_count")]
    public int TotalCount { get; init; }

    [JsonPropertyName("incomplete_results")]
    public bool IncompleteResults { get; init; }

    public IReadOnlyList<GitHubSearchItem> Items { get; init; } = [];
    public string? Message { get; init; }
}

internal sealed record GitHubSearchItem
{
    // Common
    public string? Name { get; init; }

    [JsonPropertyName("full_name")]
    public string? FullName { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; init; }

    public string? Description { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    // Repository
    [JsonPropertyName("stargazers_count")]
    public int? StargazersCount { get; init; }

    public string? Language { get; init; }

    // Issue / PR
    public string? State { get; init; }

    // Code
    public string? Path { get; init; }

    [JsonPropertyName("repository")]
    public GitHubSearchRepo? Repository { get; init; }
}

internal sealed record GitHubSearchRepo
{
    [JsonPropertyName("full_name")]
    public string? FullName { get; init; }
}
