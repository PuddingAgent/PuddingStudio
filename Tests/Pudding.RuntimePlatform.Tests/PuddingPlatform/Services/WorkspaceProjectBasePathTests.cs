using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingFullTextIndex.Contracts;
using PuddingRetrieval;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingRuntime.Services;
using PuddingWorkspace.Contracts;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed partial class WorkspaceProjectBasePathTests
{
    private string _tempRoot = null!;
    private string _dataRoot = null!;
    private string _projectsRoot = null!;
    private PuddingDataPaths _dataPaths = null!;
    private WorkspacePathValidator _validator = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pudding-ws-basepath-{Guid.NewGuid():N}");
        _dataRoot = Path.Combine(_tempRoot, "pudding-data");
        _projectsRoot = Path.Combine(_tempRoot, "user-projects");
        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(Path.Combine(_dataRoot, "config"));
        Directory.CreateDirectory(Path.Combine(_dataRoot, "databases"));
        Directory.CreateDirectory(Path.Combine(_dataRoot, "workspaces", "default"));
        Directory.CreateDirectory(_projectsRoot);

        _dataPaths = PuddingDataPaths.FromRoot(_dataRoot);
        _validator = new WorkspacePathValidator(_dataPaths);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (string.IsNullOrWhiteSpace(_tempRoot) || !Directory.Exists(_tempRoot))
            return;

        // 先移除可能创建的测试 Junction，避免递归删时出现异常
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_tempRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(dir, recursive: false);
                }
                catch
                {
                    // best effort
                }
            }

            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // best effort temp cleanup
        }
    }

    // ─── 1. Schema Bootstrapper 幂等补列 ─────────────────────────────────────

    [TestMethod]
    public async Task WorkspaceSchemaBootstrapper_AddsMissingProjectBasePathColumn_Idempotently()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        // 模拟存量数据库：Workspaces 表不含 ProjectBasePath 列
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE "Teams" (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "TeamId" TEXT NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Description" TEXT NULL,
                    "IsEnabled" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                CREATE TABLE "Workspaces" (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "WorkspaceId" TEXT NOT NULL,
                    "Slug" TEXT NOT NULL,
                    "TeamEntityId" INTEGER NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Description" TEXT NULL,
                    "UserProfile" TEXT NULL,
                    "TeamAccessPolicy" INTEGER NOT NULL,
                    "CompanyAccessPolicy" INTEGER NOT NULL,
                    "IsEnabled" INTEGER NOT NULL,
                    "IsFrozen" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                INSERT INTO "Teams" ("Id","TeamId","Name","IsEnabled","CreatedAt","UpdatedAt")
                VALUES (1, 'platform-team', '平台团队', 1, '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00');
                INSERT INTO "Workspaces" ("Id","WorkspaceId","Slug","TeamEntityId","Name","TeamAccessPolicy","CompanyAccessPolicy","IsEnabled","IsFrozen","CreatedAt","UpdatedAt")
                VALUES (1, 'default', 'default', 1, '默认工作区', 2, 1, 1, 0, '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await using var db = CreateDbContext(connection);

        // 连续调用两次，验证幂等且不抛异常
        await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(db);
        await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(db);

        var defaultWs = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        Assert.IsNull(defaultWs.ProjectBasePath);
        Assert.IsFalse(defaultWs.CompanySharingEnabled);
        Assert.AreEqual(WorkspaceAccessPolicy.ReadOnly, defaultWs.CompanyAccessPolicy);

        var projectDir = Path.Combine(_projectsRoot, "migrated-app");
        Directory.CreateDirectory(projectDir);
        defaultWs.ProjectBasePath = projectDir;
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var reloaded = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        Assert.AreEqual(projectDir, reloaded.ProjectBasePath);
    }

    // ─── 2. WorkspacePathValidator 安全规则 ─────────────────────────────────

    [TestMethod]
    public void PathValidator_RejectsRelative_DriveRoot_SystemDir_DataDir_Unc_And_File()
    {
        // 空值合法并规整为 null
        var emptyResult = _validator.ValidateDirectory("   ");
        Assert.IsTrue(emptyResult.IsValid);
        Assert.IsNull(emptyResult.NormalizedPath);

        // 相对路径拒绝
        var relative = _validator.ValidateDirectory(@"relative\project");
        Assert.IsFalse(relative.IsValid);
        Assert.AreEqual("not_absolute_path", relative.ErrorCode);

        // 盘符根拒绝
        var driveRoot = Path.GetPathRoot(_projectsRoot)!;
        var rootResult = _validator.ValidateDirectory(driveRoot);
        Assert.IsFalse(rootResult.IsValid);
        Assert.AreEqual("drive_root_forbidden", rootResult.ErrorCode);

        // UNC 与设备路径拒绝
        var uncResult = _validator.ValidateDirectory(@"\\server\share\project");
        Assert.IsFalse(uncResult.IsValid);
        Assert.AreEqual("unc_or_device_path_forbidden", uncResult.ErrorCode);

        var deviceResult = _validator.ValidateDirectory(@"\\?\C:\Temp\project");
        Assert.IsFalse(deviceResult.IsValid);
        Assert.AreEqual("unc_or_device_path_forbidden", deviceResult.ErrorCode);

        // 系统目录拒绝
        var sysDir = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            : "/etc";
        var sysResult = _validator.ValidateDirectory(sysDir);
        Assert.IsFalse(sysResult.IsValid);
        Assert.AreEqual("system_directory_forbidden", sysResult.ErrorCode);

        var sysChildResult = _validator.ValidateDirectory(Path.Combine(sysDir, "SubFolder"));
        Assert.IsFalse(sysChildResult.IsValid);
        Assert.AreEqual("system_directory_forbidden", sysChildResult.ErrorCode);

        // Pudding 数据目录及其内部拒绝
        var dataRootResult = _validator.ValidateDirectory(_dataRoot);
        Assert.IsFalse(dataRootResult.IsValid);
        Assert.AreEqual("data_directory_forbidden", dataRootResult.ErrorCode);

        var dataConfigResult = _validator.ValidateDirectory(Path.Combine(_dataRoot, "config"));
        Assert.IsFalse(dataConfigResult.IsValid);
        Assert.AreEqual("data_directory_forbidden", dataConfigResult.ErrorCode);

        var dataWsResult = _validator.ValidateDirectory(_dataPaths.WorkspaceRoot("default"));
        Assert.IsFalse(dataWsResult.IsValid);
        Assert.AreEqual("data_directory_forbidden", dataWsResult.ErrorCode);

        // 文件路径拒绝
        var filePath = Path.Combine(_projectsRoot, "not-a-dir.txt");
        File.WriteAllText(filePath, "hello");
        var fileResult = _validator.ValidateDirectory(filePath);
        Assert.IsFalse(fileResult.IsValid);
        Assert.AreEqual("path_is_file", fileResult.ErrorCode);
    }

    [TestMethod]
    public void PathValidator_RejectsSymlinkOrJunctionEscapeIntoForbiddenDirectory()
    {
        var linkPath = Path.Combine(_projectsRoot, "escape-to-data");
        var targetForbidden = Path.Combine(_dataRoot, "config");

        CreateDirectoryLinkOrJunction(linkPath, targetForbidden);

        var directLinkResult = _validator.ValidateDirectory(linkPath);
        Assert.IsFalse(directLinkResult.IsValid, "指向受限目录的软链/Junction 必须被拦截");
        Assert.AreEqual("symlink_escape_forbidden", directLinkResult.ErrorCode);

        var nestedUnderLink = Path.Combine(linkPath, "nested");
        var nestedResult = _validator.ValidateDirectory(nestedUnderLink, createDirectoryIfMissing: true);
        Assert.IsFalse(nestedResult.IsValid, "通过软链/Junction 进入受限目录的子路径必须被拦截");
        Assert.AreEqual("symlink_escape_forbidden", nestedResult.ErrorCode);
        Assert.IsFalse(Directory.Exists(Path.Combine(targetForbidden, "nested")), "被拦截后不得创建目标目录");
    }

    [TestMethod]
    public void PathValidator_SupportsCreateDirectoryIfMissing_OnlyWhenParentExists()
    {
        var newProjectDir = Path.Combine(_projectsRoot, "brand-new-app");

        var missingCheck = _validator.ValidateDirectory(newProjectDir, createDirectoryIfMissing: false);
        Assert.IsFalse(missingCheck.IsValid);
        Assert.AreEqual("directory_not_found", missingCheck.ErrorCode);
        Assert.IsTrue(missingCheck.CanCreate);
        Assert.IsFalse(Directory.Exists(newProjectDir));

        var createdCheck = _validator.ValidateDirectory(newProjectDir, createDirectoryIfMissing: true);
        Assert.IsTrue(createdCheck.IsValid);
        Assert.IsTrue(createdCheck.Created);
        Assert.IsTrue(createdCheck.Exists);
        Assert.IsTrue(createdCheck.IsWritable);
        Assert.IsTrue(Directory.Exists(newProjectDir));

        // 父目录不存在时，即使 createDirectoryIfMissing=true 也不得静默建多层目录
        var missingParentDir = Path.Combine(_projectsRoot, "missing-parent", "child");
        var missingParentCheck = _validator.ValidateDirectory(missingParentDir, createDirectoryIfMissing: true);
        Assert.IsFalse(missingParentCheck.IsValid);
        Assert.AreEqual("parent_directory_not_found", missingParentCheck.ErrorCode);
        Assert.IsFalse(Directory.Exists(missingParentDir));
    }

    // ─── 3. CRUD + 权限门控 + 缓存 + 反向删除保护 ───────────────────────────

    [TestMethod]
    public async Task WorkspaceAndTeamControllers_EnforceAdminAuthorizationGate()
    {
        // 验证 Controller Action 元数据具备 [Authorize(Roles = "admin")]
        AssertHasAdminRoleAttribute(typeof(WorkspaceApiController), nameof(WorkspaceApiController.Create));
        Assert.AreEqual(WorkspaceAccessPolicy.Manage, typeof(WorkspaceApiController)
            .GetMethod(nameof(WorkspaceApiController.Update))!.GetCustomAttribute<RequireWorkspaceAccessAttribute>()!.Level);
        AssertHasAdminRoleAttribute(typeof(WorkspaceApiController), nameof(WorkspaceApiController.Delete));
        AssertHasAdminRoleAttribute(typeof(TeamApiController), nameof(TeamApiController.CreateWorkspace));
        AssertHasAdminRoleAttribute(typeof(TeamApiController), nameof(TeamApiController.UpdateWorkspace));
        AssertHasAdminRoleAttribute(typeof(TeamApiController), nameof(TeamApiController.DeleteWorkspace));

        var fsAttr = typeof(FileSystemBrowseApiController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.IsNotNull(fsAttr);
        Assert.AreEqual("admin", fsAttr.Roles);
        Assert.AreEqual(JwtBearerDefaults.AuthenticationScheme, fsAttr.AuthenticationSchemes);

        // 验证非管理员运行时调用返回 403 Forbid
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var cache = new WorkspaceProjectRootCache();

        var wsController = new WorkspaceApiController(db, _validator, cache, _dataPaths);
        SetUser(wsController, role: "user");

        var teamController = new TeamApiController(db, _validator, cache, _dataPaths);
        SetUser(teamController, role: "user");

        var fsController = new FileSystemBrowseApiController(db, _validator);
        SetUser(fsController, role: "user");

        var projectDir = Path.Combine(_projectsRoot, "non-admin-attempt");
        Directory.CreateDirectory(projectDir);

        var createRes = await wsController.Create(new CreateWorkspaceRequest(
            "ws-unauth", "platform-team", "Unauth", null, "Write", "None", null, projectDir), default);
        Assert.IsInstanceOfType<ForbidResult>(createRes.Result);

        var teamCreateRes = await teamController.CreateWorkspace("platform-team", new CreateWorkspaceRequest(
            "ws-unauth-2", "platform-team", "Unauth2", null, "Write", "None", null, projectDir), default);
        Assert.IsInstanceOfType<ForbidResult>(teamCreateRes.Result);

        var browseRes = fsController.ListDirectories(_projectsRoot);
        Assert.IsInstanceOfType<ForbidResult>(browseRes.Result);

        var validateRes = await fsController.ValidateDirectory(new ValidateDirectoryRequest(projectDir), default);
        Assert.IsInstanceOfType<ForbidResult>(validateRes.Result);
    }

    [TestMethod]
    public async Task DeletingWorkspace_ViaBothControllers_NeverDeletesUserProjectDirectory()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var cache = new WorkspaceProjectRootCache();

        var wsController = new WorkspaceApiController(db, _validator, cache, _dataPaths);
        SetUser(wsController, role: "admin");

        var teamController = new TeamApiController(db, _validator, cache, _dataPaths);
        SetUser(teamController, role: "admin");

        // 准备两个含真实源码文件的用户项目目录
        var projectA = Path.Combine(_projectsRoot, "repo-a");
        var projectB = Path.Combine(_projectsRoot, "repo-b");
        Directory.CreateDirectory(Path.Combine(projectA, "src"));
        Directory.CreateDirectory(Path.Combine(projectB, "src"));
        var fileA = Path.Combine(projectA, "src", "Program.cs");
        var fileB = Path.Combine(projectB, "src", "Main.cs");
        await File.WriteAllTextAsync(fileA, "// critical user code A");
        await File.WriteAllTextAsync(fileB, "// critical user code B");

        // 通过 WorkspaceApiController 创建并绑定 projectA
        var createdA = await wsController.Create(new CreateWorkspaceRequest(
            "ws-repo-a", "platform-team", "Repo A", "desc", "Write", "None", null, projectA), default);
        var createdAResult = createdA.Result as CreatedAtActionResult;
        Assert.IsNotNull(createdAResult);
        var dtoA = (WorkspaceWithPermDto)createdAResult.Value!;
        Assert.AreEqual(projectA, dtoA.ProjectBasePath);
        Assert.AreEqual(projectA, dtoA.EffectiveWorkspaceRoot);
        Assert.IsTrue(cache.TryGet("ws-repo-a", out var cachedA));
        Assert.AreEqual(projectA, cachedA);

        // 通过 TeamApiController 创建并绑定 projectB
        var createdB = await teamController.CreateWorkspace("platform-team", new CreateWorkspaceRequest(
            "ws-repo-b", "platform-team", "Repo B", "desc", "Write", "None", null, projectB), default);
        var createdBResult = createdB.Result as CreatedAtActionResult;
        Assert.IsNotNull(createdBResult);
        var dtoB = (WorkspaceWithPermDto)createdBResult.Value!;
        Assert.AreEqual(projectB, dtoB.ProjectBasePath);
        Assert.IsTrue(cache.TryGet("ws-repo-b", out var cachedB));
        Assert.AreEqual(projectB, cachedB);

        // 反向断言：删除两个工作区后，数据库与缓存条目移除，但用户项目目录与源码文件必须完好无损！
        var delA = await wsController.Delete("ws-repo-a", default);
        Assert.IsInstanceOfType<NoContentResult>(delA);

        var delB = await teamController.DeleteWorkspace("ws-repo-b", default);
        Assert.IsInstanceOfType<NoContentResult>(delB);

        Assert.IsFalse(await db.Workspaces.AnyAsync(w => w.WorkspaceId == "ws-repo-a" || w.WorkspaceId == "ws-repo-b"));
        Assert.IsFalse(cache.TryGet("ws-repo-a", out _));
        Assert.IsFalse(cache.TryGet("ws-repo-b", out _));

        Assert.IsTrue(Directory.Exists(projectA), "删除工作区绝不能删除用户项目目录 A");
        Assert.IsTrue(File.Exists(fileA), "删除工作区绝不能删除用户项目源码文件 A");
        Assert.AreEqual("// critical user code A", await File.ReadAllTextAsync(fileA));

        Assert.IsTrue(Directory.Exists(projectB), "删除工作区绝不能删除用户项目目录 B");
        Assert.IsTrue(File.Exists(fileB), "删除工作区绝不能删除用户项目源码文件 B");
        Assert.AreEqual("// critical user code B", await File.ReadAllTextAsync(fileB));
    }

    [TestMethod]
    public async Task WorkspaceAndTeamControllers_UpdateProjectBasePath_SyncsCacheAndRepository()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var cache = new WorkspaceProjectRootCache();

        var wsController = new WorkspaceApiController(db, _validator, cache, _dataPaths);
        SetUser(wsController, role: "admin");
        var teamController = new TeamApiController(db, _validator, cache, _dataPaths);
        SetUser(teamController, role: "admin");

        var projectDir = Path.Combine(_projectsRoot, "updated-repo");
        Directory.CreateDirectory(projectDir);

        // 绑定到 default 工作区
        var updateRes = await wsController.Update("default", new UpdateWorkspaceRequest(
            "默认工作区", "desc", "Write", "ReadOnly", true, null, projectDir), default);
        var ok = updateRes.Result as OkObjectResult;
        Assert.IsNotNull(ok);
        var dto = (WorkspaceWithPermDto)ok.Value!;
        Assert.AreEqual(projectDir, dto.ProjectBasePath);
        Assert.AreEqual(projectDir, dto.EffectiveWorkspaceRoot);

        // 验证 Repository 同步映射 ProjectBasePath
        var repo = new WorkspaceRepository(db);
        var row = await repo.FindByIdAsync("default");
        Assert.IsNotNull(row);
        Assert.AreEqual(projectDir, row.ProjectBasePath);

        // 验证 TeamApiController 清空 ProjectBasePath 后回退到默认托管目录
        var clearRes = await teamController.UpdateWorkspace("default", new UpdateWorkspaceRequest(
            "默认工作区", "desc", "Write", "ReadOnly", true, null, null), default);
        var clearOk = clearRes.Result as OkObjectResult;
        Assert.IsNotNull(clearOk);
        var clearedDto = (WorkspaceWithPermDto)clearOk.Value!;
        Assert.IsNull(clearedDto.ProjectBasePath);
        Assert.AreEqual(_dataPaths.WorkspaceRoot("default"), clearedDto.EffectiveWorkspaceRoot);
        Assert.IsTrue(cache.TryGet("default", out var cachedCleared));
        Assert.IsNull(cachedCleared);
    }

    // ─── 4. 目录浏览与校验 API ───────────────────────────────────────────────

    [TestMethod]
    public async Task FileSystemBrowseApi_ListsSubdirectories_ExcludesFilesAndForbidden_AndValidatesBindings()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var cache = new WorkspaceProjectRootCache();

        var gitRepoDir = Path.Combine(_projectsRoot, "alpha-repo");
        Directory.CreateDirectory(Path.Combine(gitRepoDir, ".git"));
        Directory.CreateDirectory(Path.Combine(_projectsRoot, "beta-dir", "child"));
        await File.WriteAllTextAsync(Path.Combine(_projectsRoot, "secret.txt"), "do not list files");

        var wsController = new WorkspaceApiController(db, _validator, cache, _dataPaths);
        SetUser(wsController, role: "admin");
        await wsController.Update("default", new UpdateWorkspaceRequest(
            "默认工作区", null, "Write", "ReadOnly", true, null, gitRepoDir), default);

        var fsController = new FileSystemBrowseApiController(db, _validator);
        SetUser(fsController, role: "admin");

        // 1) 无 path 参数返回盘符/快捷入口
        var rootBrowse = fsController.ListDirectories(null);
        var rootOk = rootBrowse.Result as OkObjectResult;
        Assert.IsNotNull(rootOk);
        var rootPayload = (BrowseDirectoriesResponse)rootOk.Value!;
        Assert.IsNull(rootPayload.CurrentPath);
        Assert.IsTrue(rootPayload.Shortcuts.Count > 0);

        // 2) 浏览用户目录：只列目录（不含 secret.txt），正确标记 Git 仓库与子节点
        var browseRes = fsController.ListDirectories(_projectsRoot);
        var browseOk = browseRes.Result as OkObjectResult;
        Assert.IsNotNull(browseOk);
        var browsePayload = (BrowseDirectoriesResponse)browseOk.Value!;
        Assert.AreEqual(_projectsRoot, browsePayload.CurrentPath);
        Assert.AreEqual(2, browsePayload.Directories.Count);
        var alpha = browsePayload.Directories.Single(d => d.Name == "alpha-repo");
        Assert.IsTrue(alpha.IsGitRepo);
        var beta = browsePayload.Directories.Single(d => d.Name == "beta-dir");
        Assert.IsFalse(beta.IsGitRepo);
        Assert.IsTrue(beta.HasChildren);

        // 3) 浏览数据目录内部被拒绝
        var forbiddenBrowse = fsController.ListDirectories(_dataRoot);
        Assert.IsInstanceOfType<BadRequestObjectResult>(forbiddenBrowse.Result);

        // 4) validate-directory 返回已有绑定提醒，且 ExcludeWorkspaceId 过滤自身
        var valRes = await fsController.ValidateDirectory(new ValidateDirectoryRequest(gitRepoDir), default);
        var valPayload = (ValidateDirectoryResponse)((OkObjectResult)valRes.Result!).Value!;
        Assert.IsTrue(valPayload.IsValid);
        Assert.IsTrue(valPayload.IsGitRepo);
        CollectionAssert.Contains(valPayload.BoundWorkspaceIds, "default");

        var valSelfRes = await fsController.ValidateDirectory(
            new ValidateDirectoryRequest(gitRepoDir, ExcludeWorkspaceId: "default"), default);
        var valSelfPayload = (ValidateDirectoryResponse)((OkObjectResult)valSelfRes.Result!).Value!;
        Assert.AreEqual(0, valSelfPayload.BoundWorkspaceIds.Count);

        // 5) validate-directory 支持 createDirectoryIfMissing
        var autoCreateTarget = Path.Combine(_projectsRoot, "auto-created-via-api");
        var createValRes = await fsController.ValidateDirectory(
            new ValidateDirectoryRequest(autoCreateTarget, CreateDirectoryIfMissing: true), default);
        var createValPayload = (ValidateDirectoryResponse)((OkObjectResult)createValRes.Result!).Value!;
        Assert.IsTrue(createValPayload.IsValid);
        Assert.IsTrue(createValPayload.Created);
        Assert.IsTrue(Directory.Exists(autoCreateTarget));
    }

    // ─── 5. DefaultExecutionEnvironmentProvider 与解析器接线 ─────────────────

    [TestMethod]
    public void DefaultExecutionEnvironmentProvider_UsesProjectRootResolver_WithoutMutatingPuddingDataPaths()
    {
        var cache = new WorkspaceProjectRootCache();
        var resolver = new WorkspaceProjectRootResolver(_dataPaths, cache);
        var provider = new DefaultExecutionEnvironmentProvider(
            new StartupEnvironmentInfo(_dataPaths),
            _dataPaths,
            resolver);

        var customRepo = Path.Combine(_projectsRoot, "my-service");
        Directory.CreateDirectory(customRepo);

        // 未配置时回退到 PuddingDataPaths.WorkspaceRoot(wsId)
        Assert.AreEqual(_dataPaths.WorkspaceRoot("default"), provider.GetWorkspaceRoot("default"));
        Assert.AreEqual(_dataPaths.WorkspaceRoot("ws-custom"), provider.GetWorkspaceRoot("ws-custom"));

        // 配置 ProjectBasePath 后，执行环境返回 ProjectBasePath，但 PuddingDataPaths.WorkspaceRoot 保持不动！
        cache.Set("ws-custom", customRepo);
        Assert.AreEqual(customRepo, provider.GetWorkspaceRoot("ws-custom"));
        Assert.AreEqual(
            Path.Combine(_dataRoot, "workspaces", "ws-custom"),
            _dataPaths.WorkspaceRoot("ws-custom"),
            "PuddingDataPaths.WorkspaceRoot(wsId) 严禁被覆写");

        // 清空配置后立即恢复回退
        cache.Set("ws-custom", null);
        Assert.AreEqual(_dataPaths.WorkspaceRoot("ws-custom"), provider.GetWorkspaceRoot("ws-custom"));
    }

    [TestMethod]
    public async Task ProjectBasePath_FullTextScopeFollowsEditsAndClearWithoutMixingWorkspaces()
    {
        var cache = new WorkspaceProjectRootCache();
        var directories = new WorkspaceRootScopeDirectories(new DefaultExecutionEnvironmentProvider(
            new StartupEnvironmentInfo(_dataPaths), _dataPaths, new WorkspaceProjectRootResolver(_dataPaths, cache)));
        var project = Path.Combine(_projectsRoot, "first");
        cache.Set("studio", project);
        Assert.AreEqual(project, directories.Resolve("studio").Single());
        Assert.AreEqual(_dataPaths.WorkspaceRoot("other"), directories.Resolve("other").Single());
        var next = Path.Combine(_projectsRoot, "second");
        cache.Set("studio", next);
        Assert.AreEqual(next, directories.Resolve("studio").Single());
        // A miss on the new project must never fall back to probing the previous index.
        var engine = new Mock<IFullTextSearchEngine>(MockBehavior.Strict);
        engine.Setup(e => e.HasIndex(next)).Returns(false);
        var source = new FullTextRetrievalTextSource(engine.Object, directories);
        await Assert.ThrowsAsync<RetrievalTextSourceUnavailableException>(() =>
            source.SearchAsync("studio", "query", 10, CancellationToken.None));
        engine.Verify(e => e.HasIndex(next), Times.Once);
        engine.VerifyNoOtherCalls();
        cache.Set("studio", null);
        Assert.AreEqual(_dataPaths.WorkspaceRoot("studio"), directories.Resolve("studio").Single());
        Assert.IsEmpty(directories.Resolve(" "));
    }

    [TestMethod]
    public void DocumentPreview_UsesLegacyRootOnlyWhenProjectIsUnset()
    {
        var legacy = Directory.CreateDirectory(Path.Combine(_tempRoot, "legacy")).FullName;
        string? Resolve(string? project) =>
            DocumentPreviewPathPolicy.ResolveWorkspaceRoot(project, _validator, () => legacy);

        Assert.AreEqual(legacy, Resolve(null));
        Assert.AreEqual(legacy, Resolve("  "));
        Assert.AreEqual(_projectsRoot, Resolve(_projectsRoot));
        Assert.IsNull(Resolve("relative"));
        Assert.IsNull(Resolve(_dataRoot));
        Assert.IsNull(Resolve(Path.GetPathRoot(_projectsRoot)));
        Assert.IsNull(Resolve(Path.Combine(_projectsRoot, "gone")));
    }

    [TestMethod]
    public async Task DocumentPreview_ReadsOnlyTheCurrentWorkspaceProject_AndReflectsChanges()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        var controller = new WorkspaceFileApiController(db, NullLogger<WorkspaceFileApiController>.Instance, _validator);

        foreach (var name in new[] { "first", "second" })
        {
            workspace.ProjectBasePath = Path.Combine(_projectsRoot, name);
            var docs = Directory.CreateDirectory(Path.Combine(workspace.ProjectBasePath, "Docs"));
            await File.WriteAllTextAsync(Path.Combine(docs.FullName, "说明.md"), name);
            await db.SaveChangesAsync();

            var response = await controller.GetContent("default", @"Docs\说明.md", default) as OkObjectResult;
            Assert.IsNotNull(response);
            var body = JsonSerializer.SerializeToElement(response.Value);
            Assert.AreEqual("Docs/说明.md", body.GetProperty("path").GetString());
            Assert.AreEqual("说明.md", body.GetProperty("name").GetString());
            Assert.AreEqual(name, body.GetProperty("content").GetString());
        }

        Assert.IsInstanceOfType<NotFoundObjectResult>(await controller.GetContent("unknown", "Docs/说明.md", default));
        workspace.ProjectBasePath = Path.Combine(_projectsRoot, "missing");
        await db.SaveChangesAsync();
        var failure = await controller.GetContent("default", "README.md", default) as ObjectResult;
        Assert.AreEqual(503, failure?.StatusCode);
        Assert.IsFalse(Directory.Exists(workspace.ProjectBasePath));
    }

    [TestMethod]
    public async Task DeliverablePreview_ApiUsesWorkspaceRecordAndMapsErrors()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var controller = new WorkspaceFileApiController(db, NullLogger<WorkspaceFileApiController>.Instance, _validator);
        var file = Path.Combine(_dataPaths.WorkspaceRoot("default"), "hello.cs");
        await File.WriteAllTextAsync(file, "class Hello {}");
        var result = await controller.Preview("default", file, _dataPaths, default) as OkObjectResult;
        Assert.IsNotNull(result);
        var body = JsonSerializer.SerializeToElement(result.Value);
        Assert.AreEqual("code", body.GetProperty("kind").GetString());
        Assert.AreEqual("csharp", body.GetProperty("language").GetString());
        Assert.AreEqual("class Hello {}", body.GetProperty("content").GetString());
        Assert.IsInstanceOfType<NotFoundResult>(await controller.Preview("unknown", file, _dataPaths, default));
        await File.WriteAllBytesAsync(Path.Combine(_dataPaths.WorkspaceRoot("default"), "bad.exe"), [0, 1, 2]);
        foreach (var (path, status) in new[] { ("../hello.cs", 400), ("missing.txt", 404), ("bad.exe", 415) })
        {
            var failure = await controller.Preview("default", path, _dataPaths, default) as ObjectResult;
            Assert.AreEqual(status, failure?.StatusCode);
        }
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        workspace.ProjectBasePath = _projectsRoot;
        await db.SaveChangesAsync();
        // 显式配置项目后仍可按绝对路径打开本工作区的普通文件，文档接口仍只接受相对路径。
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Preview("default", file, _dataPaths, default));
        Assert.AreEqual(400, (await controller.GetContent("default", file, default) as ObjectResult)?.StatusCode);
    }

    [TestMethod]
    public async Task DeliverablePreview_ExplicitProjectDoesNotFallBackForRelativePaths()
    {
        var root = _dataPaths.WorkspaceRoot("default");
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        var note = Path.Combine(root, "notes", "计划 v2.md");
        await File.WriteAllTextAsync(note, "# 计划");
        await File.WriteAllTextAsync(Path.Combine(_projectsRoot, "demo.ts"), "const n = 1;");
        foreach (var input in new[] { note, @"notes\计划 v2.md", "./notes/计划 v2.md" })
        {
            var md = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null, input, default);
            Assert.AreEqual("markdown", md.Kind, md.Message);
            Assert.AreEqual("# 计划", md.Content);
        }
        var code = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", _projectsRoot, "demo.ts", default);
        Assert.AreEqual("typescript", code.Language);
        Assert.AreEqual("const n = 1;", code.Content);
        var missing = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", _projectsRoot, "notes/计划 v2.md", default);
        Assert.AreEqual(DocumentPreviewErrorCodes.NotFound, missing.ErrorCode);
        var invalidRoot = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default",
            Path.Combine(_projectsRoot, "missing"), note, default);
        Assert.AreEqual(DocumentPreviewErrorCodes.RootUnavailable, invalidRoot.ErrorCode);
    }

    [TestMethod]
    public async Task DeliverablePreview_DefaultPrefersProjectAndSupportsFrontendAndManagedFiles()
    {
        var managed = _dataPaths.WorkspaceRoot("default");
        var pages = Directory.CreateDirectory(Path.Combine(_projectsRoot, "Source", "PuddingPlatformAdmin", "src", "pages"));
        await File.WriteAllTextAsync(Path.Combine(pages.FullName, "deliverable-preview.tsx"), "frontend");
        var dock = Path.Combine(pages.FullName, "SubAgentActivityDock.tsx");
        await File.WriteAllTextAsync(dock, "dock");
        await File.WriteAllTextAsync(Path.Combine(managed, "shared.md"), "managed");
        await File.WriteAllTextAsync(Path.Combine(_projectsRoot, "shared.md"), "project");
        await File.WriteAllTextAsync(Path.Combine(managed, "only.md"), "managed only");

        Task<DeliverablePreviewResult> Preview(string file, string? project = null) =>
            DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", project, file, default, () => _projectsRoot);

        Assert.AreEqual("project", (await Preview("shared.md")).Content);
        Assert.AreEqual("managed only", (await Preview("only.md")).Content);
        Assert.AreEqual("managed", (await Preview(Path.Combine(managed, "shared.md"))).Content);
        Assert.AreEqual("frontend", (await Preview("src/pages/deliverable-preview.tsx")).Content);
        Assert.AreEqual("dock", (await Preview(@"Source\PuddingPlatformAdmin\src\pages\SubAgentActivityDock.tsx")).Content);
        Assert.AreEqual("dock", (await Preview(dock.Replace('\\', '/'))).Content);
        Assert.AreEqual(DocumentPreviewErrorCodes.NotFound, (await Preview("SubAgentActivityDock.tsx")).ErrorCode);
        var direct = Directory.CreateDirectory(Path.Combine(_projectsRoot, "src", "pages"));
        await File.WriteAllTextAsync(Path.Combine(direct.FullName, "deliverable-preview.tsx"), "direct");
        Assert.AreEqual("direct", (await Preview("src/pages/deliverable-preview.tsx")).Content);

        var other = Directory.CreateDirectory(Path.Combine(_tempRoot, "other-project")).FullName;
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, (await Preview(dock, other)).ErrorCode);
        Assert.AreEqual(DocumentPreviewErrorCodes.NotFound, (await Preview("shared.md", other)).ErrorCode);
        Directory.CreateDirectory(_dataPaths.WorkspaceRoot("other"));
        var isolated = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "other", null, dock,
            default, () => _projectsRoot);
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, isolated.ErrorCode);
    }

    [TestMethod]
    public async Task DeliverablePreview_RequiresMatchingWorktreeRegistrationAndRejectsEscapes()
    {
        var registry = Directory.CreateDirectory(Path.Combine(_projectsRoot, ".git", "worktrees", "ui")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(_tempRoot, "project-worktrees", "ui")).FullName;
        var artifact = Directory.CreateDirectory(Path.Combine(worktree, ".work", "ui", "run")).FullName;
        var file = Path.Combine(artifact, "wide.png").Replace('\\', '/');
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aMGsAAAAASUVORK5CYII=";
        await File.WriteAllBytesAsync(file, Convert.FromBase64String(png));
        Task<DeliverablePreviewResult> Preview(string path) =>
            DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null, path, default, () => _projectsRoot);

        var marker = Path.Combine(worktree, ".git");
        var pointer = Path.Combine(registry, "gitdir");
        await File.WriteAllTextAsync(marker, "gitdir: " + registry.Replace('\\', '/') + "\n");
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, (await Preview(file)).ErrorCode);
        await File.WriteAllTextAsync(pointer, marker.Replace('\\', '/') + "\n");
        Assert.AreEqual("data:image/png;base64," + png, (await Preview(file)).Content);
        Assert.AreEqual("image", (await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default",
            _projectsRoot, file, default)).Kind);
        var sibling = Directory.CreateDirectory(worktree + "-other").FullName;
        await File.WriteAllTextAsync(Path.Combine(sibling, "outside.txt"), "outside");
        CreateDirectoryLinkOrJunction(Path.Combine(artifact, "link"), sibling);
        Assert.AreEqual(DocumentPreviewErrorCodes.NotFound,
            (await Preview(Path.Combine(artifact, "link", "outside.txt"))).ErrorCode);
        foreach (var path in new[] { Path.Combine(sibling, "outside.txt"), worktree + "/../ui-other/outside.txt",
                     artifact + "/../run/wide.png", worktree + "/.git/config.txt", artifact + "/.hidden/private.md",
                     worktree + "/.work/NUL.txt", file + ":alt.txt", _projectsRoot + "/.git/worktrees/ui/gitdir" })
            Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, (await Preview(path)).ErrorCode, path);
        Assert.AreEqual(DocumentPreviewErrorCodes.NotFound, (await Preview(artifact + "/x.exe")).ErrorCode);
        await File.WriteAllBytesAsync(Path.Combine(artifact, "x.exe"), [0, 1, 2]);
        Assert.AreEqual(DocumentPreviewErrorCodes.UnsupportedType, (await Preview(artifact + "/x.exe")).ErrorCode);
        await File.WriteAllTextAsync(marker, "gitdir: " + registry + "-other");
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, (await Preview(file)).ErrorCode);

        // 即使登记和回指一致，也不能开放另一工作区的托管根。
        var other = Directory.CreateDirectory(_dataPaths.WorkspaceRoot("other")).FullName;
        var otherFile = Path.Combine(other, "private.txt");
        await File.WriteAllTextAsync(otherFile, "private");
        await File.WriteAllTextAsync(Path.Combine(other, ".git"), "gitdir: " + registry);
        await File.WriteAllTextAsync(pointer, Path.Combine(other, ".git"));
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, (await Preview(otherFile)).ErrorCode);
    }

    [TestMethod]
    public async Task DeliverablePreview_RefusesForbiddenRootsAndDoesNotRetryBlockedFiles()
    {
        var managed = _dataPaths.WorkspaceRoot("default");
        var outside = Directory.CreateDirectory(Path.Combine(_tempRoot, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "outside");
        CreateDirectoryLinkOrJunction(Path.Combine(_projectsRoot, "notes"), outside);
        Directory.CreateDirectory(Path.Combine(managed, "notes"));
        await File.WriteAllTextAsync(Path.Combine(managed, "notes", "secret.txt"), "managed");
        var blocked = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null,
            "notes/secret.txt", default, () => _projectsRoot);
        Assert.AreEqual(DocumentPreviewErrorCodes.NotFound, blocked.ErrorCode);
        var forbidden = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null,
            Path.Combine(_dataRoot, "config", "secret.txt"), default, () => _dataRoot);
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, forbidden.ErrorCode);
        var privateDir = Directory.CreateDirectory(Path.Combine(managed, "agents", "a")).FullName;
        var privateFile = Path.Combine(privateDir, "private.md");
        await File.WriteAllTextAsync(privateFile, "private");
        var denied = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", _projectsRoot,
            privateFile, default);
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, denied.ErrorCode);
    }

    [TestMethod]
    public async Task DeliverablePreview_RejectsCrossWorkspaceTraversalLinksAndDevices()
    {
        var root = _dataPaths.WorkspaceRoot("default");
        var outside = Directory.CreateDirectory(root + "-other").FullName;
        var secret = Path.Combine(outside, "secret.txt");
        await File.WriteAllTextAsync(secret, "outside");
        CreateDirectoryLinkOrJunction(Path.Combine(root, "link"), outside);
        foreach (var input in new[] { secret, "../default-other/secret.txt", root + "/../default-other/secret.txt",
                     @"..\default-other\secret.txt", "link/secret.txt", @"\\server\share\a.txt", @"\\?\C:\a.txt",
                     "a.txt:b.md", "NUL.txt", "COM1.txt", "C:a.md", ".git/config.txt", "agents/a/runs/a.txt",
                     "a. /b.txt", "a\0.md", "file:///D:/x.md", "/etc/passwd" })
        {
            var rejected = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null, input, default);
            Assert.IsNull(rejected.Content, input);
            Assert.IsTrue(rejected.ErrorCode is DocumentPreviewErrorCodes.InvalidPath or DocumentPreviewErrorCodes.NotFound, input);
        }
        var badId = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "../config", null, "a.txt", default);
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, badId.ErrorCode);
    }

    [TestMethod]
    public async Task DeliverablePreview_RejectsWindowsHardLinksEvenWhenPathLooksLocal()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Path.Combine(_projectsRoot, "outside.txt");
        var alias = Path.Combine(_dataPaths.WorkspaceRoot("default"), "alias.txt");
        await File.WriteAllTextAsync(source, "outside");
        using var process = Process.Start(new ProcessStartInfo("fsutil.exe")
        {
            ArgumentList = { "hardlink", "create", alias, source },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardOutput.ReadToEndAsync());
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var rejected = await Files(db).Download("default", alias, null, null, _dataPaths, default) as ObjectResult;
        Assert.AreEqual(400, rejected?.StatusCode);
        var result = await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null, "alias.txt", default);
        Assert.AreEqual(DocumentPreviewErrorCodes.InvalidPath, result.ErrorCode);
        Assert.IsNull(result.Content);
    }

    [TestMethod]
    public async Task DeliverablePreview_EnforcesTypeSizeAndImageHeader()
    {
        var root = _dataPaths.WorkspaceRoot("default");
        async Task<DeliverablePreviewResult> Preview(string path, byte[] bytes)
        {
            await File.WriteAllBytesAsync(Path.Combine(root, path), bytes);
            return await DeliverablePreview.ReadAsync(_dataPaths, _validator, "default", null, path, default);
        }
        Assert.AreEqual("text", (await Preview("plain.txt", "<em>text</em>"u8.ToArray())).Kind);
        Assert.AreEqual(DocumentPreviewErrorCodes.UnsupportedType, (await Preview("bad.png", "html"u8.ToArray())).ErrorCode);
        Assert.AreEqual(DocumentPreviewErrorCodes.UnsupportedType, (await Preview("bad.svg", "<svg/>"u8.ToArray())).ErrorCode);
        Assert.AreEqual(DocumentPreviewErrorCodes.UnsupportedType, (await Preview("bad.cs", [0, 1, 2])).ErrorCode);
        Assert.AreEqual(DocumentPreviewErrorCodes.UnsupportedType, (await Preview("bad.txt", [0xff])).ErrorCode);
        Assert.AreEqual(DocumentPreviewErrorCodes.TooLarge,
            (await Preview("large.txt", new byte[DocumentPreviewPathPolicy.MaxContentBytes + 1])).ErrorCode);
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aMGsAAAAASUVORK5CYII=";
        var image = await Preview("pixel.png", Convert.FromBase64String(png));
        Assert.AreEqual("image", image.Kind);
        Assert.AreEqual("data:image/png;base64," + png, image.Content);
    }

    [TestMethod]
    public async Task DocumentPreview_RejectsEscapesAndOversizeFiles_WithoutFallingBack()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        workspace.ProjectBasePath = _projectsRoot;
        await db.SaveChangesAsync();
        var controller = new WorkspaceFileApiController(db, NullLogger<WorkspaceFileApiController>.Instance, _validator);
        var outside = Directory.CreateDirectory(Path.Combine(_tempRoot, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "outside");
        CreateDirectoryLinkOrJunction(Path.Combine(_projectsRoot, "link"), outside);
        await File.WriteAllBytesAsync(Path.Combine(_projectsRoot, "large.txt"), new byte[DocumentPreviewPathPolicy.MaxContentBytes + 1]);

        async Task Check(string path, int status, string code)
        {
            var result = await controller.GetContent("default", path, default) as ObjectResult;
            Assert.IsNotNull(result);
            Assert.AreEqual(status, result.StatusCode, path);
            Assert.AreEqual(code, JsonSerializer.SerializeToElement(result.Value).GetProperty("errorCode").GetString());
        }

        await Check("link/secret.txt", 404, DocumentPreviewErrorCodes.NotFound);
        await Check("README.md", 404, DocumentPreviewErrorCodes.NotFound);
        await Check("../outside/secret.txt", 400, DocumentPreviewErrorCodes.InvalidPath);
        await Check(Path.Combine(outside, "secret.txt"), 400, DocumentPreviewErrorCodes.InvalidPath);
        await Check("demo.html", 415, DocumentPreviewErrorCodes.UnsupportedType);
        await Check("large.txt", 413, DocumentPreviewErrorCodes.TooLarge);
    }

    [TestMethod]
    public async Task FileBrowser_RequiresReadAccessAndRejectsProjectLinksAndFallback()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        workspace.ProjectBasePath = _projectsRoot;
        var user = new AppUserEntity { UserId = "reader", Username = "reader", Email = "reader@example.test" };
        var member = new WorkspaceMemberEntity { Workspace = workspace, User = user, AccessLevel = WorkspaceAccessPolicy.None };
        db.WorkspaceMembers.Add(member);
        await db.SaveChangesAsync();
        var factory = new WorkspaceFileBrowserFactory(db, _dataPaths, _validator);
        async Task Denied() => Assert.AreEqual(WorkspaceErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => factory.OpenAsync("default", "reader", default))).Code);
        await Denied();

        var outside = _dataPaths.WorkspaceRoot("default");
        await File.WriteAllTextAsync(Path.Combine(outside, "note.md"), "managed");
        CreateDirectoryLinkOrJunction(Path.Combine(_projectsRoot, "link"), outside);
        await File.WriteAllTextAsync(Path.Combine(_projectsRoot, "visible.cs"), "class C {}");
        member.AccessLevel = WorkspaceAccessPolicy.ReadOnly;
        await db.SaveChangesAsync();
        var browser = await factory.OpenAsync("default", "reader", default);
        var tree = browser.Tree(null, null, null, 0, 20);
        Assert.AreEqual("visible.cs", tree.Items.Single().Name);
        Assert.AreEqual(WorkspaceErrorCodes.NotFound, Assert.ThrowsExactly<WorkspaceException>(
            () => browser.Tree(tree.RootId, "link", null, 0, 20)).Code);
        foreach (var path in new[] { "note.md", "link/note.md" })
            Assert.AreEqual(WorkspaceErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
                () => browser.LinesAsync(tree.RootId, path, 1, 1, null))).Code);

        workspace.ProjectBasePath = Path.Combine(_projectsRoot, "missing");
        await db.SaveChangesAsync();
        Assert.AreEqual(WorkspaceErrorCodes.SourceUnavailable, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => factory.OpenAsync("default", "reader", default))).Code);
        workspace.ProjectBasePath = null;
        await db.SaveChangesAsync();
        var managed = await factory.OpenAsync("default", "reader", default);
        Assert.AreEqual(WorkspaceErrorCodes.VersionConflict, (await Assert.ThrowsExactlyAsync<WorkspaceException>(
            () => managed.LinesAsync(tree.RootId, "note.md", 1, 1, null))).Code);
        member.AccessLevel = WorkspaceAccessPolicy.None;
        await db.SaveChangesAsync();
        await Denied();
    }

    [TestMethod]
    public async Task Download_EnforcesWorkspaceReadAccessBeforeOpeningFiles()
    {
        await using var connection = await CreateInitializedSqliteAsync();
        await using var db = CreateDbContext(connection);
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        workspace.CompanyAccessPolicy = WorkspaceAccessPolicy.None;
        db.AppUsers.Add(new AppUserEntity { UserId = "user-reader", Username = "reader", Email = "reader@example.test" });
        await db.SaveChangesAsync();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var controller = new WorkspaceFileApiController(db, NullLogger<WorkspaceFileApiController>.Instance, _validator);
        SetUser(controller, "reader");
        controller.HttpContext.RequestServices = services;
        controller.HttpContext.Request.Method = HttpMethods.Get;
        var action = new ActionContext(controller.HttpContext, new RouteData(), new ActionDescriptor());
        var filter = typeof(WorkspaceFileApiController).GetCustomAttribute<WorkspaceEvidenceAccessAttribute>();
        Assert.IsNotNull(filter);

        var path = Path.Combine(_dataPaths.WorkspaceRoot("default"), "approved.zip");
        await File.WriteAllBytesAsync(path, [7, 8]);
        async Task<IActionResult?> InvokeDownload()
        {
            var context = new ActionExecutingContext(action, [], new Dictionary<string, object?> { ["workspaceId"] = "default" }, controller);
            IActionResult? download = null;
            await filter.OnActionExecutionAsync(context, async () =>
            {
                download = await controller.Download("default", path, null, "attachment", _dataPaths, default);
                return new ActionExecutedContext(action, [], controller) { Result = download };
            });
            return context.Result ?? download;
        }

        Assert.IsInstanceOfType<NotFoundResult>(await InvokeDownload());
        db.WorkspaceMembers.Add(new() { Workspace = workspace, User = await db.AppUsers.SingleAsync(u => u.UserId == "user-reader"),
            AccessLevel = WorkspaceAccessPolicy.ReadOnly });
        await db.SaveChangesAsync();
        var response = await InvokeDownload() as FileStreamResult;
        Assert.IsNotNull(response);
        await using (var stream = response.FileStream) Assert.AreEqual(7, stream.ReadByte());
        workspace.IsEnabled = false;
        await db.SaveChangesAsync();
        Assert.IsInstanceOfType<NotFoundResult>(await InvokeDownload());
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static PlatformDbContext CreateDbContext(SqliteConnection connection)
        => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options);

    private static async Task<SqliteConnection> CreateInitializedSqliteAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(db);
        return connection;
    }

    private static void SetUser(ControllerBase controller, string role)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, $"user-{role}"),
            new Claim(ClaimTypes.Role, role),
        };
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")),
            },
        };
    }

    private static void AssertHasAdminRoleAttribute(Type controllerType, string methodName)
    {
        var method = controllerType.GetMethod(methodName);
        Assert.IsNotNull(method, $"Method {controllerType.Name}.{methodName} not found");
        var attr = method.GetCustomAttribute<AuthorizeAttribute>();
        Assert.IsNotNull(attr, $"{controllerType.Name}.{methodName} 必须标注 [Authorize(Roles = \"admin\")]");
        Assert.AreEqual("admin", attr.Roles);
    }

    private static void CreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // NTFS Junction 无需管理员提权，且具备 FileAttributes.ReparsePoint 与 LinkTarget
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                var err = proc.StandardError.ReadToEnd();
                throw new InvalidOperationException($"Failed to create junction: {err}");
            }
        }
        else
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }
    }
}
