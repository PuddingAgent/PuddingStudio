using PuddingCode.Security;
using System.Security.Cryptography;
using System.Text;
using PuddingCode.Platform;

namespace PuddingAgent.Connectors;

/// <summary>
/// Webhook 连接器 — 通过 HTTP POST 端点接收外部 webhook 事件，
/// 支持 HMAC-SHA256 签名验证，将入站事件转换为内部消息并转发给 Runtime。
/// </summary>
public sealed class WebhookConnector : IPuddingConnector
{
    private readonly ILogger<WebhookConnector> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private ConnectorContext? _context;

    private long _messagesReceived;
    private long _messagesSent;
    private long _errors;
    private DateTimeOffset? _lastReceiveTime;
    private DateTimeOffset? _lastErrorTime;
    private string? _lastError;

    /// <summary>Webhook HMAC 签名密钥。</summary>
    private readonly string? _signingSecret;

    public ConnectorDescriptor Descriptor { get; } = new()
    {
        ConnectorId = "webhook-001",
        ConnectorType = "webhook",
        Protocol = "HTTP",
        Version = "1.0",
        Description = "接收外部 Webhook HTTP POST 事件并转发到 Agent Runtime",
        Capabilities = ["receive", "send"],
    };

    public WebhookConnector(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<WebhookConnector> logger)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        var secret = configuration["Webhook:SigningSecret"];
        // IConfiguration 中未展开的引用不是密钥，不能直接用它验签。
        if (!string.IsNullOrWhiteSpace(secret) && !secret.Contains("{{vault:", StringComparison.OrdinalIgnoreCase))
            _signingSecret = secret;
    }

    public Task StartAsync(ConnectorContext context, CancellationToken ct = default)
    {
        _context = context;
        _context.Log("[Webhook] 连接器已启动，等待 webhook 事件...");
        if (_signingSecret is null)
            _logger.LogWarning("[Webhook] Signing secret not configured. Incoming requests will be rejected.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        _context?.Log("[Webhook] 连接器已停止。");
        _logger.LogInformation("[Webhook] Connector stopped. Received={Received} Sent={Sent} Errors={Errors}",
            _messagesReceived, _messagesSent, _errors);
        return Task.CompletedTask;
    }

    public async Task SendAsync(ConnectorMessage message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message.Target))
        {
            _logger.LogWarning("[Webhook] SendAsync 缺少 Target URL");
            return;
        }

        try
        {
            var uri = OutboundUrlSafetyPolicy.Public.Require(message.Target);
            using var httpClient = _httpClientFactory.CreateClient("WebhookOutbound");
            httpClient.Timeout = TimeSpan.FromSeconds(30);
            var content = new StringContent(message.Content, Encoding.UTF8, "application/json");

            // 复制元数据到请求头
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = content
            };
            foreach (var kv in message.Metadata)
                if (!kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            Interlocked.Increment(ref _messagesSent);
            _logger.LogInformation("[Webhook] SendAsync to {Target} → {StatusCode}", uri.Host, response.StatusCode);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _errors);
            _lastErrorTime = DateTimeOffset.UtcNow;
            _lastError = ex.Message;
            _logger.LogError("[Webhook] SendAsync failed ({Reason})", ex.GetType().Name);
        }
    }

    public Task<ConnectorOperationResult> OperateAsync(
        string operation, Dictionary<string, string>? parameters = null, CancellationToken ct = default)
    {
        return operation switch
        {
            "rotate_secret" => Task.FromResult(RotateSecret()),
            _ => Task.FromResult(new ConnectorOperationResult
            {
                Success = false,
                Error = $"Unknown operation: {operation}"
            })
        };
    }

    public Task<ConnectorDiagnostics> GetDiagnosticsAsync(CancellationToken ct = default)
    {
        return Task.FromResult(new ConnectorDiagnostics
        {
            Status = _context != null ? "running" : "stopped",
            MessagesReceived = _messagesReceived,
            MessagesSent = _messagesSent,
            Errors = _errors,
            LastReceiveTime = _lastReceiveTime,
            LastErrorTime = _lastErrorTime,
            LastError = _lastError,
        });
    }

    /// <summary>
    /// 验证 webhook 请求的 HMAC-SHA256 签名。
    /// 签名算法：HMAC-SHA256(requestBody, signingSecret) → hex → "sha256=" + hex
    /// 请求头：X-Webhook-Signature 或 X-Hub-Signature-256
    /// </summary>
    public bool VerifySignature(string requestBody, string? signatureHeader)
    {
        if (_signingSecret is null || string.IsNullOrWhiteSpace(signatureHeader))
            return false;

        const string expectedPrefix = "sha256=";
        var signature = signatureHeader.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
            ? signatureHeader.AsSpan(expectedPrefix.Length)
            : signatureHeader.AsSpan();
        Span<byte> supplied = stackalloc byte[SHA256.HashSizeInBytes];
        if (signature.Length != supplied.Length * 2 ||
            Convert.FromHexString(signature, supplied, out _, out _) != System.Buffers.OperationStatus.Done)
            return false;

        var computed = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_signingSecret), Encoding.UTF8.GetBytes(requestBody));
        return CryptographicOperations.FixedTimeEquals(computed, supplied);
    }

    /// <summary>
    /// 处理入站 webhook 事件 — 验证签名后构造 PuddingIngressEnvelope，
    /// 通过 OnEventReceived 回调投递给 Runtime。
    /// </summary>
    public async Task<bool> HandleIncomingAsync(
        string channelId, string body, string? signatureHeader,
        Dictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        // 验证签名
        if (!VerifySignature(body, signatureHeader))
        {
            Interlocked.Increment(ref _errors);
            _lastErrorTime = DateTimeOffset.UtcNow;
            _lastError = "Signature verification failed";
            return false;
        }

        Interlocked.Increment(ref _messagesReceived);
        _lastReceiveTime = DateTimeOffset.UtcNow;

        var metadata = headers ?? [];
        if (!metadata.ContainsKey("source_type")) metadata["source_type"] = "webhook";
        if (!metadata.ContainsKey("source_id")) metadata["source_id"] = channelId;
        if (!metadata.ContainsKey("source_name")) metadata["source_name"] = "webhook";

        var correlationId = metadata.TryGetValue("X-Session-Id", out var sid) && !string.IsNullOrWhiteSpace(sid)
            ? sid
            : null;

        var envelope = new PuddingIngressEnvelope
        {
            ChannelId = channelId,
            ChannelType = "webhook",
            UserExternalId = $"webhook:{channelId}",
            MessageText = body,
            MessageType = "webhook_event",
            CorrelationId = correlationId,
            Metadata = metadata,
        };

        if (_context?.OnEventReceived != null)
        {
            try
            {
                await _context.OnEventReceived(envelope, ct);
                _logger.LogInformation("[Webhook] 事件已投递。channel={ChannelId} bodyLen={Len}", channelId, body.Length);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                _lastErrorTime = DateTimeOffset.UtcNow;
                _lastError = ex.Message;
                _logger.LogError(ex, "[Webhook] OnEventReceived 回调异常 channel={ChannelId}", channelId);
                return false;
            }
        }
        else
        {
            _logger.LogWarning("[Webhook] OnEventReceived 未设置，事件丢弃 channel={ChannelId}", channelId);
        }

        return true;
    }

    private ConnectorOperationResult RotateSecret()
    {
        _logger.LogInformation("[Webhook] rotate_secret 操作已请求（需外部更新配置）");
        return new ConnectorOperationResult
        {
            Success = true,
            Data = "Secret rotation acknowledged. Update Webhook:SigningSecret in configuration."
        };
    }
}
