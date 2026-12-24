using System.Net.Sockets;
using System.Text.Json;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services;

/// <summary>只续发未产出任何增量的模型请求，保留原轮次、预算、已完成工具和取消监视器。</summary>
internal sealed class UpstreamRecovery(RuntimeExecutionIdentity identity)
{
    internal const string Notice = "[SYSTEM] 上一回合因上游传输中断，已自动恢复，请先核对最近一条工具结果后继续";
    private readonly List<ToolCall> _completed = [];
    private bool _resumed;

    // 只记本命令已完整提交到历史的工具轮。压缩可能删掉历史，不能依赖模型复述来去重。
    public void Committed(IReadOnlyList<ToolCall> calls)
    {
        if (!_resumed) _completed.AddRange(calls);
    }

    public bool HasLastResult(IReadOnlyList<ChatMessage> messages)
    {
        if (_completed.Count == 0) return true;
        var last = _completed[^1];
        var index = messages.Count - 1;
        while (index >= 0 && messages[index].Role != ChatRole.Tool) index--;
        if (index < 0 || messages[index].ToolCallId != last.Id ||
            (string.IsNullOrWhiteSpace(messages[index].Content) && messages[index].ContentParts is not { Count: > 0 }))
            return false;
        while (index >= 0 && messages[index].Role == ChatRole.Tool) index--;
        return index >= 0 && messages[index].Role == ChatRole.Assistant
            && messages[index].ToolCalls?.Any(call => call.Id == last.Id && call.Name == last.Name) == true;
    }

    public bool TryStart(Exception error, IReadOnlyList<ChatMessage> messages, out string? code)
    {
        code = null;
        if (_resumed || !HasLastResult(messages) || !IsTransient(error, out code)
            || identity.Recovery?.TryClaim(identity) != true)
            return false;
        _resumed = true;
        return true;
    }

    private static bool IsTransient(Exception error, out string? code)
    {
        code = null;
        // 只有网关确诊的超时才可信。不能把本地预算超时、裸取消、业务异常中的文本当成上游故障。
        if (!LlmFailureDiagnostics.TryGet(error, out var cause))
        {
            if (error is not (HttpRequestException or HttpIOException or SocketException))
                return false;
            cause = LlmFailureDiagnostics.Classify(error, null);
        }
        code = cause.Code;
        if (!cause.Retryable) return false;
        if (code == DiagnosticCauseCode.UnclassifiedTransport)
        {
            var chain = ExceptionChainInspector.Flatten(error);
            return chain.Any(e => e is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded })
                || ExceptionChainInspector.IsConnectionReset(ExceptionChainInspector.SocketErrorCode(chain));
        }
        return code is DiagnosticCauseCode.ResponseHeadersReset or DiagnosticCauseCode.RequestUploadReset
            or DiagnosticCauseCode.ResponseReadReset or DiagnosticCauseCode.ConnectFailed
            or DiagnosticCauseCode.FirstChunkTimeout or DiagnosticCauseCode.HttpClientTimeout;
    }

    // 新生成的调用 ID 也可能指向同一副作用。比较规范工具名和 JSON 值，忽略对象键顺序和空白。
    public bool BlockReplay(ToolCall candidate, out SkillResult result)
    {
        result = null!;
        if (!_resumed || !_completed.Any(previous => previous.Id == candidate.Id ||
                string.Equals(previous.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
                && SameArguments(previous.ArgumentsJson, candidate.ArgumentsJson)))
            return false;
        result = new SkillResult
        {
            Success = false, ExitCode = 1, Output = "",
            Error = "此工具调用在中断前已有结果，已跳过重复执行。请核对已有结果后继续。"
        };
        return true;
    }

    private static bool SameArguments(string left, string right)
    {
        if (left == right) return true;
        try
        {
            using var a = JsonDocument.Parse(ToolArgumentPolicy.ForDispatch(left));
            using var b = JsonDocument.Parse(ToolArgumentPolicy.ForDispatch(right));
            return JsonElement.DeepEquals(a.RootElement, b.RootElement);
        }
        catch (JsonException) { return false; }
    }
}
