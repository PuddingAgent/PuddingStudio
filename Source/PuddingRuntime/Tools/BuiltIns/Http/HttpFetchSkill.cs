using System.Text.Json;
using PuddingCode.Models;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Skills;

/// <summary>
/// HTTP Fetch Skill——发起 HTTP 请求并返回适合 Agent 上下文处理的响应内容。
/// 不需要沙箱容器，由 Runtime 宿主通过可替换的 WebClient 实现发起请求。
/// 仅支持 http:// 和 https:// 协议，防止 SSRF 滥用内部地址。
/// </summary>
[Tool(
    id: "http_fetch",
    name: "HTTP Fetch",
    description: "发起 HTTP/HTTPS 请求并返回原始、Markdown、纯文本、大纲或 JSON 格式的响应内容。【何时用】搜索工具只给了摘要/链接时，用它抓取原文页面、API 返回或文档做深度核实；需要读取指定 URL 的实际内容时使用。【怎么用】传 url（仅支持 http/https）即可；method 默认 GET，可改为 POST 并配 headers/body/content_type；output_format 选 outline/markdown/text/raw/json（默认 markdown）；outline 只给标题结构（开销最小，适合先看目录再决定读哪节）；长内容按页返回，结果末尾带 cursor，要后续内容就把 cursor 原样回传；max_response_chars 控制每页上限（默认 8192），include_headers 决定是否带响应头。【坑】仅允许 http/https 协议，SSRF 防护会拒绝内网/元数据地址；cursor 绑定产出它的 output_format，换格式会被明确拒绝；页面内容变了旧 cursor 会失效（需从头重读）；json 格式不分页；对 JS 渲染页面返回的是原始 HTML，正文提取效果取决于页面结构。",
    category: ToolCategory.Network,
    permission: ToolPermissionLevel.Medium,
    safety: ToolSafetyFlags.RequiresNetwork,
    CatalogPath = "网络/网页读取", ShortDescription = "请求网址")]
public sealed class HttpFetchSkill : PuddingToolBase<HttpFetchArgs>
{
    private readonly IWebClient _webClient;
    private readonly IHttpFetchContentFormatter _formatter;
    private readonly ILogger<HttpFetchSkill> _logger;

    private const int DefaultMaxResponseChars = 8192;

    public HttpFetchSkill(
        IWebClient webClient,
        IHttpFetchContentFormatter formatter,
        ILogger<HttpFetchSkill> logger)
    {
        _webClient = webClient;
        _formatter = formatter;
        _logger = logger;
    }

    

    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        HttpFetchArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var result = await ExecuteArgsAsync(args, context.WorkspaceId, context.SessionId, context.AgentInstanceId, ct);

        return new ToolExecutionResult
        {
            Success = result.Success,
            Output = result.Output,
            Error = result.Error,
            ExitCode = result.ExitCode,
        };
    }

        private async Task<SkillResult> ExecuteArgsAsync(
        HttpFetchArgs args,
        string workspaceId,
        string sessionId,
        string agentInstanceId,
        CancellationToken ct)
    {
        var url = args.Url?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(url))
            return Fail("URL is required.");

        // Security: only http/https — block SSRF to internal metadata endpoints etc.
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Fail("Only http:// and https:// URLs are supported.");

        var method = string.IsNullOrWhiteSpace(args.Method)
            ? "GET"
            : args.Method.Trim().ToUpperInvariant();
        if (!IsSupportedMethod(method))
            return Fail($"Unsupported HTTP method '{method}'.");

        _logger.LogInformation("[HttpFetchSkill] agent={Agent} {Method} {Url}",
            agentInstanceId, method, url);

        try
        {
            var response = await _webClient.SendAsync(new WebClientRequest
            {
                Url = url,
                Method = method,
                Headers = ParseHeaders(args.Headers),
                Body = args.Body,
                ContentType = string.IsNullOrWhiteSpace(args.ContentType)
                    ? "application/json"
                    : args.ContentType,
                TimeoutSeconds = args.TimeoutSeconds,
                CookieScope = args.CookieScope,
                CookieKey = BuildCookieKey(args.CookieScope, workspaceId, sessionId, agentInstanceId),
            }, ct);

            var formatted = _formatter.Format(response, new HttpFetchFormatOptions
            {
                OutputFormat = args.OutputFormat ?? "markdown",
                MaxResponseChars = args.MaxResponseChars ?? DefaultMaxResponseChars,
                IncludeHeaders = args.IncludeHeaders ?? false,
                Cursor = args.Cursor,
            });

            // A rejected cursor is a request error, not an HTTP outcome: surface it as such instead
            // of returning a page that looks fine but starts in the wrong place.
            if (formatted.Failure is { } failure)
                return Fail(failure.ToErrorMessage());

            var success = response.StatusCode is >= 200 and <= 299;
            return new SkillResult
            {
                Success = success,
                Output = formatted.Output,
                ExitCode = response.StatusCode,
                Error = success
                    ? null
                    : HttpFetchFailureClassifier
                        .ClassifyStatus(response.StatusCode, response.ReasonPhrase)
                        .ToErrorMessage(),
            };
        }
        // Caller-driven cancellation must propagate; only a transport failure is a tool failure.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HttpFetchSkill] Request failed for agent={Agent} url={Url}",
                agentInstanceId, url);
            return Fail(HttpFetchFailureClassifier.ClassifyException(ex).ToErrorMessage());
        }
    }

    

    private static IReadOnlyDictionary<string, string> ParseHeaders(JsonElement? headers)
    {
        if (headers is null)
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var element = headers.Value;
        if (element.ValueKind == JsonValueKind.String)
            element = ParseJsonObjectString(element.GetString());

        if (element.ValueKind != JsonValueKind.Object)
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            result[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString() ?? string.Empty
                : property.Value.GetRawText();
        }

        return result;
    }

    private static JsonElement? ParseLegacyJsonElement(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return ParseJsonObjectString(value);
    }

    private static JsonElement ParseJsonObjectString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return default;

        try
        {
            using var doc = JsonDocument.Parse(value);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static int? ParseInt(string? value)
        => int.TryParse(value, out var parsed) ? parsed : null;

    private static bool? ParseBool(string? value)
        => bool.TryParse(value, out var parsed) ? parsed : null;

    private static bool IsSupportedMethod(string method)
        => method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS";

    private static string? BuildCookieKey(
        string? cookieScope,
        string workspaceId,
        string sessionId,
        string agentInstanceId)
    {
        if (!string.Equals(cookieScope, "session", StringComparison.OrdinalIgnoreCase))
            return null;

        return $"{workspaceId}:{sessionId}:{agentInstanceId}";
    }

    private static SkillResult Fail(string error) =>
        new() { Success = false, Output = string.Empty, Error = error };
}

public sealed record HttpFetchArgs
{
    [ToolParam("HTTP or HTTPS URL to request.")]
    public required string Url { get; init; }

    [ToolParam("HTTP method: GET or POST. Default: GET.")]
    public string? Method { get; init; }

    [ToolParam("HTTP request headers as a JSON object.")]
    public JsonElement? Headers { get; init; }

    [ToolParam("Request body for methods that support a body.")]
    public string? Body { get; init; }

    [ToolParam("Request body content type. Default: application/json.")]
    public string? ContentType { get; init; }

    [ToolParam("Request timeout in seconds. Range 1-120; values outside the range are clamped. Default is configured by the web client.")]
    public int? TimeoutSeconds { get; init; }

    [ToolParam("Output format: outline, markdown, text, raw, or json. Default: markdown.")]
    public string? OutputFormat { get; init; }

    [ToolParam("Opaque cursor from a previous result's next_cursor, to read the next page. Pass it back unchanged.")]
    public string? Cursor { get; init; }

    [ToolParam("Maximum response characters to return. Default: 8192.")]
    public int? MaxResponseChars { get; init; }

    [ToolParam("Whether to include response headers in the output. Default: false.")]
    public bool? IncludeHeaders { get; init; }

    [ToolParam("Cookie scope hint for the web client: none or session. Default: none.")]
    public string? CookieScope { get; init; }
}
