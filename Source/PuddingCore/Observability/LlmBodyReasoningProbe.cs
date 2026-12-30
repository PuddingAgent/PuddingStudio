using System.Text.Json;

namespace PuddingCode.Observability;

/// <summary>
/// 从出站报文里读出思考强度。
///
/// 为什么需要它：捕获日志目前只记字节数、指纹和 token，读不出"报文里到底有没有
/// reasoning 段"。于是「重启后怎么算通过」这个验收标准只能靠单元测试间接推断，
/// 线上没有任何直接证据——这正是我在设计文档里写过、却仍然犯的一次仪表不足。
///
/// 只在 PUDDING_CAPTURE_REQUEST 打开时被调用，所以整份报文的解析成本不计入常态。
/// 解析失败一律返回 null：诊断代码不允许因为报文形状异常而让请求失败。
/// </summary>
public static class LlmBodyReasoningProbe
{
    // Scan the wire JSON without allocating a DOM or decoding message and image strings.
    internal static string? ReadUtf8(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            string? effort = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                    continue;
                var reasoning = reader.ValueTextEquals("reasoning"u8);
                reader.Read();
                if (!reasoning)
                {
                    reader.Skip();
                    continue;
                }
                effort = null;
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var match = reader.ValueTextEquals("effort"u8);
                    reader.Read();
                    if (match)
                        effort = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    reader.Skip();
                }
            }
            return effort is null ? null : LlmBodyTextSanitizer.RedactInlineImages(effort).Text;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>报文里 reasoning.effort 的值；没有该段时返回 null。</summary>
    public static string? TryReadReasoningEffort(string? body)
        => string.IsNullOrWhiteSpace(body) ? null : ReadUtf8(System.Text.Encoding.UTF8.GetBytes(body));
}
