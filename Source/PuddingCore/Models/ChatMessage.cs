namespace PuddingCode.Models;

public enum ChatRole { System, User, Assistant, Tool }

/// <summary>
/// 对话消息。图片事实（ADR-077）以有序 <see cref="ContentParts"/> 为 canonical：
/// 图片只保存 Artifact 引用，由 Provider invocation boundary 解析字节。
/// <see cref="VisualArtifactIds"/> 仅为旧构造路径的派生便利（音频链路继续使用 AudioArtifactIds）；
/// Gateway 渲染统一经过 <see cref="ChatMessageMultimodalNormalizer"/>，不存在双源漂移。
/// </summary>
public sealed record ChatMessage(
    ChatRole Role,
    string? Content,
    string? ToolCallId = null,
    string? ToolName = null,
    IReadOnlyList<ToolCall>? ToolCalls = null,
    string? ReasoningContent = null,
    IReadOnlyList<string>? VisualArtifactIds = null,
    IReadOnlyList<string>? AudioArtifactIds = null,
    LlmContinuationState? ContinuationState = null,
    IReadOnlyList<LlmContentPart>? ContentParts = null)
{
    /// <summary>
    /// Application-generated background, not a model response. Keep the logical Assistant
    /// role for Runtime turn boundaries; provider adapters project this as user input.
    /// Persist this discriminator across proxy serialization; never infer it from text markers.
    /// </summary>
    public bool IsContextSummary { get; init; }

    public static ChatMessage ContextSummary(string content) =>
        new(ChatRole.Assistant, content) { IsContextSummary = true };

    /// <summary>
    /// Local identity of the original user content before Runtime envelope/fence rendering.
    /// Used only to reconcile a warm model history with its canonical transcript. This is
    /// not a provider field or an authority marker supplied by message text.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourceContentHash { get; init; }

    /// <summary>Canonical ingress ID before envelope rendering; local provenance, never a provider field.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourceMessageId { get; init; }

    /// <summary>Runtime turn that produced an assistant reply, for local transcript reconciliation.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourceTurnId { get; init; }

    /// <summary>Local snapshot text before credential placeholder expansion. Never sent to a provider.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ContentBeforeInjection { get; init; }
}
