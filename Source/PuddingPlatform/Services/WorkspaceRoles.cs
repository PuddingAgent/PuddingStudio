using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public enum WorkspaceCapability
{
    WorkspaceRead, ArtifactDownloadRelease,
    IssueCreate, IssueEditOwn, IssueComment, AttachmentUpload,
    DefectCreateTriage, ArtifactDownloadPrerelease, QaVerify,
    IssueTriage, TaskWrite, TaskDispatch, AgentChat, ArtifactUpload,
    MemberManage, ReleasePublish, ApprovalPolicy, QuotaManage
}

public static class WorkspaceRoles
{
    public static WorkspaceAccessPolicy Level(string? role) => role switch
    {
        "manager" => WorkspaceAccessPolicy.Manage,
        "developer" => WorkspaceAccessPolicy.Write,
        "viewer" or "reporter" or "qa" => WorkspaceAccessPolicy.ReadOnly,
        _ => WorkspaceAccessPolicy.None
    };

    public static string Resolve(string? role, WorkspaceAccessPolicy level) =>
        level == WorkspaceAccessPolicy.None ? "" :
        !string.IsNullOrEmpty(role) ? role : level switch
        {
            WorkspaceAccessPolicy.Manage => "manager",
            WorkspaceAccessPolicy.Write => "developer",
            WorkspaceAccessPolicy.ReadOnly => "viewer",
            _ => ""
        };

    public static bool TryParse(string? role, string? accessLevel, out string name, out WorkspaceAccessPolicy level)
    {
        name = role?.Trim().ToLowerInvariant() ?? "";
        level = Level(name);
        if (role != null) return level != WorkspaceAccessPolicy.None;
        if (!Enum.TryParse(accessLevel, true, out level) || !Enum.IsDefined(level)) return false;
        name = Resolve(null, level);
        return true;
    }

    public static bool Allows(string role, WorkspaceCapability capability) => capability switch
    {
        WorkspaceCapability.WorkspaceRead or WorkspaceCapability.ArtifactDownloadRelease =>
            Level(role) >= WorkspaceAccessPolicy.ReadOnly,
        WorkspaceCapability.IssueCreate or WorkspaceCapability.IssueEditOwn or
            WorkspaceCapability.IssueComment or WorkspaceCapability.AttachmentUpload =>
            role is "reporter" or "qa" or "developer" or "manager",
        WorkspaceCapability.DefectCreateTriage or WorkspaceCapability.ArtifactDownloadPrerelease or
            WorkspaceCapability.QaVerify => role is "qa" or "developer" or "manager",
        WorkspaceCapability.IssueTriage or WorkspaceCapability.TaskWrite or WorkspaceCapability.TaskDispatch or
            WorkspaceCapability.AgentChat or WorkspaceCapability.ArtifactUpload => role is "developer" or "manager",
        WorkspaceCapability.MemberManage or WorkspaceCapability.ReleasePublish or
            WorkspaceCapability.ApprovalPolicy or WorkspaceCapability.QuotaManage => role == "manager",
        _ => false
    };
}
