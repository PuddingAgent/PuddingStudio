using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using static PuddingPlatform.Services.Pipelines.WorkflowLaunchWrites;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineStartup(TaskPipelineContext pipeline)
{
    internal static TaskGatePolicy? Policy(TaskGateOptions? options, string workspace, string? id) =>
        options?.Cards.SingleOrDefault(c => c.WorkspaceId == workspace && c.TaskId == id && c.Workflow != null);

    internal async Task<string> StartPlanAsync(PlatformDbContext db, StartPipelineRunRequest request, CancellationToken ct)
    {
        var workspace = request.WorkspaceId;
        var id = request.TaskId;
        var command = TaskStartCommand.Manual(request);
        if (await command.ReplayAsync(db, ct) is { } prior)
        {
            if (prior.Digest != command.Digest || prior.Kind != "pipeline")
                throw new InvalidOperationException("启动请求编号已用于不同内容。");
            return prior.Id;
        }
        if (id != null) await TaskStartCommand.RequireAvailableAsync(db, workspace, id, request.ExpectedTaskVersion, ct);
        await PipelineLifecycle.CheckTaskDependenciesAsync(db, workspace, id, ct);
        var policy = Policy(pipeline.Gates?.CurrentValue, workspace, id);
        string result;
        if (policy != null || request.GraphId == PipelineDefinitionStore.SingleGraph)
        {
            if (policy == null || request.GraphId != PipelineDefinitionStore.SingleGraph || request.AdditionalSlots.Count != 0)
                throw new InvalidOperationException("请核对这张卡的单模板策略，不能替换模板或追加执行者。");
            result = await StartTemplateAsync(db, await WorkflowContextStore.ReadTaskAsync(db, workspace, id, ct), policy, request.Actor, ct);
        }
        else
        {
            PipelineStartSlot[] specs = [new("main", request.GraphId), .. request.AdditionalSlots];
            if (specs.Length > 32 || id == null && specs.Length > 1 ||
                specs.Any(s => string.IsNullOrWhiteSpace(s.SlotId) || s.SlotId.Length > 128 || s.GraphId == PipelineDefinitionStore.SingleGraph)
                || specs.Select(s => s.SlotId).Distinct().Count() != specs.Length)
                throw new InvalidOperationException("运行位置必须有效且不能重复。");
            var slots = new List<Slot>();
            var conn = db.Database.GetDbConnection();
            var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            foreach (var spec in specs)
            {
                var def = await PipelineDefinitionStore.ReadDefinitionAsync(conn, tx, workspace, spec.GraphId, ct)
                    ?? throw new KeyNotFoundException($"找不到工作流 {spec.GraphId}。");
                var run = await PipelineRunWriter.InsertRunAsync(conn, tx, def, request with { GraphId = spec.GraphId }, ct);
                slots.Add(new(spec.SlotId, spec.Required, run, def.RevisionId));
            }
            if (id != null) await BindAsync(db, workspace, id, slots, null, ct);
            result = slots[0].RunId;
        }
        await command.RecordAsync(db, "pipeline", result, ct);
        return result;
    }
}
