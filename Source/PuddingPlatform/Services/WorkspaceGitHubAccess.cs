using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Security;

namespace PuddingPlatform.Services;

internal sealed record GitHubGrant(string Actor, bool Physical);

/// <summary>Check the live platform grant before model binding, in addition to the workspace route filter.</summary>
internal sealed class WorkspaceGitHubAccess(PlatformDbContext db) : IAsyncResourceFilter
{
    public const string Read = "ws:github.read";
    public const string Write = "ws:github.write";

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (http.User.Identities.Any(i => i.AuthenticationType == ExternalAccessTokenAuthentication.Scheme))
        {
            context.Result = new ForbidResult();
            return;
        }
        if (ChatOwner.Authenticated(http.User) is not { } actor)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        var ct = http.RequestAborted;
        var write = !HttpMethods.IsGet(http.Request.Method);
        var id = context.RouteData.Values["workspaceId"] as string;
        var type = id != null && DeliverablePathResolver.ValidSegment(id)
            ? await WorkspaceAccessQuery.FindUserTypeAsync(db, id, actor,
                write ? WorkspaceAccessPolicy.Write : WorkspaceAccessPolicy.ReadOnly, ct) : null;
        bool allowed = type == UserType.Admin, physical = allowed;
        if (type != null && !allowed)
        {
            var roles = await db.AppUserRoles.AsNoTracking().Where(r => r.User.UserId == actor && r.User.IsEnabled)
                .Select(r => r.Role.PermissionsJson).ToListAsync(ct);
            foreach (var role in roles)
            {
                try
                {
                    var grants = JsonSerializer.Deserialize<string[]>(role) ?? [];
                    // The existing Git read grant covers reads during the transition, never a mutation.
                    allowed |= write ? grants.Contains(Write)
                        : grants.Contains(Read) || grants.Contains(WorkspaceGitReader.ReadPermission);
                    physical |= grants.Contains(WorkspaceGitReader.PhysicalPermission);
                }
                catch (JsonException) { } // Malformed grants confer no permissions.
            }
        }
        if (!allowed)
        {
            context.Result = new ForbidResult();
            return;
        }
        http.Features.Set(new GitHubGrant(actor, physical));
        await next();
    }

    internal static async Task<GitWorkspace?> ResolveAsync(PlatformDbContext db, PuddingDataPaths paths,
        WorkspacePathValidator validator, string id, GitHubGrant grant, CancellationToken ct)
    {
        var workspace = await WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, grant.Actor)
            .Where(w => w.WorkspaceId == id && w.IsEnabled)
            .Select(w => new { w.ProjectBasePath }).SingleOrDefaultAsync(ct);
        if (workspace == null) return null;
        bool managed = string.IsNullOrWhiteSpace(workspace.ProjectBasePath);
        string? root = managed ? paths.WorkspaceRoot(id)
            : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(workspace.ProjectBasePath, validator);
        if (root == null || !DocumentPreviewPathPolicy.IsRegularPath(root, true, out _))
            throw new DirectoryNotFoundException();
        return new(id, root, WorkspaceFileBrowserFactory.ComputeRootId(id, root), managed, grant.Physical);
    }
}
