namespace PuddingPlatform.Data.Dtos;

/// <summary>Read-only task detail. No credentials, installation identifiers, prompts or private session references.</summary>
public sealed record TaskOwnerProfileDto(string AgentId, string DisplayName, string Lifecycle,
    string SourceTemplateId, string SourceTemplateName, string? SourceTemplateDescription,
    string? ProviderId, string? ModelId, string[] Capabilities, bool IsReclaimed, bool IsFrozen);
