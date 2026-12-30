using System.Text.Json.Nodes;
using PuddingCode.Tasks;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services.AgentLoop;

internal sealed class TaskChecklistReminderHook(IWorkspaceTaskAdminService? tasks = null) : IAgentLoopHook
{
    public async Task<SkillResult> OnToolResultTransformingAsync(AgentLoopContext context, int round,
        string toolName, string argsJson, SkillResult result, CancellationToken ct = default)
    {
        if (tasks is not ITaskEvidenceActions evidence ||
            toolName is not ("task_comment" or "task_submit_verification" or "manage_tasks" or "task_update"))
            return result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            var reminder = await evidence.ReminderAsync(context.WorkspaceId, context.AgentInstanceId,
                context.SessionId, timeout.Token);
            if (reminder == null) return result;
            if (result.Output.TrimStart().StartsWith('{') && JsonNode.Parse(result.Output) is JsonObject json)
            {
                json["checklist_reminder"] = reminder;
                return result with { Output = json.ToJsonString() };
            }
            return result with { Output = result.Output + "\n" + reminder };
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return result; }
    }
}
