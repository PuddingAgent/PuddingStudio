using System.Globalization;
using Microsoft.Data.Sqlite;
using PuddingCode.Tasks;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Shared keyset order for the board, catalog and manage_tasks. Raw store callers keep sort_order.</summary>
internal readonly record struct TaskListOrder(string? Field, bool Descending)
{
    internal static TaskListOrder Parse(string? sortBy, string? sortDir)
    {
        if (sortBy is not (null or "number" or "createdAt" or "updatedAt" or "priority")
            || sortDir is not (null or "desc" or "asc"))
            throw new TaskStoreException(TaskErrorCode.TaskInvalidTransition, "请选择有效的任务排序方式。");
        return new(sortBy ?? "number", sortDir != "asc");
    }

    internal readonly record struct Cursor(long Value, long Sub, string Id);

    internal Cursor? ReadCursor(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var numbered = Field == "number";
        var parts = value.Split('|', numbered ? 3 : 2);
        long sub = 0;
        if (parts.Length != (numbered ? 3 : 2) || string.IsNullOrWhiteSpace(parts[^1]) ||
            !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var key) ||
            (Field != null && key < 0) || (Field is "createdAt" or "updatedAt" && key > DateTime.MaxValue.Ticks) ||
            (numbered && !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out sub)))
        {
            if (Field == null) return null;
            throw new TaskStoreException(TaskErrorCode.TaskInvalidCursor, "分页位置无效，请刷新列表。");
        }
        return new(key, sub, parts[^1]);
    }

    private long Value(WorkspaceTask t) => Field switch
    {
        "number" => t.TaskNumber,
        "createdAt" => t.CreatedAtUtc.UtcTicks,
        "updatedAt" => t.UpdatedAtUtc.UtcTicks,
        "priority" => (int)t.Priority,
        _ => t.SortOrder
    };

    private long Sub(WorkspaceTask t) => Field == "number" ? t.SubtaskNumber ?? 0 : 0;

    internal string Next(WorkspaceTask t) => Field == "number"
        ? FormattableString.Invariant($"{Value(t)}|{Sub(t)}|{t.TaskId}")
        : FormattableString.Invariant($"{Value(t)}|{t.TaskId}");

    internal IEnumerable<WorkspaceTask> Sort(IEnumerable<WorkspaceTask> tasks) =>
        (Descending ? tasks.OrderByDescending(Value) : tasks.OrderBy(Value))
        .ThenBy(Sub).ThenBy(t => t.TaskId, StringComparer.Ordinal);

    internal bool After(WorkspaceTask t, Cursor cursor)
    {
        var cmp = Value(t).CompareTo(cursor.Value);
        if (cmp != 0) return Descending ? cmp < 0 : cmp > 0;
        cmp = Sub(t).CompareTo(cursor.Sub);
        return cmp != 0 ? cmp > 0 : string.CompareOrdinal(t.TaskId, cursor.Id) > 0;
    }

    internal string PageSql(SqliteCommand cmd, string? cursor)
    {
        // EF and raw SQL use different timestamp formats. Compare instants at full tick precision.
        if (Field is "createdAt" or "updatedAt")
            cmd.Connection!.CreateFunction("task_utc_ticks", (string value) =>
                DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcTicks,
                isDeterministic: true);
        var column = Field switch
        {
            "number" => "task_number",
            "createdAt" => "task_utc_ticks(created_at_utc)",
            "updatedAt" => "task_utc_ticks(updated_at_utc)",
            "priority" => "priority",
            _ => "sort_order"
        };
        var order = $"ORDER BY {column} {(Descending ? "DESC" : "ASC")}, " +
            (Field == "number" ? "subtask_number ASC, " : "") + "task_id ASC";
        if (ReadCursor(cursor) is not { } after) return order;
        cmd.Parameters.AddWithValue("@key", after.Value);
        cmd.Parameters.AddWithValue("@id", after.Id);
        var tie = "task_id > @id";
        if (Field == "number")
        {
            cmd.Parameters.AddWithValue("@sub", after.Sub);
            tie = "(COALESCE(subtask_number, 0), task_id) > (@sub, @id)";
        }
        return $"AND ({column} {(Descending ? "<" : ">")} @key OR ({column} = @key AND {tie})) {order}";
    }
}
