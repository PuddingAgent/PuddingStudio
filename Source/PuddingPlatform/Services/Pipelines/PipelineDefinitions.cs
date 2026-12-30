using PuddingCode.Pipelines;
using PuddingPipelineDsl;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineDefinitions(TaskPipelineContext pipeline)
{
    // ─── Definitions & Templates ──────────────────────────────────────────

    internal async Task<IReadOnlyList<TaskPipelineDefinitionRecord>> ListDefinitionsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        var list = await WorkflowPlanStore.ListDefinitionsAsync(conn, workspaceId, ct);
        if (pipeline.Gates?.CurrentValue.Cards.Any(c => c.WorkspaceId == workspaceId && c.Workflow != null) == true)
            list.Add(WorkflowLaunchWrites.Template(workspaceId));

        return list;
    }

    internal Task<TaskPipelineDefinitionRecord> SeedIssueToCommitTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
    {
        var doc = PipelineIntake.WithIssueInputMappings(PipelineBuiltinTemplates.CreateIssueToCommitTemplate(workspaceId));
        return pipeline.DefinitionStore.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = workspaceId,
            Source = PipelineDslJson.Serialize(doc),
            Language = "json",
            Actor = actor
        }, ct);
    }

    internal Task<TaskPipelineDefinitionRecord> SeedMainAgentDirectTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
    {
        var doc = PipelineBuiltinTemplates.CreateMainAgentDirectTemplate(workspaceId);
        return pipeline.DefinitionStore.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = workspaceId,
            Source = PipelineDslJson.Serialize(doc),
            Language = "json",
            Actor = actor
        }, ct);
    }
}
