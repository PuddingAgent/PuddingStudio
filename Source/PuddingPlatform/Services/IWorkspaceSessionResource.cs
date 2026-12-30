namespace PuddingPlatform.Controllers.Api;

/// <summary>For controllers whose session keys refer to a different server-owned store.</summary>
public interface IWorkspaceSessionResource
{
    string? WorkspaceForSession(string sessionId);
}
