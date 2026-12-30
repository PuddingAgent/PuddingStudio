using System.Text.Json;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

// Separate, explicit allowlist: enabling preflight never opts existing Docker-only gates into host execution.
internal sealed class TaskStageCheckOptions
{
    public bool Enabled { get; set; }
    public Dictionary<string, string[]> PeerWorktrees { get; set; } = new();
    public int TimeoutSeconds { get; set; } = 600;
    public TaskGatePolicy[] Cards { get; set; } = [];
}

internal sealed record StageDelivery(string WorkspaceId, string TaskId, int TaskVersion, string DeliverableId, string AuthorId)
{
    internal static StageDelivery Parse(OutboxEventEntity row)
    {
        using var doc = JsonDocument.Parse(row.PayloadJson ?? "{}");
        var root = doc.RootElement;
        // DomainEventOutboxWriter wraps attributes. A flat producer may also send numeric taskVersion.
        var data = root.TryGetProperty("attributes", out var attributes) ? attributes : root;
        string? Field(string name) => data.TryGetProperty(name, out var value) || root.TryGetProperty(name, out value)
            ? value.GetString() : null;
        var ws = Field("workspaceId") ?? row.WorkspaceId;
        var task = Field("taskId");
        var author = Field("authorId") ?? Field("actorId");
        var id = Field("deliverableId");
        if (ws != row.WorkspaceId || ws != row.StreamId || string.IsNullOrWhiteSpace(task) ||
            row.BusinessRef != null && row.BusinessRef != task || string.IsNullOrWhiteSpace(author) ||
            string.IsNullOrWhiteSpace(id) || id.Length > 64 ||
            !int.TryParse((data.TryGetProperty("taskVersion", out var v) ? v : root.GetProperty("taskVersion")).ToString(),
                out var version) || version < 0)
            throw new JsonException();
        return new(ws, task, version, id, author);
    }
}
