using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PuddingExecution.Contracts;
using PuddingNode.CA;

namespace PuddingNode.Control;

public sealed record NodeView(string NodeId, string Name, string? Os, Dictionary<string, string> Capabilities,
    string State, DateTimeOffset? LastHeartbeat, ulong Generation, int? RttMs, string? AgentId,
    bool Selectable, bool Draining)
{
    public string? DaemonVersion { get; init; }
    public NodeMetricsView? Metrics { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HeartbeatSample>? HeartbeatHistory { get; init; }
}

internal sealed record NodeRegistration(NodeId Id, string Workspace, string Name, string Digest, string? Agent,
    bool Revoked, bool Draining, long? Heartbeat, ulong Generation, Dictionary<string, string> Facts)
{
    // Only accept the agent's known probe formats. The scheduling policy below is independent.
    public static bool IsDisplayFact(string key, string value) => key switch
    {
        "os" => value is "windows" or "linux" or "macos",
        "arch" => value is "x64" or "arm64" or "x86" or "arm",
        "shell" => value is "cmd" or "sh" or "pwsh" or "bash",
        "egress_enforcement" => value is "advisory" or "strict",
        "git" or "tool.git" or "tool.dotnet" or "tool.node" or "tool.python" or "cli.codex" or "cli.agy"
            => value == "true",
        "daemon.version" or "tool.git.version" or "tool.dotnet.version" or "tool.node.version" or "tool.python.version"
            or "cli.codex.version" or "cli.agy.version" => value is { Length: <= 64 }
                && value.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(value, out _),
        _ => false
    };

    // Only the controller's fixed allowlist participates in scheduling. Display facts are untrusted.
    public static NodePolicy Policy(string workspace) => new("lan", [workspace],
        [new("os", "linux"), new("os", "windows"), new("os", "macos"), new("arch", "x64"),
         new("arch", "arm64"), new("shell", "bash"), new("shell", "pwsh"), new("shell", "sh"), new("shell", "cmd"), new("git", "true")],
        [], IsolationTier.SharedHost, EgressEnforcement.Advisory);
}

/// <summary>One writer per data root. All calls are serialized by NodeControl, including binding changes.</summary>
internal sealed partial class NodeRegistry : IDisposable
{
    private readonly SqliteConnection _db;

    public NodeRegistry(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Execute("""
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS cli_ops(
              id TEXT PRIMARY KEY, node TEXT NOT NULL, agent TEXT NOT NULL, task TEXT,
              request BLOB NOT NULL, receipt BLOB, expires INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS cli_ops_expiry ON cli_ops(expires);
            CREATE TABLE IF NOT EXISTS cli_op_starts(
              id TEXT PRIMARY KEY REFERENCES cli_ops(id) ON DELETE CASCADE, started_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS cli_output(
              id TEXT REFERENCES cli_ops(id) ON DELETE CASCADE, seq INTEGER, chunk BLOB NOT NULL,
              PRIMARY KEY(id,seq));
            CREATE TABLE IF NOT EXISTS nodes(
              id TEXT PRIMARY KEY, workspace TEXT NOT NULL, name TEXT NOT NULL, digest TEXT NOT NULL UNIQUE,
              agent TEXT, revoked INTEGER NOT NULL DEFAULT 0, draining INTEGER NOT NULL DEFAULT 0,
              heartbeat INTEGER, generation INTEGER NOT NULL DEFAULT 0, facts TEXT NOT NULL DEFAULT '{}',
              UNIQUE(workspace,agent));
            CREATE TABLE IF NOT EXISTS task_nodes(
              workspace TEXT NOT NULL, task TEXT NOT NULL, node TEXT NOT NULL REFERENCES nodes(id),
              PRIMARY KEY(workspace, task));
            CREATE TABLE IF NOT EXISTS node_management_audit(
              id INTEGER PRIMARY KEY, at_ms INTEGER NOT NULL, actor TEXT NOT NULL, workspace TEXT NOT NULL,
              action TEXT NOT NULL, node TEXT, agent TEXT, task TEXT, status INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_node_management_audit_workspace ON node_management_audit(workspace,id);
            CREATE TABLE IF NOT EXISTS retired_certificates(
              serial TEXT PRIMARY KEY, deadline INTEGER NOT NULL);
            """);
    }

    public void Audit(DateTimeOffset at, string actor, string workspace, string action, string? node,
        string? agent, string? task, int status, SqliteTransaction? transaction = null)
    {
        using var cmd = Command("""
            INSERT INTO node_management_audit(at_ms,actor,workspace,action,node,agent,task,status)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
            """, at.ToUnixTimeMilliseconds(), actor, workspace, action, node, agent, task, status);
        cmd.Transaction = transaction;
        cmd.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, params object?[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        return cmd;
    }

    private void Execute(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }

    public List<NodeRegistration> Read(string? workspace = null, NodeId? id = null)
    {
        using var cmd = Command("""
            SELECT id,workspace,name,digest,agent,revoked,draining,heartbeat,generation,facts FROM nodes
            WHERE ($p0 IS NULL OR workspace=$p0) AND ($p1 IS NULL OR id=$p1) ORDER BY name,id
            """, workspace, id?.ToString());
        using var r = cmd.ExecuteReader();
        List<NodeRegistration> nodes = [];
        while (r.Read())
            nodes.Add(new(new(Guid.Parse(r.GetString(0))), r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5), r.GetBoolean(6),
                r.IsDBNull(7) ? null : r.GetInt64(7), checked((ulong)r.GetInt64(8)),
                JsonSerializer.Deserialize<Dictionary<string,string>>(r.GetString(9))!));
        return nodes;
    }

    public void Add(NodeId id, string digest, string workspace) =>
        Execute("INSERT INTO nodes(id,workspace,name,digest) VALUES($p0,$p1,$p2,$p3)",
            id.ToString(), workspace, "Node-" + id.ToString()[..8], digest);

    public RevokedNodeRegistry Revocations(IEnumerable<NodeRegistration> nodes)
    {
        var deadlines = ImmutableDictionary.CreateBuilder<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        using var cmd = Command("SELECT serial,deadline FROM retired_certificates");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            deadlines.Add(reader.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)));
        var snapshot = new RevocationSnapshot(nodes.Where(n => n.Revoked).Select(n => n.Id).ToImmutableHashSet(),
            deadlines.ToImmutable());
        return new(snapshot, next =>
        {
            // Node revocations already live in nodes. A failed write must never release a new certificate.
            foreach (var (serial, end) in next.SerialDeadlines)
                if (!snapshot.SerialDeadlines.TryGetValue(serial, out var previous) || previous > end)
                    Execute("INSERT OR REPLACE INTO retired_certificates VALUES($p0,$p1)", serial, end.ToUnixTimeMilliseconds());
            snapshot = next;
        });
    }

    public void Connected(NodeId id, ulong generation, Dictionary<string, string> facts, DateTimeOffset now) =>
        Execute("UPDATE nodes SET generation=$p1,facts=$p2,heartbeat=$p3 WHERE id=$p0",
            id.ToString(), checked((long)generation), JsonSerializer.Serialize(facts), now.ToUnixTimeMilliseconds());

    public void UpdateFacts(NodeId id, Dictionary<string, string> facts) =>
        Execute("UPDATE nodes SET facts=$p1 WHERE id=$p0", id.ToString(), JsonSerializer.Serialize(facts));

    public void Heartbeat(NodeId id, DateTimeOffset now) =>
        Execute("UPDATE nodes SET heartbeat=$p1 WHERE id=$p0", id.ToString(), now.ToUnixTimeMilliseconds());

    public void Revoke(NodeId id) => Execute("UPDATE nodes SET revoked=1 WHERE id=$p0", id.ToString());
    public void Drain(NodeId id, bool drain) => Execute("UPDATE nodes SET draining=$p1 WHERE id=$p0", id.ToString(), drain);
    public void Rename(NodeId id, string name) => Execute("UPDATE nodes SET name=$p1 WHERE id=$p0", id.ToString(), name);

    public string? Binding(string workspace, string agent, string? task = null)
    {
        using var cmd = task == null
            ? Command("SELECT id FROM nodes WHERE workspace=$p0 AND agent=$p1", workspace, agent)
            : Command("SELECT node FROM task_nodes WHERE workspace=$p0 AND task=$p1", workspace, task);
        return (string?)cmd.ExecuteScalar();
    }

    public void ForceUnbind(DateTimeOffset at, string actor, string workspace, string agent, string source)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = Command("UPDATE nodes SET agent=NULL WHERE workspace=$p0 AND agent=$p1 AND id=$p2",
            workspace, agent, source);
        cmd.Transaction = tx;
        if (cmd.ExecuteNonQuery() != 1)
            throw new NodeUnavailableException("工作节点绑定已改变，请刷新后重试。");
        Audit(at, actor, workspace, ForceUnbindResult.Action, source, agent, null, 204, tx);
        tx.Commit();
    }

    public void Bind(string workspace, string agent, NodeId? node)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = Command("""
            UPDATE nodes SET agent=NULL WHERE workspace=$p0 AND agent=$p1;
            UPDATE nodes SET agent=$p1 WHERE workspace=$p0 AND id=$p2;
            """, workspace, agent, node?.ToString());
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void Override(string workspace, string task, NodeId? node)
    {
        if (node == null) Execute("DELETE FROM task_nodes WHERE workspace=$p0 AND task=$p1", workspace, task);
        else Execute("INSERT OR REPLACE INTO task_nodes VALUES($p0,$p1,$p2)", workspace, task, node.ToString());
    }

    public void Dispose() => _db.Dispose();
}
