namespace PuddingCode.Diagnostics;

/// <summary>本机出站策略拒绝。即使被传输层包装，也能与远端 HTTP 错误区分。</summary>
public sealed class OutboundAddressBlockedException(string message) : HttpRequestException(message);
