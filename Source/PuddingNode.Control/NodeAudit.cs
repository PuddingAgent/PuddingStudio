namespace PuddingNode.Control;

public sealed record NodeAuditQuery(Guid? NodeId = null, string? Actor = null, string? TaskId = null,
    string? Action = null, DateTimeOffset? From = null, DateTimeOffset? To = null, long? Cursor = null, int Limit = 50);

public sealed record NodeAuditEntry(long Id, DateTimeOffset At, string Actor, string Action, string? NodeId,
    string? AgentId, string? TaskId, int Status);

public sealed record NodeAuditPage(IReadOnlyList<NodeAuditEntry> Items, long? NextCursor);

public sealed partial class NodeControl
{
    public NodeAuditPage Audit(string workspace, NodeAuditQuery query)
    {
        if (query.Limit is < 1 or > 100 || query.Cursor <= 0 || query.From > query.To || query.NodeId == Guid.Empty)
            throw new ArgumentException("请检查节点、起止时间、翻页位置和每页条数（1 到 100）。");
        lock (_gate) return _registry.AuditPage(workspace, query);
    }
}

internal sealed partial class NodeRegistry
{
    public NodeAuditPage AuditPage(string workspace, NodeAuditQuery query)
    {
        using var cmd = Command("""
            SELECT id,at_ms,actor,action,node,agent,task,status FROM node_management_audit
            WHERE workspace=$p0 AND id < $p1
              AND ($p2 IS NULL OR node=$p2) AND ($p3 IS NULL OR actor=$p3)
              AND ($p4 IS NULL OR task=$p4) AND ($p5 IS NULL OR action=$p5)
              AND ($p6 IS NULL OR at_ms >= $p6) AND ($p7 IS NULL OR at_ms <= $p7)
            ORDER BY id DESC LIMIT $p8
            """, workspace, query.Cursor ?? long.MaxValue, query.NodeId?.ToString("D"), query.Actor, query.TaskId,
            query.Action, query.From?.ToUnixTimeMilliseconds(), query.To?.ToUnixTimeMilliseconds(), query.Limit + 1);
        using var rows = cmd.ExecuteReader();
        List<NodeAuditEntry> items = [];
        while (rows.Read())
        {
            if (items.Count == query.Limit) return new(items, items[^1].Id);
            items.Add(new(rows.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(1)),
                rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                rows.IsDBNull(5) ? null : rows.GetString(5), rows.IsDBNull(6) ? null : rows.GetString(6), rows.GetInt32(7)));
        }
        return new(items, null);
    }
}
