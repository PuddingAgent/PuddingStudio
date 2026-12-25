using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Legacy = PuddingController.Controllers;

namespace PuddingHost.Hosting;

/// <summary>
/// The legacy catalog, raw approvals, audit and process-wide diagnostics are not workspace projections.
/// Do not expose them as a parallel route around the scoped Platform API.
/// </summary>
internal sealed class LegacyControlPlaneAuthorization : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers)
        {
            var type = controller.ControllerType.AsType();
            if (type != typeof(Legacy.WorkspaceController) && type != typeof(Legacy.SessionController) &&
                type != typeof(Legacy.ApprovalController) && type != typeof(Legacy.DebugController) &&
                type != typeof(Legacy.AuditController) && type != typeof(PuddingRuntime.Controllers.RuntimeSessionController))
                continue;
            foreach (var action in controller.Actions)
            foreach (var selector in action.Selectors)
            {
                // Only the workspace-scoped listing is covered by the authenticated workspace read grant.
                var workspaceList = type == typeof(Legacy.SessionController)
                    && action.ActionMethod.Name == nameof(Legacy.SessionController.ListByWorkspace);
                selector.EndpointMetadata.Add(workspaceList ? new AuthorizeAttribute() : new AuthorizeAttribute { Roles = "admin" });
            }
        }
    }
}
