using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.ReleaseCenter;

internal sealed class ArtifactException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public static ArtifactException Invalid(string message) => new(400, message);
    public static ArtifactException Denied() => new(403, "你没有此操作的权限，请联系工作区主管。");
    public static ArtifactException Missing() => new(404, "文件或版本不存在，或已过期。请刷新列表。");
    public static ArtifactException Conflict(string message) => new(409, message);
}

// The release center consumes only this subset of the §1.2 WorkspaceCapability contract.
// Resolve membership once per request, never from request body fields.
internal sealed class ArtifactAccess(string workspace, string actor, IReadOnlySet<string> grants)
{
    public string Workspace => workspace;
    public string Actor => actor;
    public bool Report => grants.Contains("issue.create");
    public bool Prerelease => grants.Contains("artifact.download_prerelease");
    public bool Upload => grants.Contains("artifact.upload");
    public bool Publish => grants.Contains("release.publish");

    internal static ArtifactAccess ForRole(string ws, string actor, string role)
    {
        var capabilities = new HashSet<string>(StringComparer.Ordinal) { "workspace.read", "artifact.download_release" };
        switch (role)
        {
            case "manager": capabilities.Add("release.publish"); goto case "developer";
            case "developer": capabilities.Add("artifact.upload"); goto case "qa";
            case "qa": capabilities.Add("artifact.download_prerelease"); goto case "reporter";
            case "reporter": capabilities.Add("issue.create"); break;
            case "viewer": break;
            default: throw ArtifactException.Denied();
        }
        return new(ws, actor, capabilities);
    }

    internal static ArtifactAccess ForAssignment(string ws, string agent) =>
        new(ws, agent, new HashSet<string> { "artifact.upload" });

    public static async Task<ArtifactAccess> ResolveAsync(PlatformDbContext db, string ws, string actor, CancellationToken ct)
    {
        var level = await WorkspaceAccessQuery.GetEffectiveAccessAsync(db, ws, actor, ct);
        if (level == WorkspaceAccessPolicy.None) throw ArtifactException.Denied();
        if (level == WorkspaceAccessPolicy.Manage) return ForRole(ws, actor, "manager");

        // #555_01 owns the member Role mapping. Without a role, the base grant is the ceiling.
        string? role = null;
        if (db.Model.FindEntityType(typeof(WorkspaceMemberEntity))?.FindProperty("Role") != null)
            role = await db.WorkspaceMembers.Where(m => m.Workspace.WorkspaceId == ws && m.User.UserId == actor)
                .Select(m => EF.Property<string>(m, "Role")).SingleOrDefaultAsync(ct);
        return ForRole(ws, actor, role switch
        {
            "qa" or "reporter" or "viewer" => role,
            null or "" or "developer" when level == WorkspaceAccessPolicy.Write => "developer",
            _ => "viewer"
        });
    }

    public bool CanDownload(string channel) => channel switch
    {
        "release" => grants.Contains("artifact.download_release"),
        "prerelease" => Prerelease,
        "build" => Upload,
        _ => false
    };

    public void RequirePublisher(bool prerelease)
    {
        if (!(prerelease ? Upload : Publish)) throw ArtifactException.Denied();
    }
}
