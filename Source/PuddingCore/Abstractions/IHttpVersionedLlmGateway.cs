using PuddingCode.Models;

namespace PuddingCode.Abstractions;

/// <summary>允许单次流式请求指定首选 HTTP 版本，不改变共享客户端或模型协议。</summary>
public interface IHttpVersionedLlmGateway : ILlmGateway
{
    IAsyncEnumerable<StreamDelta> ChatStreamAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ITool> tools,
        Version preferredVersion,
        CancellationToken ct);
}
