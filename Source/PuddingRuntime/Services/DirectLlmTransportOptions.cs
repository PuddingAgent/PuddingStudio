using System.Net.Http;

namespace PuddingRuntime.Services;

/// <summary>
/// DirectLlm HttpClient 底层连接池与建连超时的最小可开关配置。
/// 默认启用保守的连接池回收，避免本地代理或对端空闲回收导致的预头断连；
/// 默认保留系统代理行为（<see cref="UseProxy"/> = true），兼容本机代理（如 127.0.0.1:7897）。
/// </summary>
public sealed record DirectLlmTransportOptions
{
    public const string SectionName = "DirectLlm:Transport";

    /// <summary>
    /// 是否启用自定义连接池调优（默认 true）。设为 false 时保留默认 <see cref="SocketsHttpHandler"/> 连接池行为。
    /// </summary>
    public bool EnablePoolTuning { get; init; } = true;

    /// <summary>TCP/TLS 建连超时秒数（默认 15s）。</summary>
    public int ConnectTimeoutSeconds { get; init; } = 15;

    /// <summary>连接池中单条连接最大存活秒数（默认 120s）。</summary>
    public int PooledConnectionLifetimeSeconds { get; init; } = 120;

    /// <summary>空闲连接在池中最大保留秒数（默认 30s）。</summary>
    public int PooledConnectionIdleTimeoutSeconds { get; init; } = 30;

    /// <summary>是否保留系统/环境代理设置（默认 true）。</summary>
    public bool UseProxy { get; init; } = true;

    /// <summary>仅允许公网模型 HTTPS 域名解析到显式信任的内网出口。</summary>
    public string[] TrustedProxyCidrs { get; init; } = [];

    /// <summary>仅用于无状态辅助请求。空值保持原模型，非空时引用已有的模型档位。</summary>
    public string? FallbackFastProfileId { get; init; }

    /// <summary>主模型近五分钟首字延迟中位数严格超过此值时尝试快路由。</summary>
    public int FastFallbackTtftThresholdMs { get; init; } = 8_000;

    /// <summary>按当前配置构造 <see cref="SocketsHttpHandler"/>。</summary>
    public SocketsHttpHandler CreatePrimaryHandler()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = UseProxy,
        };

        if (!EnablePoolTuning)
            return handler;

        handler.ConnectTimeout = TimeSpan.FromSeconds(Math.Max(1, ConnectTimeoutSeconds));
        handler.PooledConnectionLifetime = TimeSpan.FromSeconds(Math.Max(1, PooledConnectionLifetimeSeconds));
        handler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(Math.Max(1, PooledConnectionIdleTimeoutSeconds));
        handler.EnableMultipleHttp2Connections = true;
        return handler;
    }
}
