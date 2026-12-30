using PuddingCode.Core;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingRuntime.Services.Diagnostics;

namespace PuddingRuntime.Services;

internal static class TurnStreamDiagnostics
{
    internal static StreamErrorDiagnostic BuildStreamErrorDiagnostic(
        RuntimeDispatchRequest request,
        string? traceId,
        string agentInstanceId,
        LlmConfig? llmConfig,
        int round,
        int maxRounds,
        int consecutiveFailures,
        Exception exception,
        string message,
        DateTimeOffset timestampUtc)
    {
        var httpStatusCode = exception is HttpRequestException httpException && httpException.StatusCode is not null
            ? (int)httpException.StatusCode.Value
            : (int?)null;
        var errorCode = httpStatusCode is not null
            ? $"HTTP_{httpStatusCode.Value}"
            : exception is VisionPipelineException vision ? vision.Code : exception.GetType().Name;

        var errorId = $"llm-{Guid.NewGuid():N}";
        var providerId = request.CallerLlmSnapshot?.ProviderId ?? request.LlmProfile?.ProviderId;
        // 投影与导出：给界面「标题 + 大概原因 + 建议动作」，给用户「一键复制完整现场」的载荷。
        var export = TerminalDiagnosticExport.Build(
            exception,
            LlmCallDiagnosticsScope.Current,
            new TerminalDiagnosticExport.Input
            {
                TimestampUtc = timestampUtc,
                SessionId = request.SessionId,
                TurnId = request.ExecutionIdentity?.TurnId,
                ExecutionId = request.ExecutionIdentity?.RunId,
                MessageId = request.MessageId,
                TraceId = traceId,
                ErrorId = errorId,
                WorkspaceId = request.WorkspaceId,
                AgentTemplateId = request.AgentTemplateId,
                AgentInstanceId = agentInstanceId,
                ProviderId = providerId,
                ModelId = llmConfig?.ModelId,
                EndpointHost = SafeHost(llmConfig?.Endpoint),
                Round = round,
                MaxRounds = maxRounds,
                ConsecutiveFailures = consecutiveFailures,
            });

        return new StreamErrorDiagnostic
        {
            IsError = true,
            ErrorId = errorId,
            Message = message,
            SessionId = request.SessionId,
            MessageId = request.MessageId,
            TurnId = request.ExecutionIdentity?.TurnId,
            TraceId = traceId,
            TimestampUtc = timestampUtc,
            Location = exception is VisionPipelineException ? "agent.stream.vision_preflight"
                : export.Phase == "build" ? "agent.stream.request_preflight" : "agent.stream.llm_provider",
            ErrorCode = LlmFailureDiagnostics.TryGet(exception, out var attachedCause) ? attachedCause.Code : errorCode,
            ExceptionType = exception.GetType().FullName ?? exception.GetType().Name,
            HttpStatusCode = httpStatusCode,
            Round = round,
            MaxRounds = maxRounds,
            ConsecutiveFailures = consecutiveFailures,
            WorkspaceId = request.WorkspaceId,
            AgentTemplateId = request.AgentTemplateId,
            AgentInstanceId = agentInstanceId,
            ProviderId = providerId,
            ModelId = llmConfig?.ModelId,
            EndpointHost = SafeHost(llmConfig?.Endpoint),
            CauseCode = export.CauseCode,
            CauseTitle = export.Presentation.Title,
            CauseShortCause = export.Presentation.ShortCause,
            RemediationHint = export.Cause.RemediationHint,
            Severity = export.Presentation.Severity,
            Retryable = export.Presentation.Retryable,
            CausePhase = export.Phase,
            ReportVersion = export.ReportVersion,
            EvidenceJson = export.EvidenceJson,
            ReportText = export.ReportText,
            ReportJson = export.ReportJson,
        };
    }

    internal static string BuildStreamErrorDiagnosticMarkdown(StreamErrorDiagnostic error)
    {
        var lines = new List<string>
        {
            "## 请求失败",
            "",
        };

        // 先给用户看得懂的东西：标题 + 大概原因（技术细节在下面的诊断信息与复制载荷里）。
        if (!string.IsNullOrWhiteSpace(error.CauseTitle))
            lines.Add($"**{error.CauseTitle}**");
        if (!string.IsNullOrWhiteSpace(error.CauseShortCause))
            lines.Add(error.CauseShortCause);
        if (!string.IsNullOrWhiteSpace(error.CauseTitle) || !string.IsNullOrWhiteSpace(error.CauseShortCause))
            lines.Add("");

        lines.Add(error.Message);
        lines.Add("");
        lines.Add("### 诊断信息");
        lines.Add($"- Session ID: `{error.SessionId}`");

        if (!string.IsNullOrWhiteSpace(error.TurnId))
            lines.Add($"- Message ID / Turn ID: `{error.TurnId}`");
        if (!string.IsNullOrWhiteSpace(error.TraceId))
            lines.Add($"- Trace ID: `{error.TraceId}`");

        lines.Add($"- Error ID: `{error.ErrorId}`");
        lines.Add($"- Time: `{error.TimestampUtc:O}`");
        lines.Add($"- Location: `{error.Location}`");
        lines.Add($"- Error Code: `{error.ErrorCode}`");
        lines.Add($"- Round: `{error.Round}/{error.MaxRounds}`");

        if (!string.IsNullOrWhiteSpace(error.CauseCode))
            lines.Add($"- 因果码: `{error.CauseCode}`");
        if (!string.IsNullOrWhiteSpace(error.CausePhase))
            lines.Add($"- 失败阶段: `{error.CausePhase}`");
        if (!string.IsNullOrWhiteSpace(error.CauseCode))
            lines.Add($"- 可重试: `{(error.Retryable ? "是" : "否")}`");
        if (!string.IsNullOrWhiteSpace(error.RemediationHint))
            lines.Add($"- 处置建议: {error.RemediationHint}");

        if (!string.IsNullOrWhiteSpace(error.ProviderId))
            lines.Add($"- Provider: `{error.ProviderId}`");
        if (!string.IsNullOrWhiteSpace(error.ModelId))
            lines.Add($"- Model: `{error.ModelId}`");
        if (!string.IsNullOrWhiteSpace(error.EndpointHost))
            lines.Add($"- Endpoint Host: `{error.EndpointHost}`");

        return string.Join("\n", lines);
    }

    internal sealed record StreamErrorDiagnostic
    {
        public required bool IsError { get; init; }
        public required string ErrorId { get; init; }
        public required string Message { get; init; }
        public required string SessionId { get; init; }
        public string? MessageId { get; init; }
        public string? TurnId { get; init; }
        public string? TraceId { get; init; }
        public required DateTimeOffset TimestampUtc { get; init; }
        public required string Location { get; init; }
        public required string ErrorCode { get; init; }
        public string? ExceptionType { get; init; }
        public int? HttpStatusCode { get; init; }
        public required int Round { get; init; }
        public required int MaxRounds { get; init; }
        public required int ConsecutiveFailures { get; init; }
        public string? WorkspaceId { get; init; }
        public string? AgentTemplateId { get; init; }
        public string? AgentInstanceId { get; init; }
        public string? ProviderId { get; init; }
        public string? ModelId { get; init; }
        public string? EndpointHost { get; init; }

        // ── 可诊断基础设施 §12：界面呈现 + 可复制的完整现场 ──
        /// <summary>稳定因果码（界面按它本地化，而不是回显原始异常文本）。</summary>
        public string? CauseCode { get; init; }
        public string? CauseTitle { get; init; }
        public string? CauseShortCause { get; init; }
        public string? RemediationHint { get; init; }
        public string? Severity { get; init; }
        public bool Retryable { get; init; }
        public string? CausePhase { get; init; }

        /// <summary>复制载荷的 schema 版本（前端据此决定如何解析/展示）。</summary>
        public string? ReportVersion { get; init; }

        /// <summary>有界证据 JSON（已脱敏、已限长，含异常链）。</summary>
        public string? EvidenceJson { get; init; }

        /// <summary>「复制诊断信息」的文本（人读、可直接粘贴给维护者）。</summary>
        public string? ReportText { get; init; }

        /// <summary>「下载 JSON」的载荷（机器读）。</summary>
        public string? ReportJson { get; init; }
    }

    internal static string SafeHost(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return "";

        return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? uri.Host
            : endpoint;
    }
}
