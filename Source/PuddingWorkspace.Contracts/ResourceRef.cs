using System.Text.Json.Serialization;

namespace PuddingWorkspace.Contracts;

/// <summary>跨对话和任务保存的定位信息，不携带访问许可或本机绝对路径。</summary>
public sealed record ResourceRef(
    [property: JsonPropertyName("workspaceId")] string WorkspaceId,
    [property: JsonPropertyName("rootId")] string? RootId,
    [property: JsonPropertyName("resourceType")] string ResourceType,
    [property: JsonPropertyName("stableId")] string StableId,
    [property: JsonPropertyName("versionRef")] string VersionRef,
    [property: JsonPropertyName("anchor")] ResourceAnchor? Anchor = null,
    [property: JsonPropertyName("repoId")] string? RepoId = null);

/// <summary>行号从 1 开始，包含首尾两行。标题锚点由文档提供方解释。</summary>
public sealed record ResourceAnchor(
    [property: JsonPropertyName("startLine")] int? StartLine = null,
    [property: JsonPropertyName("endLine")] int? EndLine = null,
    [property: JsonPropertyName("heading")] string? Heading = null);
