using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Workspace 全局管理 API（供 Admin SPA 调用，直接操作 PlatformDbContext）。</summary>
[Authorize]
[ApiController]
[Route("api/workspaces")]
public class WorkspaceApiController(
    PlatformDbContext db,
    WorkspacePathValidator? pathValidator = null,
    IWorkspaceProjectRootCache? projectRootCache = null,
    PuddingDataPaths? dataPaths = null) : ControllerBase
{
    private WorkspacePathValidator Validator => pathValidator ?? new WorkspacePathValidator(dataPaths);

    private bool IsAdminAuthorized() => HttpContext is null || User.IsInRole("admin");

    // GET /api/workspaces — 跨团队全局列表
    [HttpGet]
    public async Task<ActionResult<List<WorkspaceWithPermDto>>> List(CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        return Ok(await WorkspaceAccessQuery.ListVisibleAsync(db, actor, dataPaths, ct));
    }

    // GET /api/workspaces/{id}
    [HttpGet("{id}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly, "id")]
    public async Task<ActionResult<WorkspaceWithPermDto>> Get(string id, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        var rows = await WorkspaceAccessQuery.ListVisibleAsync(db, actor, dataPaths, ct, workspaceId: id);
        return rows.Count == 0 ? WorkspaceRouteAuthorizationFilter.Denied(id) : Ok(rows.Single());
    }

    [HttpGet("{id}/project-context")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly, "id")]
    public async Task<IActionResult> ProjectContext(string id, CancellationToken ct)
    {
        var hub = await ProjectContextHub.OpenAsync(db, dataPaths, id, ct);
        var saved = ProjectProfileStore.Read(dataPaths, id);
        var documents = await hub.InspectAsync(saved.Profile, saved.RootId, ct);
        return Ok(new { profile = saved.Profile, documents });
    }

    [HttpPut("{id}/project-context")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<IActionResult> SaveProjectContext(string id, [FromBody] ProjectProfile profile, CancellationToken ct)
    {
        if (dataPaths == null) return StatusCode(503);
        if (!ProjectContextPolicy.Valid(profile))
            return BadRequest(new { message = "请检查字段长度，文档限 12 个不重复的项目相对路径，使用 / 分隔并以 .md 结尾。" });
        var hub = await ProjectContextHub.OpenAsync(db, dataPaths, id, ct);
        var documents = await hub.InspectAsync(profile, hub.RootId, ct);
        if (documents.Any(x => x.State == "unavailable"))
            return BadRequest(new { message = "有文档无法读取，请检查项目路径、文件大小和编码，或将该文档归档。" });
        var saved = ProjectProfileStore.Save(dataPaths, id, profile, hub.RootId);
        if (saved == null) return Conflict(new { message = "项目资料已更新，请重新加载后合并你的改动。" });
        return Ok(new { profile = saved.Profile, documents });
    }

    // POST /api/workspaces
    [HttpPost]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<WorkspaceWithPermDto>> Create(
        [FromBody] CreateWorkspaceRequest req, CancellationToken ct)
    {
        if (!IsAdminAuthorized()) return Forbid();

        if (await db.Workspaces.AnyAsync(w => w.WorkspaceId == req.WorkspaceId, ct))
            return Conflict(new { message = $"WorkspaceId '{req.WorkspaceId}' 已存在" });

        var team = await db.Teams.FirstOrDefaultAsync(t => t.TeamId == req.TeamId, ct);
        if (team is null)
            return BadRequest(new { message = $"Team '{req.TeamId}' 不存在" });

        if (!Enum.TryParse<WorkspaceAccessPolicy>(req.TeamAccessPolicy, ignoreCase: true, out var tap) || !Enum.IsDefined(tap))
            return BadRequest(new { message = "TeamAccessPolicy 无效" });

        if (!Enum.TryParse<WorkspaceAccessPolicy>(req.CompanyAccessPolicy, ignoreCase: true, out var cap) || !Enum.IsDefined(cap))
            return BadRequest(new { message = "CompanyAccessPolicy 无效" });

        if (req.CompanySharingEnabled && cap == WorkspaceAccessPolicy.None)
            return BadRequest(new { message = "请先选择全公司共享的访问级别。" });

        var pathValidation = Validator.ValidateDirectory(req.ProjectBasePath, req.CreateDirectoryIfMissing);
        if (!pathValidation.IsValid)
            return BadRequest(new { message = pathValidation.Message, errorCode = pathValidation.ErrorCode });

        var entity = new WorkspaceEntity
        {
            WorkspaceId         = req.WorkspaceId,
            Slug                = req.WorkspaceId,
            TeamEntityId        = team.Id,
            Name                = req.Name,
            Description         = req.Description,
            UserProfile         = req.UserProfile,
            ProjectBasePath     = pathValidation.NormalizedPath,
            TeamAccessPolicy    = tap,
            CompanyAccessPolicy = cap,
            CompanySharingEnabled = req.CompanySharingEnabled,
            IsEnabled           = true,
            IsFrozen            = false,
            CreatedAt           = DateTimeOffset.UtcNow,
            UpdatedAt           = DateTimeOffset.UtcNow,
        };
        db.Workspaces.Add(entity);
        await db.SaveChangesAsync(ct);

        projectRootCache?.Set(entity.WorkspaceId, entity.ProjectBasePath);

        entity.Team = team;
        return CreatedAtAction(nameof(Get), new { id = entity.WorkspaceId }, ToDto(entity));
    }

    // PUT /api/workspaces/{id}
    [HttpPut("{id}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<ActionResult<WorkspaceWithPermDto>> Update(
        string id, [FromBody] UpdateWorkspaceRequest req, CancellationToken ct)
    {
        var ws = await db.Workspaces
            .Include(w => w.Team)
            .Include(w => w.Members)
            .FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        // Rebinding an arbitrary machine directory would grant access outside this workspace.
        var projectPath = req.ProjectBasePath;
        if (!User.IsInRole("admin"))
        {
            if (req.CreateDirectoryIfMissing || (projectPath != null && projectPath != ws.ProjectBasePath))
                return Forbid();
            projectPath = ws.ProjectBasePath;
        }

        if (!Enum.TryParse<WorkspaceAccessPolicy>(req.TeamAccessPolicy, ignoreCase: true, out var tap) || !Enum.IsDefined(tap))
            return BadRequest(new { message = "TeamAccessPolicy 无效" });

        if (!Enum.TryParse<WorkspaceAccessPolicy>(req.CompanyAccessPolicy, ignoreCase: true, out var cap) || !Enum.IsDefined(cap))
            return BadRequest(new { message = "CompanyAccessPolicy 无效" });

        // Updating unrelated settings must not silently enable or reconfigure company access.
        if (req.CompanySharingEnabled is null) cap = ws.CompanyAccessPolicy;
        var sharing = req.CompanySharingEnabled ?? ws.CompanySharingEnabled;
        if (sharing != ws.CompanySharingEnabled || cap != ws.CompanyAccessPolicy)
        {
            if (!User.IsInRole("admin") || ChatOwner.Authenticated(User) is not { } userId ||
                !await db.AppUsers.AnyAsync(u => u.UserId == userId && u.IsEnabled && u.UserType == UserType.Admin, ct))
                return Forbid();
        }
        if (sharing && cap == WorkspaceAccessPolicy.None)
            return BadRequest(new { message = "请先选择全公司共享的访问级别。" });

        var pathValidation = Validator.ValidateDirectory(projectPath, req.CreateDirectoryIfMissing);
        if (!pathValidation.IsValid)
            return BadRequest(new { message = pathValidation.Message, errorCode = pathValidation.ErrorCode });

        ws.Name                = req.Name;
        ws.Description         = req.Description;
        ws.UserProfile         = req.UserProfile;
        ws.ProjectBasePath     = pathValidation.NormalizedPath;
        ws.TeamAccessPolicy    = tap;
        ws.CompanyAccessPolicy = cap;
        ws.CompanySharingEnabled = sharing;
        ws.IsEnabled           = req.IsEnabled;
        ws.UpdatedAt           = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);
        projectRootCache?.Set(ws.WorkspaceId, ws.ProjectBasePath);
        return Ok(ToDto(ws, User.IsInRole("admin") ? "Admin" : "Manage"));
    }

    // DELETE /api/workspaces/{id}
    [HttpDelete("{id}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    [Authorize(Roles = "admin")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        if (!IsAdminAuthorized()) return Forbid();

        var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        if (ws.WorkspaceId == "default")
            return BadRequest(new { message = "不能删除内置默认工作区" });

        // 架构不变量：删除工作区只移除平台记录与缓存，严禁删除用户 ProjectBasePath 下的任何文件或目录。
        db.Workspaces.Remove(ws);
        await db.SaveChangesAsync(ct);
        projectRootCache?.Remove(ws.WorkspaceId);
        return NoContent();
    }

    // POST /api/workspaces/{id}/freeze
    [HttpPost("{id}/freeze")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<IActionResult> Freeze(string id, CancellationToken ct)
    {
        var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        ws.IsFrozen  = true;
        ws.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok();
    }

    // POST /api/workspaces/{id}/unfreeze
    [HttpPost("{id}/unfreeze")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<IActionResult> Unfreeze(string id, CancellationToken ct)
    {
        var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        ws.IsFrozen  = false;
        ws.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok();
    }

    // ──────────────────────────── Member 管理 ────────────────────────────

    // GET /api/workspaces/{id}/members
    [HttpGet("{id}/members")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly, "id")]
    public async Task<ActionResult<List<WorkspaceMemberDto>>> ListMembers(string id, CancellationToken ct)
    {
        var ws = await db.Workspaces
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        var members = await db.WorkspaceMembers
            .AsNoTracking()
            .Where(m => m.WorkspaceEntityId == ws.Id)
            .Include(m => m.User)
            .OrderBy(m => m.Id)
            .ToListAsync(ct);

        return Ok(members.Select(m => new WorkspaceMemberDto(
            m.Id,
            m.User.UserId,
            m.User.Username,
            m.User.DisplayName,
            WorkspaceRoles.Level(WorkspaceRoles.Resolve(m.Role, m.AccessLevel)).ToString(),
            WorkspaceRoles.Resolve(m.Role, m.AccessLevel))).ToList());
    }

    [HttpGet("{id}/member-candidates")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<IActionResult> MemberCandidates(string id, [FromQuery] string? q, CancellationToken ct)
    {
        var users = db.AppUsers.AsNoTracking().Where(u => u.IsEnabled &&
            !u.WorkspaceMemberships.Any(m => m.Workspace.WorkspaceId == id));
        // 工作区管理权限不包含全平台用户目录。选择器初次打开不带 q，也必须限定在所属团队。
        if (!User.IsInRole("admin"))
            users = users.Where(u => u.TeamMemberships.Any(m =>
                db.Workspaces.Any(w => w.WorkspaceId == id && w.TeamEntityId == m.TeamEntityId)));
        if (q?.Trim() is { Length: > 0 } prefix)
            users = users.Where(u => u.UserId.StartsWith(prefix) || u.Username.StartsWith(prefix) ||
                                    (u.DisplayName != null && u.DisplayName.StartsWith(prefix)));
        return Ok(await users.OrderBy(u => u.UserId).Take(50)
            .Select(u => new { u.UserId, u.Username, u.DisplayName }).ToListAsync(ct));
    }

    // POST /api/workspaces/{id}/members
    [HttpPost("{id}/members")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<ActionResult<WorkspaceMemberDto>> AddMember(
        string id, [FromBody] AddWorkspaceMemberRequest req, CancellationToken ct)
    {
        var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        var user = await db.AppUsers.FirstOrDefaultAsync(u => u.UserId == req.UserId, ct);
        if (user is null) return BadRequest(new { message = $"用户 '{req.UserId}' 不存在" });

        if (!WorkspaceRoles.TryParse(req.Role, req.AccessLevel, out var role, out var level))
            return BadRequest(new { message = "请选择有效的工作区角色" });

        if (await db.WorkspaceMembers.AnyAsync(
                m => m.WorkspaceEntityId == ws.Id && m.UserEntityId == user.Id, ct))
            return Conflict(new { message = "该用户已是工作区成员" });

        var entity = new WorkspaceMemberEntity
        {
            WorkspaceEntityId = ws.Id,
            UserEntityId      = user.Id,
            AccessLevel       = level,
            Role = role,
            AddedAt           = DateTimeOffset.UtcNow,
        };
        db.WorkspaceMembers.Add(entity);
        await db.SaveChangesAsync(ct);

        return Ok(new WorkspaceMemberDto(
            entity.Id, user.UserId, user.Username, user.DisplayName, entity.AccessLevel.ToString(), entity.Role));
    }

    [HttpPut("{id}/members/{memberId:int}")]
    [RequireWorkspaceCapability(WorkspaceCapability.MemberManage, "id")]
    public async Task<ActionResult<WorkspaceMemberDto>> UpdateMember(
        string id, int memberId, [FromBody] UpdateWorkspaceMemberRequest req, CancellationToken ct)
    {
        if (!WorkspaceRoles.TryParse(req.Role, null, out var role, out var level))
            return BadRequest(new { message = "请选择有效的工作区角色" });

        var member = await db.WorkspaceMembers.Include(m => m.User)
            .SingleOrDefaultAsync(m => m.Id == memberId && m.Workspace.WorkspaceId == id, ct);
        if (member == null) return NotFound();
        member.Role = role;
        member.AccessLevel = level;
        await db.SaveChangesAsync(ct);
        return Ok(new WorkspaceMemberDto(member.Id, member.User.UserId, member.User.Username,
            member.User.DisplayName, level.ToString(), role));
    }

    // DELETE /api/workspaces/{id}/members/{memberId}
    [HttpDelete("{id}/members/{memberId:int}")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage, "id")]
    public async Task<IActionResult> RemoveMember(string id, int memberId, CancellationToken ct)
    {
        var ws = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == id, ct);
        if (ws is null) return NotFound();

        var m = await db.WorkspaceMembers
            .FirstOrDefaultAsync(m => m.Id == memberId && m.WorkspaceEntityId == ws.Id, ct);
        if (m is null) return NotFound();

        db.WorkspaceMembers.Remove(m);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private WorkspaceWithPermDto ToDto(WorkspaceEntity w, string level = "Admin") => new(
        w.Id,
        w.WorkspaceId,
        w.Slug,
        w.Team?.TeamId  ?? w.TeamEntityId.ToString(),
        w.Team?.Name    ?? string.Empty,
        w.Name,
        w.Description,
        w.TeamAccessPolicy.ToString(),
        w.CompanyAccessPolicy.ToString(),
        w.IsEnabled,
        w.IsFrozen,
        w.Members?.Count ?? 0,
        w.CreatedAt,
        w.UserProfile,
        w.ProjectBasePath,
        !string.IsNullOrWhiteSpace(w.ProjectBasePath)
            ? w.ProjectBasePath
            : dataPaths?.WorkspaceRoot(w.WorkspaceId), level, w.CompanySharingEnabled, "manager");
}
