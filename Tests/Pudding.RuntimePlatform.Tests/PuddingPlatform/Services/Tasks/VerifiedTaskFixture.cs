using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

internal static class VerifiedTaskFixture
{
    internal static async Task<WorkspaceTask> CompleteAsync(IDbContextFactory<PlatformDbContext> factory, string taskId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        await PuddingPlatform.Services.Pipelines.TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(db);
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == taskId);
        task.Status = WorkspaceTaskStatus.Ready;
        await db.SaveChangesAsync();
        var criteria = """[{"id":"A","requirement":"产物存在","kind":"file-evidence"}]""";
        var checks = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","inputFingerprint":"v1","kind":"file-evidence"}]""";
        var reports = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","runnerId":"goal-check-runner","status":"passed","evidenceRefs":["file:report.md"],"inputFingerprint":"v1"}]""";
        var receipt = Guid.NewGuid().ToString("N");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_acceptance_evidence(workspace_id,task_id,task_version,verification_id,criteria_json,checks_json,reports_json)
            VALUES ({task.WorkspaceId},{taskId},{task.Version},{receipt},{criteria},{checks},{reports})
            """);
        var commands = new TaskCommandService(new SqliteWorkspaceTaskStore(factory), factory);
        return await commands.ConcludeAsync(task.WorkspaceId, taskId, task.Version, "owner", false, default, receipt);
    }
}
