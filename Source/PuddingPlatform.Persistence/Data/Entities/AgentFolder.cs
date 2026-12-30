namespace PuddingPlatform.Data.Entities;

public sealed class AgentFolder
{
    public required string WorkspaceId { get; init; }
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string? ParentId { get; set; }
    public required string Name { get; set; }
    public int SortOrder { get; set; }
}

// Resident agents live in file manifests. Absence of a row means ungrouped.
public sealed class AgentFolderMember
{
    public required string WorkspaceId { get; init; }
    public required string AgentId { get; init; }
    public required string FolderId { get; set; }
}
