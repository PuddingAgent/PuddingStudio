using System.Text.Json;

namespace PuddingFinance.Biying;

/// <summary>
/// 必盈数据源的宿主侧运行时（单例）：负责**凭据读取 + 连接复用 + 配额/缓存跨调用持续**。
///
/// 为什么必须单例：配额是日累计的、缓存是进程内 LRU。如果每次工具调用都新建 client，
/// 配额会永远显示"没用过"，缓存也永不命中——两者都会静默失效，而且不会报错。
///
/// 凭据来源：<c>{DataRoot}/config/biying.api.json</c>（不进仓库）。
/// 缺少配置时**不抛异常**，而是返回可读错误：工具层要能把这个错误原样回给模型，
/// 让模型知道"是配置没配"而不是"端点不存在"。
/// </summary>
public sealed class BiyingFinanceRuntime : IDisposable
{
    private readonly Lazy<RuntimeState> _state;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public BiyingFinanceRuntime(string configPath)
    {
        ConfigPath = configPath ?? throw new ArgumentNullException(nameof(configPath));
        _state = new Lazy<RuntimeState>(CreateState, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>配置文件的绝对路径（诊断与回执用；不含凭据）。</summary>
    public string ConfigPath { get; }

    public RuntimeState Resolve() => _state.Value;

    private RuntimeState CreateState()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return RuntimeState.Unavailable($"必盈配置缺失：{ConfigPath}。请在该文件写入 licence 后再调用。");

            using var stream = File.OpenRead(ConfigPath);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            if (!root.TryGetProperty("licence", out var licenceElement)
                || string.IsNullOrWhiteSpace(licenceElement.GetString()))
                return RuntimeState.Unavailable($"必盈配置缺少 licence 字段：{ConfigPath}。");

            var options = new BiyingOptions
            {
                Licence = licenceElement.GetString()!.Trim(),
                DailyQuota = ReadInt(root, "dailyQuota", 10_000),
                QuotaWarnRatio = ReadDouble(root, "quotaWarnRatio", 0.8d),
            };

            var catalog = BiyingEndpointCatalog.LoadEmbedded();
            var client = new BiyingClient(_http, catalog, options);
            return new RuntimeState(
                new BiyingMarketTool(client),
                new BiyingFinancialTool(client),
                new BiyingSectorTool(client),
                new BiyingFlowTool(client),
                new BiyingRawTool(client),
                client,
                null);
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
        {
            // 配置坏了也要给出可行动信息，而不是让工具直接炸掉
            return RuntimeState.Unavailable($"必盈配置无法解析：{ConfigPath} — {exception.Message}");
        }
    }

    private static int ReadInt(JsonElement root, string name, int fallback)
        => root.TryGetProperty(name, out var element) && element.TryGetInt32(out var value) ? value : fallback;

    private static double ReadDouble(JsonElement root, string name, double fallback)
        => root.TryGetProperty(name, out var element) && element.TryGetDouble(out var value) ? value : fallback;

    public void Dispose() => _http.Dispose();

    /// <summary>解析后的运行时状态：要么五个工具都可用，要么带着一条可读的不可用原因。</summary>
    public sealed record RuntimeState(
        BiyingMarketTool? Market,
        BiyingFinancialTool? Financial,
        BiyingSectorTool? Sector,
        BiyingFlowTool? Flow,
        BiyingRawTool? Raw,
        BiyingClient? Client,
        string? Error)
    {
        public bool IsAvailable => Error is null && Market is not null && Financial is not null
                                   && Sector is not null && Flow is not null && Raw is not null;

        public static RuntimeState Unavailable(string error) => new(null, null, null, null, null, null, error);
    }
}
