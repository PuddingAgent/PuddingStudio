using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pudding.ToolPlugins.Contracts;
using Pudding.ToolPlugins.Runtime;

namespace PuddingRuntime.Controllers;

[ApiController]
[Authorize(Roles = "admin")]
[Route("api/tool-plugins")]
public sealed class ExecutablePluginsController(IExecutablePluginControl plugins) : ControllerBase
{
    [HttpGet]
    public IActionResult List()
    {
        var snapshot = plugins.List();
        return Ok(new
        {
            catalog = snapshot.Catalog, hostTools = snapshot.HostTools, activations = snapshot.Activations,
            revision = snapshot.Revision, workerInstalled = snapshot.WorkerInstalled,
            sdkDirectory = snapshot.SdkDirectory, coreProcessId = snapshot.CoreProcessId
        });
    }

    [HttpGet("diagnostics")]
    public IActionResult Diagnostics() => Ok(plugins.Diagnostics());

    [HttpPost("import")]
    [RequestSizeLimit(65L * 1024 * 1024)]
    public async Task<IActionResult> Import(IFormFile file, CancellationToken ct)
    {
        try { await using var stream = file.OpenReadStream(); return Ok(await plugins.ImportAsync(stream, ct)); }
        catch (PluginException ex) { return BadRequest(ex.Failure); }
    }

    [HttpPost("load")]
    public async Task<IActionResult> Load(PluginLoadRequest request, CancellationToken ct)
    {
        try
        {
            var result = await plugins.LoadAsync(request.ContentHash, request.OperationId, request.Scope,
                new(request.ExecuteApproved, request.ApprovedCapabilities.ToHashSet(StringComparer.Ordinal), request.EnableHooks), request.ExpectedRevision, ct);
            return Ok(result);
        }
        catch (PluginException ex) { return StatusCode(ex.Failure.Code == "plugin.revision_conflict" ? 409 : 400, ex.Failure); }
    }

    [HttpPost("unload")]
    public async Task<IActionResult> Unload(PluginUnloadRequest request, CancellationToken ct)
    {
        try { return Ok(await plugins.UnloadAsync(request.ActivationId, request.Scope, request.ExpectedRevision, ct)); }
        catch (PluginException ex) { return StatusCode(ex.Failure.Code == "plugin.revision_conflict" ? 409 : 400, ex.Failure); }
    }
}
public sealed record PluginLoadRequest(string ContentHash, string OperationId, PluginScope Scope,
    bool ExecuteApproved, string[] ApprovedCapabilities, bool EnableHooks, long? ExpectedRevision);
public sealed record PluginUnloadRequest(string ActivationId, PluginScope Scope, long? ExpectedRevision);
