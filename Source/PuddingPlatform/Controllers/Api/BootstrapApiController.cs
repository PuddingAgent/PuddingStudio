using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Text.RegularExpressions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Utils;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 首次启动 Bootstrap 初始化 API。
/// 当数据库中尚无 Admin 用户时，引导创建首个管理员账号。
/// </summary>
[ApiController]
[Route("api/bootstrap")]
[AllowAnonymous]
public partial class BootstrapApiController(
    IConfiguration config,
    PlatformDbContext db,
    BootstrapStateService stateService,
    Sm2JwtSigner sm2JwtSigner,
    WorkspaceAgentFileService workspaceAgentFileService,
    LlmProviderFileService llmProviderFileService,
    PuddingFileLlmConfigService llmConfigService,
    ILogger<BootstrapApiController> logger,
    IAppUserRepository appUserRepo,
    ITeamRepository teamRepo,
    IWorkspaceMemberRepository wsMemberRepo) : ControllerBase
{
    private IActionResult? CheckInitialized()
    {
        var initialized = config.GetValue<bool>("Bootstrap:Initialized");
        if (initialized)
            return StatusCode(403, new { status = "error", message = "系统已完成初始化" });
        return null;
    }

    /// <summary>GET /api/bootstrap/status — 检查系统是否需要初始化</summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var lockResult = CheckInitialized();
        if (lockResult != null) return lockResult;

        var hasAdmin = await appUserRepo.AnyAdminExistsAsync(ct);
        var userCount = await appUserRepo.CountAsync(ct);

        return Ok(new
        {
            needsSetup = !hasAdmin,
            hasAdmin,
            userCount,
        });
    }

    /// <summary>POST /api/bootstrap/admin — 创建首个管理员账号</summary>
    [HttpPost("admin")]
    public async Task<IActionResult> CreateAdmin([FromBody] BootstrapAdminRequest request, CancellationToken ct)
    {
        var lockResult = CheckInitialized();
        if (lockResult != null) return lockResult;

        // 密码强度校验：≥8位，含大小写+数字（事务外提前校验）
        if (!PasswordStrengthRegex().IsMatch(request.Password))
            return BadRequest(new
            {
                status = "error",
                message = "密码必须至少8位，且包含大写字母、小写字母和数字",
            });

        // 使用 ReadCommitted 事务防止 TOCTOU 竞态条件：
        // SQLite 不支持 Serializable 隔离级别与 EF Core 的可靠交互（事务可能自动完成导致
        // "This SqliteTransaction has completed" 异常），ReadCommitted 在 EnsureCreated 表上已足够。
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // 仅当无 Admin 时允许
            if (await appUserRepo.AnyAdminExistsAsync(ct))
            {
                await transaction.RollbackAsync(ct);
                return BadRequest(new { status = "error", message = "系统已完成初始化" });
            }

            // 校验用户 ID 是否已被占用
            if (await db.AppUsers.AnyAsync(u => u.UserId == request.UserId, ct))
            {
                await transaction.RollbackAsync(ct);
                return BadRequest(new { status = "error", message = "用户 ID 已被占用" });
            }

            var entity = new AppUserEntity
            {
                UserId = request.UserId,
                Username = request.UserId,
                Email = request.Email,
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? request.UserId : request.DisplayName,
                PasswordHash = PasswordHasher.Hash(request.Password),
                UserType = UserType.Admin,
                IsEnabled = true,
            };

            db.AppUsers.Add(entity);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            await stateService.SetInitializedAsync();
            logger.LogInformation("[Bootstrap] Created first admin account userId={UserId}", entity.UserId);

            // 签发统一走 JwtTokenFactory：密钥与有效期只来自配置（security.json 的 jwt 段）。
            var token = JwtTokenFactory.CreateToken(
                config,
                sm2JwtSigner,
                entity.UserId,
                entity.DisplayName ?? entity.UserId,
                entity.Email,
                "admin",
                entity.TokenVersion);

            HttpContext.Session.SetString("username", entity.UserId);
            HttpContext.Session.SetString(JwtTokenFactory.VersionClaim, entity.TokenVersion);
            HttpContext.Session.SetString("authority", "admin");

            return Ok(new { status = "ok", type = "account", currentAuthority = "admin", token });
        }
        catch
        {
            // 事务可能已被 SQLite/EF Core 自动完成，仅在仍可用时回滚
            try { await transaction.RollbackAsync(ct); } catch (InvalidOperationException) { }
            throw;
        }
    }

    /// <summary>POST /api/bootstrap/complete — 一次性提交首次安装向导。</summary>
    [HttpPost("complete")]
    public async Task<IActionResult> Complete([FromBody] BootstrapCompleteRequest request, CancellationToken ct)
    {
        var lockResult = CheckInitialized();
        if (lockResult != null) return lockResult;

        if (request.Admin is null)
            return BadRequest(new { status = "error", message = "缺少管理员账号信息" });

        if (!PasswordStrengthRegex().IsMatch(request.Admin.Password))
            return BadRequest(new
            {
                status = "error",
                message = "密码必须至少8位，且包含大写字母、小写字母和数字",
            });

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            if (await appUserRepo.AnyAdminExistsAsync(ct))
            {
                await transaction.RollbackAsync(ct);
                return BadRequest(new { status = "error", message = "系统已完成初始化" });
            }

            if (await db.AppUsers.AnyAsync(u => u.UserId == request.Admin.UserId, ct))
            {
                await transaction.RollbackAsync(ct);
                return BadRequest(new { status = "error", message = "用户 ID 已被占用" });
            }

            if (await db.AppUsers.AnyAsync(u => u.Email == request.Admin.Email, ct))
            {
                await transaction.RollbackAsync(ct);
                return BadRequest(new { status = "error", message = "邮箱已被占用" });
            }

            var admin = new AppUserEntity
            {
                UserId = request.Admin.UserId,
                Username = request.Admin.UserId,
                Email = request.Admin.Email,
                DisplayName = string.IsNullOrWhiteSpace(request.Admin.DisplayName)
                    ? request.Admin.UserId
                    : request.Admin.DisplayName,
                PasswordHash = PasswordHasher.Hash(request.Admin.Password),
                UserType = UserType.Admin,
                IsEnabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            db.AppUsers.Add(admin);
            await db.SaveChangesAsync(ct);

            var workspace = await EnsureDefaultWorkspaceAsync(admin, request.Defaults, ct);
            var providerResult = await ConfigureProviderAsync(request.Provider, ct);
            await EnsureDefaultTemplateRoutingAsync(workspace.WorkspaceId, providerResult, ct);
            await EnsureDefaultAgentAsync(workspace.WorkspaceId, request.Defaults, providerResult, ct);

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            await stateService.SetInitializedAsync();
            logger.LogInformation(
                "[Bootstrap] Completed setup userId={UserId} providerId={ProviderId} workspaceId={WorkspaceId}",
                admin.UserId,
                providerResult.ProviderId,
                workspace.WorkspaceId);

            // 签发统一走 JwtTokenFactory：密钥与有效期只来自配置（security.json 的 jwt 段）。
            var token = JwtTokenFactory.CreateToken(
                config,
                sm2JwtSigner,
                admin.UserId,
                admin.DisplayName ?? admin.UserId,
                admin.Email,
                "admin",
                admin.TokenVersion);

            HttpContext.Session.SetString("username", admin.UserId);
            HttpContext.Session.SetString(JwtTokenFactory.VersionClaim, admin.TokenVersion);
            HttpContext.Session.SetString("authority", "admin");

            return Ok(new BootstrapCompleteResponse(
                "ok",
                "admin",
                token,
                providerResult.ProviderId,
                providerResult.ChatModelId,
                providerResult.MemoryModelId,
                workspace.WorkspaceId,
                new BootstrapHealthSummary(
                    Database: true,
                    Admin: true,
                    Provider: providerResult.Configured,
                    Workspace: true,
                    Warnings: providerResult.Warnings)));
        }
        catch
        {
            try { await transaction.RollbackAsync(ct); } catch (InvalidOperationException) { }
            throw;
        }
    }

    private async Task<WorkspaceEntity> EnsureDefaultWorkspaceAsync(
        AppUserEntity admin,
        BootstrapDefaultsRequest? defaults,
        CancellationToken ct)
    {
        const string teamId = "platform-team";
        const string workspaceId = "default";

        var team = await db.Teams.FirstOrDefaultAsync(t => t.TeamId == teamId, ct);
        if (team is null)
        {
            team = new TeamEntity
            {
                TeamId = teamId,
                Name = "平台团队",
                Description = "平台默认团队",
                IsEnabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Teams.Add(team);
            await db.SaveChangesAsync(ct);
        }

        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, ct);
        if (workspace is null)
        {
            workspace = new WorkspaceEntity
            {
                WorkspaceId = workspaceId,
                Slug = workspaceId,
                TeamEntityId = team.Id,
                Name = string.IsNullOrWhiteSpace(defaults?.WorkspaceName) ? "默认工作空间" : defaults.WorkspaceName,
                Description = "首次初始化创建的默认工作空间",
                TeamAccessPolicy = WorkspaceAccessPolicy.Write,
                CompanyAccessPolicy = WorkspaceAccessPolicy.None,
                IsEnabled = true,
                IsFrozen = false,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync(ct);
        }
        else if (!string.IsNullOrWhiteSpace(defaults?.WorkspaceName))
        {
            workspace.Name = defaults.WorkspaceName;
            workspace.UpdatedAt = DateTimeOffset.UtcNow;
        }

        if (!await teamRepo.AnyTeamMemberAsync(team.Id, admin.Id, ct))
        {
            db.TeamMembers.Add(new TeamMemberEntity
            {
                TeamEntityId = team.Id,
                UserEntityId = admin.Id,
                Role = TeamMemberRole.Admin,
                JoinedAt = DateTimeOffset.UtcNow,
            });
        }

        if (!await wsMemberRepo.AnyMemberAsync(workspace.Id, admin.Id, ct))
        {
            db.WorkspaceMembers.Add(new WorkspaceMemberEntity
            {
                WorkspaceEntityId = workspace.Id,
                UserEntityId = admin.Id,
                AccessLevel = WorkspaceAccessPolicy.Manage,
                AddedAt = DateTimeOffset.UtcNow,
            });
        }

        return workspace;
    }

    private async Task EnsureDefaultTemplateRoutingAsync(
        string workspaceId,
        BootstrapProviderResult providerResult,
        CancellationToken ct)
    {
        // 模板已迁移到文件管理（AgentTemplateFileService），不再需要 DB 种子写入
        _ = workspaceId;
        _ = providerResult;
        _ = ct;
    }

    private async Task EnsureDefaultAgentAsync(
        string workspaceId,
        BootstrapDefaultsRequest? defaults,
        BootstrapProviderResult providerResult,
        CancellationToken ct)
    {
        var existingAgents = await workspaceAgentFileService.ListAgentsAsync(workspaceId, ct);
        if (existingAgents.Count > 0) return;

        var agentName = string.IsNullOrWhiteSpace(defaults?.AgentName)
            ? "默认助手"
            : defaults.AgentName.Trim();

        await workspaceAgentFileService.CreateAgentAsync(
            workspaceId,
            new CreateWorkspaceAgentRequest(
                Name: agentName,
                Description: "首次初始化创建的默认助手",
                DisplayName: agentName,
                AvatarId: null,
                AvatarUrl: null,
                SourceTemplateId: "global:general-assistant",
                SystemPromptOverride: null,
                PreferredProviderId: providerResult.ProviderId,
                PreferredModelId: providerResult.ChatModelId),
            ct);
    }

    private async Task<BootstrapProviderResult> ConfigureProviderAsync(
        BootstrapProviderRequest? provider,
        CancellationToken ct)
    {
        if (provider is null || string.Equals(provider.Mode, "skip", StringComparison.OrdinalIgnoreCase))
        {
            return new BootstrapProviderResult(null, null, null, false, ["未配置真实模型服务，将继续使用已有或 fake provider。"]);
        }

        if (string.IsNullOrWhiteSpace(provider.ProviderId)
            || string.IsNullOrWhiteSpace(provider.Name)
            || string.IsNullOrWhiteSpace(provider.BaseUrl))
        {
            throw new InvalidOperationException("ProviderId、名称和 BaseUrl 不能为空");
        }

        var providerId = provider.ProviderId.Trim();
        var providerRequest = new UpsertLlmProviderRequest(
            ProviderId: providerId,
            Name: provider.Name.Trim(),
            BaseUrl: provider.BaseUrl.Trim(),
            ApiKey: string.IsNullOrWhiteSpace(provider.ApiKey) ? null : provider.ApiKey,
            Description: "首次初始化创建",
            IsEnabled: true);

        var modelRequests = new List<UpsertLlmModelRequest>();
        var chatModelId = CreateModelRequest(
            provider.ChatModelId,
            provider.ChatModelProtocol,
            isDefault: true,
            modelRequests);
        var memoryModelId = CreateModelRequest(
            provider.MemoryModelId,
            provider.MemoryModelProtocol,
            isDefault: false,
            modelRequests);
        await llmProviderFileService.UpsertProviderWithModelsAsync(providerRequest, modelRequests, ct);
        // Reload is now automatic inside LlmProviderFileService.SaveConfigAsync via ILlmConfigService

        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(provider.ApiKey))
            warnings.Add("未填写 API Key，后续调用真实模型可能失败。");
        if (chatModelId is null)
            warnings.Add("未填写默认聊天模型。");

        return new BootstrapProviderResult(providerId, chatModelId, memoryModelId, true, warnings);
    }

    private static string? CreateModelRequest(
        string? modelId,
        string? protocol,
        bool isDefault,
        List<UpsertLlmModelRequest> modelRequests)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return null;
        if (!string.Equals(protocol, "openai", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(protocol, "responses", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(protocol, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"模型 '{modelId}' 必须选择 openai、responses 或 anthropic 协议。");
        }

        var normalized = modelId.Trim();
        var normalizedProtocol = protocol!.Trim().ToLowerInvariant();
        modelRequests.Add(new UpsertLlmModelRequest(
            ModelId: normalized,
            Name: normalized,
            Protocol: normalizedProtocol,
            Description: isDefault ? "首次初始化默认聊天模型" : "首次初始化记忆/总结模型",
            // Match the bundled model. The default assistant and its tool schemas already exceed 8K before any history.
            MaxContextTokens: 65_536,
            MaxOutputTokens: 2048,
            InputPricePer1MTokens: 0,
            OutputPricePer1MTokens: 0,
            CacheHitPricePer1MTokens: 0,
            CapabilityTags: [],
            IsDeprecated: false,
            IsDefault: isDefault,
            IsEmbedding: false,
            SortOrder: isDefault ? 0 : 10,
            MaxConcurrentRequests: null));

        return normalized;
    }

    [GeneratedRegex(@"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).{8,}$")]
    private static partial Regex PasswordStrengthRegex();
}

public sealed record BootstrapAdminRequest(
    string UserId,
    string Email,
    string Password,
    string? DisplayName = null
);

public sealed record BootstrapCompleteRequest(
    BootstrapAdminRequest Admin,
    BootstrapProviderRequest? Provider,
    BootstrapDefaultsRequest? Defaults
);

public sealed record BootstrapProviderRequest(
    string Mode,
    string? ProviderId,
    string? Name,
    string? BaseUrl,
    string? ApiKey,
    string? ChatModelId,
    string? ChatModelProtocol,
    string? MemoryModelId,
    string? MemoryModelProtocol
);

public sealed record BootstrapDefaultsRequest(
    string? WorkspaceName,
    string? AgentName
);

public sealed record BootstrapCompleteResponse(
    string Status,
    string CurrentAuthority,
    string Token,
    string? ProviderId,
    string? ChatModelId,
    string? MemoryModelId,
    string WorkspaceId,
    BootstrapHealthSummary Health
);

public sealed record BootstrapHealthSummary(
    bool Database,
    bool Admin,
    bool Provider,
    bool Workspace,
    IReadOnlyList<string> Warnings
);

internal sealed record BootstrapProviderResult(
    string? ProviderId,
    string? ChatModelId,
    string? MemoryModelId,
    bool Configured,
    IReadOnlyList<string> Warnings
);
