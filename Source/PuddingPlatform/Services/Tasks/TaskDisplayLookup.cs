using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

internal static class TaskDisplayLookup
{
    // Callers supply the same readable set as the subsequent operation. Never consult hidden
    // rows for disambiguation or hints. Sort exact matches first so the limit cannot hide a match.
    internal static async Task<string> ResolveAsync(IQueryable<WorkspaceTaskEntity> visible,
        TaskDisplayKey key, CancellationToken ct)
    {
        var rows = await visible.Where(t => t.TaskNumber == key.Number)
            .OrderByDescending(t => t.SubtaskNumber == key.Subtask)
            .ThenBy(t => t.SubtaskNumber).ThenBy(t => t.TaskId)
            .Select(t => new { t.TaskId, t.SubtaskNumber }).Take(6).ToListAsync(ct);
        var matches = rows.Where(t => t.SubtaskNumber == key.Subtask).ToArray();
        if (matches.Length == 1) return matches[0].TaskId;
        if (key.Subtask == null && rows.Count == 1) return rows[0].TaskId;

        var ambiguous = matches.Length > 1 || key.Subtask == null && rows.Count > 1;
        var candidates = rows.Select(t => new TaskDisplayKey(key.Number, t.SubtaskNumber).ToString())
            .Distinct().ToArray();
        var reason = ambiguous ? $"任务编号 {key} 对应多张可见任务。" : $"未找到编号为 {key} 的可见任务。";
        var hint = candidates.Length == 0
            ? "请核对工作区和编号，或使用完整的 32 位 taskId。"
            : $"可见候选为 {string.Join("、", candidates)}。请指定具体编号或完整的 32 位 taskId。";
        throw new TaskStoreException(ambiguous ? TaskErrorCode.TaskStateConflict : TaskErrorCode.TaskNotFound,
            reason + hint, key.ToString()) { DisplayKeyCandidates = candidates };
    }
}
