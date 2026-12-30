using System.Linq.Expressions;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

internal static class TaskTriage
{
    internal const string Pending = "pending_triage";
    internal const string NeedInfo = "need_info";
    internal const string Accepted = "accepted";
    internal const string Rejected = "rejected";
    internal const string Code = "task.triage_required";

    internal static string? Notification(string? decision) => decision switch
    {
        { } code when code.StartsWith("closed: ", StringComparison.Ordinal) => "你提交的问题已关闭。",
        "qa.passed" => "复测通过，你提交的问题已关闭。",
        "triage.need_info" => "开发者需要更多信息，请查看追问并补充。",
        "qa.rejected" => "复测未通过，请查看失败说明并安排修复。",
        _ => null
    };

    // Same predicate for EF candidate scans and the final in-transaction admission check.
    internal static readonly Expression<Func<WorkspaceTaskEntity, bool>> Eligible =
        t => t.TriageState == Accepted && t.WorkItemKind != "issue";
    internal static readonly Func<WorkspaceTaskEntity, bool> CanDispatch = Eligible.Compile();

    internal static void RequireDispatch(WorkspaceTask task)
    {
        if (task.TriageState != Accepted || task.WorkItemKind == WorkItemKind.Issue)
            throw Required(task.TaskId);
    }

    internal static void CheckEdit(WorkspaceTask task, WorkItemKind? kind, bool? auto, string? template)
    {
        if (kind.HasValue && kind != task.WorkItemKind &&
            (task.TriageState != Accepted || task.WorkItemKind == WorkItemKind.Issue ||
             kind == WorkItemKind.Issue && (task.ActiveAssignmentId != null || task.CurrentGateRunId != null)))
            throw Required(task.TaskId);
        if (auto == true || template != null)
            RequireDispatch(task with { WorkItemKind = kind ?? task.WorkItemKind });
    }

    internal static TaskStoreException Required(string id) =>
        new(TaskErrorCode.TaskTriageRequired, "请先由开发者分诊，并将问题转为缺陷或需求后再派发。", id);

    // Construct from an allowlist. Never copy routing, dependency, template or execution fields.
    internal static CreateTaskRequest Feedback(string workspace, string actor, bool canReportDefect,
        string? kind, string title, string? description, string? severity, string? release, string? artifact) => new()
    {
        WorkspaceId = workspace, CreatedBy = actor, UpdatedBy = actor, ReporterUserId = actor,
        Title = title, Description = description, Origin = TaskOrigin.Manual,
        WorkItemKind = canReportDefect && kind == "defect" ? WorkItemKind.Defect : WorkItemKind.Issue,
        TriageState = Pending, AutoDispatchEnabled = false, AllowAgentFallback = false,
        DefectSeverity = TaskWireMaps.DefectSeverityFromString(severity),
        FoundInReleaseId = release, FoundInArtifactId = artifact,
        WritePlan = new(null, [], null, null)
    };
}
