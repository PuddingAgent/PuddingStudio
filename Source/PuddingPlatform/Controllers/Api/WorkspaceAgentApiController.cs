using System.Text.Json.Serialization;
using PuddingChatScope;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCliQuota;
using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingCode.Security;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;
using Microsoft.Extensions.Logging;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 工作空间内的 Agent 实例管理 API（文件式配置，存储在 data/agents/ 和 data/workspaces/）。
/// </summary>
[Authorize]
[ApiController]
[Route("api/workspaces/{workspaceId}/agents")]
public class WorkspaceAgentApiController(
    WorkspaceAgentFileService fileService,
    IAgentAccessLevelService accessLevels,
    ILogger<WorkspaceAgentApiController> logger,
    IWorkspaceCliInstallations? cli = null,
    ICliQuotaService? cliQuotas = null,
    LlmProviderFileService? llmProviders = null,
    IScopedChatGrants? grants = null,
    ILlmConfigService? models = null) : ControllerBase, IAsyncActionFilter
{
    // Management, avatar and quota subroutes do not offer a task view.
    async Task IAsyncActionFilter.OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor.RouteValues["action"] != nameof(Get) &&
            context.RouteData.Values["agentId"] is string agentId &&
            context.RouteData.Values["workspaceId"] is string workspaceId &&
            await fileService.FindChatAgentAsync(workspaceId, agentId, context.HttpContext.RequestAborted) is not { IsResident: true })
        {
            context.Result = NotFound();
            return;
        }
        await next();
    }

    private string? ActorId => ChatOwner.Stable(User);

    private IReadOnlyList<CliInstallationOption> Installations(string workspaceId) =>
        ActorId is { } actor && cli != null ? cli.List(workspaceId, actor) : [];

    private IReadOnlyList<LlmModelInfo>? modelCatalog;

    internal WorkspaceAgentDto WithSource(WorkspaceAgentDto agent, IReadOnlyList<CliInstallationOption> options)
    {
        var source = agent.CliInstallationId is { } id
            ? options.FirstOrDefault(i => i.InstallationId == id)
            : options.FirstOrDefault(i => i.AgentId == agent.AgentId);
        if (source != null) agent = agent with { CliDriver = source.Driver, CliInstallationId = source.InstallationId };
        var supportsImages = agent.CliInstallationId != null || agent.CliDriver != null
            ? CliImagePolicy.Supports(agent.CliDriver)
            : SupportsVision(agent, modelCatalog ??= models?.GetAllModels() ?? []);
        return agent with { SupportsImageInput = supportsImages };
    }

    private static bool SupportsVision(WorkspaceAgentDto agent, IReadOnlyList<LlmModelInfo> catalog) =>
        catalog.Any(m => !m.IsEmbedding && !m.IsDeprecated &&
            string.Equals(m.ProviderId, agent.PreferredProviderId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.ModelId, agent.PreferredModelId, StringComparison.OrdinalIgnoreCase) &&
            m.CapabilityTags.Contains("vision", StringComparer.OrdinalIgnoreCase) &&
            !m.CapabilityTags.Contains("image-generation", StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// 附加非阻塞额度/余额摘要（只读内存缓存，绝不阻塞列表响应、绝不伪造数据）：
    /// - CLI 绑定（antigravity/agy）→ 读 <see cref="ICliQuotaService.TryGetCachedQuota"/>；
    /// - LLM provider → 沿用 <see cref="LlmProviderFileService.TryGetCachedBalance"/>。
    /// </summary>
    private WorkspaceAgentDto WithQuota(WorkspaceAgentDto agent)
    {
        if (CliQuotaService.IsAgyTool(agent.CliDriver))
        {
            var summary = CliQuotaMapping.ToAgentSummary(cliQuotas?.TryGetCachedQuota(CliQuotaService.AgyTool));
            return summary is null ? agent : agent with { Quota = summary };
        }

        if (string.IsNullOrWhiteSpace(agent.CliDriver)
            && string.IsNullOrWhiteSpace(agent.CliInstallationId)
            && !string.IsNullOrWhiteSpace(agent.PreferredProviderId))
        {
            var balance = CliQuotaMapping.ToProviderBalanceSummary(
                llmProviders?.TryGetCachedBalance(agent.PreferredProviderId));
            return balance is null ? agent : agent with { Quota = balance };
        }

        return agent;
    }

    private async Task<bool> CanListAsync(string workspaceId, string? lifecycle, string? taskId, CancellationToken ct)
    {
        if (lifecycle is null or "resident") return taskId is null;
        return lifecycle == "task" && !string.IsNullOrWhiteSpace(taskId) && grants != null
            && ChatOwner.Authenticated(User) is { } owner
            && await grants.GetAsync(workspaceId, owner, taskId, ct) != ChatGrant.None;
    }

    // GET /api/workspaces/{workspaceId}/agents
    [HttpGet]
    public async Task<ActionResult<List<WorkspaceAgentDto>>> List(string workspaceId, CancellationToken ct,
        [FromQuery] string? lifecycle = null, [FromQuery] string? taskId = null)
    {
        if (!await CanListAsync(workspaceId, lifecycle, taskId, ct)) return NotFound();
        var agents = await fileService.ListVisibleAgentsAsync(workspaceId, taskId, ct);
        var options = Installations(workspaceId);
        return Ok(agents.Select(a => WithQuota(WithSource(a, options))).ToList());
    }

    // GET /api/workspaces/{workspaceId}/agents/{agentId}
    [HttpGet("{agentId}")]
    public async Task<ActionResult<WorkspaceAgentDto>> Get(string workspaceId, string agentId, CancellationToken ct,
        [FromQuery] string? lifecycle = null, [FromQuery] string? taskId = null)
    {
        if (!await CanListAsync(workspaceId, lifecycle, taskId, ct)) return NotFound();
        var agent = await fileService.GetVisibleAgentAsync(workspaceId, agentId, taskId, ct);
        if (agent is null) return NotFound();
        return Ok(WithQuota(WithSource(agent, Installations(workspaceId))));
    }

    // POST /api/workspaces/{workspaceId}/agents
    [HttpPost]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<WorkspaceAgentDto>> Create(
        string workspaceId, [FromBody] CreateWorkspaceAgentRequest req, CancellationToken ct)
    {
        try
        {
            var driver = req.LocalCliDriver;
            if (req.CliInstallationId is { } id)
                driver = Installations(workspaceId).FirstOrDefault(i => i.InstallationId == id)?.Driver;
            var result = await fileService.CreateAgentAsync(workspaceId, req, ct, ActorId, User.IsInRole("admin"), canBindNode: User.IsInRole("admin"));
            return CreatedAtAction(nameof(Get),
                new { workspaceId, agentId = result.AgentId }, WithSource(result with { CliDriver = driver }, []));
        }
        catch (UnauthorizedAccessException ex)
        {
            var defaultMessage = new UnauthorizedAccessException().Message;
            var message = string.IsNullOrWhiteSpace(ex.Message) || string.Equals(ex.Message, defaultMessage, StringComparison.Ordinal)
                ? "当前账号无权绑定此 CLI 安装。"
                : ex.Message;
            return StatusCode(StatusCodes.Status403Forbidden, new { message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (WorkspaceAuditAgentConflictException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] Create conflict workspace={WorkspaceId}", workspaceId);
            return Conflict(new
            {
                message = "Agent ID 已存在，请更换后重试。",
                workspaceId = ex.WorkspaceId,
                existingAgentId = ex.ExistingAgentId,
            });
        }
    }

    [HttpGet("cli-installations")]
    [WorkspaceEvidenceAccess]
    public ActionResult<IReadOnlyList<CliInstallationOption>> ListInstallations(
        string workspaceId, [FromServices] IWorkspaceCliInstallations installations) =>
        Ok(installations.List(workspaceId, ActorId ?? ""));

    [HttpGet("/api/studio/cli-discovery")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<IReadOnlyList<CliToolOption>>> Discover(
        [FromQuery] string workspaceId, [FromServices] IWorkspaceCliInstallations installations, CancellationToken ct) =>
        Ok(await installations.DiscoverAsync(workspaceId, ActorId!, User.IsInRole("admin"), ct));

    [HttpGet("cli-models")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<IReadOnlyDictionary<string, string>>> CliModelsForSource(
        string workspaceId,
        [FromQuery] string? installationId = null,
        [FromQuery] string? driver = null,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        if (cli == null || ActorId is not { } actor)
            return NotFound();
        try
        {
            return Ok(await cli.ListModelsForSourceAsync(workspaceId, actor, User.IsInRole("admin"), installationId, driver, ct, refresh));
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] CliModelsForSource forbidden workspace={WorkspaceId} installation={InstallationId} driver={Driver}", workspaceId, installationId, driver);
            return StatusCode(StatusCodes.Status403Forbidden, new { message = string.IsNullOrWhiteSpace(ex.Message) ? "当前账号无权读取此 CLI 工具的模型列表。" : ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] CliModelsForSource timeout workspace={WorkspaceId} installation={InstallationId} driver={Driver}", workspaceId, installationId, driver);
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] CliModelsForSource failed workspace={WorkspaceId} installation={InstallationId} driver={Driver}", workspaceId, installationId, driver);
            return StatusCode(StatusCodes.Status502BadGateway, new { message = ex.Message });
        }
    }

    [HttpGet("{agentId}/cli-models")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<IReadOnlyDictionary<string, string>>> CliModels(
        string workspaceId,
        string agentId,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        if (cli == null || ActorId is not { } actor || await fileService.GetAgentAsync(workspaceId, agentId, ct) == null)
            return NotFound();
        try
        {
            return Ok(await cli.ListModelsAsync(workspaceId, actor, agentId, ct, refresh));
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] CliModels forbidden workspace={WorkspaceId} agent={AgentId}", workspaceId, agentId);
            return StatusCode(StatusCodes.Status403Forbidden, new { message = string.IsNullOrWhiteSpace(ex.Message) ? "当前账号无权读取此智能体的 CLI 模型列表。" : ex.Message });
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] CliModels timeout workspace={WorkspaceId} agent={AgentId}", workspaceId, agentId);
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] CliModels failed workspace={WorkspaceId} agent={AgentId}", workspaceId, agentId);
            return StatusCode(StatusCodes.Status502BadGateway, new { message = ex.Message });
        }
    }

    // PUT /api/workspaces/{workspaceId}/agents/{agentId}
    [HttpPut("{agentId}")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<WorkspaceAgentDto>> Update(
        string workspaceId, string agentId,
        [FromBody] UpdateWorkspaceAgentRequest req, CancellationToken ct)
    {
        try
        {
            var result = await fileService.UpdateAgentAsync(workspaceId, agentId, req, ct, ActorId);
            return Ok(WithSource(result, Installations(workspaceId)));
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "请使用启用此工具的账号修改对话模型。" });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (WorkspaceAuditAgentConflictException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] Update conflict workspace={WorkspaceId} agent={AgentId}", workspaceId, agentId);
            return Conflict(new
            {
                message = "Agent ID 已存在，请更换后重试。",
                workspaceId = ex.WorkspaceId,
                existingAgentId = ex.ExistingAgentId,
            });
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    // POST /api/workspaces/{workspaceId}/agents/{agentId}/freeze
    [HttpPost("{agentId}/freeze")]
    public async Task<IActionResult> Freeze(string workspaceId, string agentId, CancellationToken ct)
    {
        var agent = await fileService.SetFrozenAsync(workspaceId, agentId, frozen: true, ct);
        return Ok(WithSource(agent, Installations(workspaceId)));
    }

    // POST /api/workspaces/{workspaceId}/agents/{agentId}/unfreeze
    [HttpPost("{agentId}/unfreeze")]
    public async Task<IActionResult> Unfreeze(string workspaceId, string agentId, CancellationToken ct)
    {
        var agent = await fileService.SetFrozenAsync(workspaceId, agentId, frozen: false, ct);
        return Ok(WithSource(agent, Installations(workspaceId)));
    }

    // PUT /api/workspaces/{workspaceId}/agents/{agentId}/reasoning-effort
    // 只写思考强度一个字段：聊天面板下拉与 /effort 命令共用这条路径。
    // 不用 PUT 整体更新，是因为 UpdateWorkspaceAgentRequest 是整份替换语义，
    // 缺省字段会把无关配置一并覆盖。
    [HttpPut("{agentId}/reasoning-effort")]
    public async Task<ActionResult<WorkspaceAgentDto>> SetReasoningEffort(
        string workspaceId,
        string agentId,
        [FromBody] SetAgentReasoningEffortRequest request,
        CancellationToken ct)
    {
        try
        {
            var agent = await fileService.UpdateReasoningEffortAsync(
                workspaceId, agentId, request.ReasoningEffort, ct);
            return Ok(WithSource(agent, Installations(workspaceId)));
        }
        catch (ArgumentException ex)
        {
            // 非法档位显式拒绝，不静默回落：静默会让用户以为改了、实际按默认跑。
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    // DELETE /api/workspaces/{workspaceId}/agents/{agentId}
    [HttpDelete("{agentId}")]
    public async Task<IActionResult> Delete(string workspaceId, string agentId, CancellationToken ct)
    {
        try
        {
            await fileService.DeleteAgentAsync(workspaceId, agentId, ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    public sealed record PresetAvatarRequest(string AvatarId);

    [HttpPut("{agentId}/avatar")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<WorkspaceAgentDto>> SetPresetAvatar(
        string workspaceId, string agentId, [FromBody] PresetAvatarRequest request, CancellationToken ct)
    {
        try
        {
            var updated = await fileService.SetPresetAvatarAsync(workspaceId, agentId, request.AvatarId, ct);
            return Ok(WithSource(updated, Installations(workspaceId)));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "未找到对应的智能体。" });
        }
    }

    // POST /api/workspaces/{workspaceId}/agents/{agentId}/avatar
    [HttpPost("{agentId}/avatar")]
    [WorkspaceEvidenceAccess]
    [RequestSizeLimit(2 * 1024 * 1024 + 64 * 1024)] // multipart headers in addition to the 2 MB file
    public async Task<ActionResult<WorkspaceAgentDto>> UploadAvatar(
        string workspaceId,
        string agentId,
        [FromForm] IFormFile? file,
        CancellationToken ct)
    {
        if (file is null || file.Length <= 0)
            return BadRequest(new { message = "请选择要上传的头像图片。" });
        if (file.Length > 2 * 1024 * 1024)
            return BadRequest(new { message = "头像图片大小不能超过 2 MB。" });

        try
        {
            await using var ms = new MemoryStream((int)file.Length);
            await file.CopyToAsync(ms, ct);
            var updated = await fileService.SaveCustomAvatarAsync(workspaceId, agentId, ms.ToArray(), ct);
            return Ok(WithSource(updated, Installations(workspaceId)));
        }
        catch (InvalidDataException ex)
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { message = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "未找到对应的智能体。" });
        }
    }

    // GET /api/workspaces/{workspaceId}/agents/{agentId}/avatar
    [HttpGet("{agentId}/avatar")]
    public async Task<IActionResult> GetAvatar(string workspaceId, string agentId, CancellationToken ct)
    {
        // Keep the image version check in addition to workspace authorization.
        var resolved = await fileService.TryResolveCustomAvatarFileAsync(workspaceId, agentId, Request.Query["v"], ct);
        if (resolved is null)
            return NotFound();

        Response.Headers.CacheControl = "private, no-cache";
        Response.Headers.XContentTypeOptions = "nosniff";
        return PhysicalFile(resolved.Value.FilePath, resolved.Value.ContentType);
    }

    // DELETE /api/workspaces/{workspaceId}/agents/{agentId}/avatar
    [HttpDelete("{agentId}/avatar")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<WorkspaceAgentDto>> DeleteAvatar(
        string workspaceId,
        string agentId,
        CancellationToken ct)
    {
        try
        {
            var updated = await fileService.DeleteCustomAvatarAsync(workspaceId, agentId, ct);
            return Ok(WithSource(updated, Installations(workspaceId)));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "未找到对应的智能体。" });
        }
    }

    [HttpPut("{agentId}/management-grant")]
    [Authorize(Roles = "admin")]
    [WorkspaceEvidenceAccess]
    public async Task<ActionResult<WorkspaceAgentDto>> SetManagementGrant(string workspaceId, string agentId,
        [FromBody] SetAgentManagementGrantRequest request, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor ||
            actor.Equals(agentId, StringComparison.OrdinalIgnoreCase) ||
            actor.StartsWith(ExternalAccessTokenDefaults.ActorIdPrefix, StringComparison.Ordinal) ||
            User.Identities.Any(i => i.AuthenticationType == ExternalAccessTokenDefaults.Scheme) ||
            User.HasClaim(c => c.Type is ExternalAccessTokenClaimNames.TokenId or ExternalAccessTokenClaimNames.ActorType))
            return Forbid();

        try
        {
            var updated = await fileService.SetManagementGrantAsync(workspaceId, agentId, request.Enabled, ct, actor);
            return Ok(WithQuota(WithSource(updated, Installations(workspaceId))));
        }
        catch (KeyNotFoundException) { return NotFound(); }
    }

    // GET /api/workspaces/{workspaceId}/agents/{agentId}/access-level
    // 读：前端下拉在切换到不同 Agent 时靠它同步状态（用户 2026-09-19 需求 4）。
    [HttpGet("{agentId}/access-level")]
    public ActionResult<AgentAccessLevelDto> GetAccessLevel(string workspaceId, string agentId)
        => Ok(ToAccessLevelDto(agentId, accessLevels.Get(agentId)));

    // PUT /api/workspaces/{workspaceId}/agents/{agentId}/access-level
    // 写：设为 auto（撤销）或 full（durationSeconds 为空=持久；非空=临时授权）。
    // 授予「完全访问」是高权限动作，与 /yolo 命令同级，故限 admin。
    [HttpPut("{agentId}/access-level")]
    [Authorize(Roles = "admin")]
    public ActionResult<AgentAccessLevelDto> SetAccessLevel(
        string workspaceId,
        string agentId,
        [FromBody] SetAgentAccessLevelRequest request)
    {
        if (!Enum.TryParse<AgentAccessLevel>(request.Level, ignoreCase: true, out var level))
            return BadRequest(new { message = "level 必须是 auto 或 full。" });

        if (request.DurationSeconds is <= 0)
            return BadRequest(new { message = "durationSeconds 必须为正整数，或留空表示持久授权。" });

        try
        {
            var ttl = request.DurationSeconds is { } seconds
                ? TimeSpan.FromSeconds(seconds)
                : (TimeSpan?)null;
            var state = accessLevels.Set(agentId, level, ttl, User?.Identity?.Name ?? "admin");
            return Ok(ToAccessLevelDto(agentId, state));
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "[WorkspaceAgentApi] Access level store unavailable agent={AgentId}", agentId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Agent 访问级别存储不可用（宿主未配置数据目录）。",
            });
        }
    }

    private static AgentAccessLevelDto ToAccessLevelDto(string agentId, AgentAccessLevelState state)
    {
        var now = DateTimeOffset.UtcNow;
        var active = state.IsFullAt(now);
        return new AgentAccessLevelDto(
            agentId,
            active ? "full" : "auto",
            active,
            active && state.ExpiresAtUtc is { } expires ? expires.ToUniversalTime().ToString("O") : null,
            active && state.IsTemporary);
    }
}

/// <summary>Agent 访问级别读结果。过期后 Level 会如实回落为 auto（不返回陈旧值）。</summary>
public sealed record AgentAccessLevelDto(
    string AgentId,
    string Level,
    bool FullAccessActive,
    string? ExpiresAtUtc,
    bool Temporary);

/// <summary>Agent 访问级别写请求。DurationSeconds 留空 = 持久授权；非空 = 临时授权。</summary>
public sealed record SetAgentAccessLevelRequest(string Level, int? DurationSeconds = null);

/// <summary>
/// Agent 思考强度写请求。<c>high</c> / <c>max</c> 为显式档位；
/// <c>auto</c> 或留空表示清除该 Agent 的显式配置、回到模型默认。
/// </summary>
public sealed record SetAgentReasoningEffortRequest(string? ReasoningEffort);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetAgentManagementGrantRequest([property: JsonRequired] bool Enabled);
