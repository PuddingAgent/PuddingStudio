using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingChatScope;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.MessageGateway;

namespace PuddingPlatform.Services.Tasks;

// Only the system's formal dispatch can connect a private owner turn to an assignment.
internal sealed record TaskOwnerTurn(string TaskId, string AssignmentId, string AgentId, string DeliveryId,
    string CommandId, int Version)
{
    // StableMessageFabricId("fabric-turn-request", deliveryId) at the delivery boundary.
    internal static string RequestId(string deliveryId) => "fabric-turn-request:" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"fabric-turn-request\n{deliveryId}")))[..32];

    internal static TaskOwnerTurn? Read(ChatExecutionCommandEntity command)
    {
        if (command.WorkflowNodeJson != null || command.ExecutionProviderJson != null ||
            command.UserId is not { Length: > 0 } user || command.MetadataJson == null ||
            !command.AgentInstanceId.StartsWith("crew.", StringComparison.Ordinal) ||
            !ScopedSessionKey.IsTaskSession(command.SessionId)) return null;
        Dictionary<string, string>? facts;
        try { facts = JsonSerializer.Deserialize<Dictionary<string, string>>(command.MetadataJson); }
        catch (JsonException) { return null; }
        if (facts == null || facts.GetValueOrDefault("origin") != TaskInstructionEnvelope.OriginTaskManual ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true" ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != MessageEndpointKinds.System ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.FromId) != TaskInstructionEnvelope.FromSystemId ||
            facts.GetValueOrDefault("task_id") is not { Length: > 0 } task ||
            facts.GetValueOrDefault("assignment_id") is not { Length: > 0 } assignment ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.CliAssignmentId) != assignment ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.DeliveryId) is not { Length: > 0 } delivery ||
            command.ClientRequestId != RequestId(delivery) ||
            !int.TryParse(facts.GetValueOrDefault("expected_version"), out var version) || version < 1 ||
            string.IsNullOrWhiteSpace(task) || string.IsNullOrWhiteSpace(assignment) ||
            TaskDispatchIds.BuildMessageId(TaskDispatchIds.BuildIdempotencyKey(task, assignment)) !=
                facts.GetValueOrDefault(MessageFabricTurnMetadata.MessageId)) return null;
        var key = new ScopedSessionKey(command.WorkspaceId, user, SessionScope.TaskBound, command.AgentInstanceId, task);
        return key.IsValid && key.TaskSessionId() == command.SessionId
            ? new(task, assignment, command.AgentInstanceId, delivery, command.CommandId, version) : null;
    }

    // The same command may be retried after lease loss. Only that command's new live attempt
    // may replace its old run, without generating a second TaskAccepted event.
    internal static async Task<bool> CheckLeaseAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        TaskAgentClaimRequest request, ExecutionLease lease, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var command = await (from c in db.ChatExecutionCommands.AsNoTracking()
            join r in db.ExecutionRuns on c.CommandId equals r.CommandId
            where c.CommandId == lease.CommandId && c.WorkspaceId == lease.WorkspaceId &&
                c.SessionId == lease.ConversationId && c.TurnId == lease.TurnId &&
                c.Status == "running" && c.LeaseOwner == lease.WorkerId && c.LeaseUntil > now &&
                r.RunId == lease.RunId && r.ConversationId == c.SessionId && r.TurnId == c.TurnId &&
                r.Status == "running" && r.WorkerId == lease.WorkerId && r.FencingToken == lease.FencingToken &&
                r.Attempt == c.AttemptCount && r.LeaseUntil > now
            select c).SingleOrDefaultAsync(ct);
        var messageId = TaskDispatchIds.BuildMessageId(TaskDispatchIds.BuildIdempotencyKey(request.TaskId, request.AssignmentId));
        var binding = await db.TaskExecutionBindings.SingleOrDefaultAsync(b =>
            b.TaskId == request.TaskId && b.AssignmentId == request.AssignmentId, ct);
        TaskStoreException Stale() => new(TaskErrorCode.AssignmentStale, "负责人指派已失效，请查看任务记录。", task.TaskId);
        if (command == null || binding == null || task.PreferredAgentId != request.AgentId ||
            task.WorkspaceId != lease.WorkspaceId || request.ExecutionId != lease.RunId ||
            request.SessionId != lease.ConversationId || task.ActiveAssignmentId != request.AssignmentId ||
            Read(command) != new TaskOwnerTurn(task.TaskId, request.AssignmentId, request.AgentId,
                binding.DeliveryId, lease.CommandId, request.ExpectedVersion) ||
            !await db.MessageDeliveries.AnyAsync(d => d.WorkspaceId == task.WorkspaceId &&
                d.MessageId == messageId && d.DeliveryId == binding.DeliveryId && d.TargetKind == "agent" && d.TargetId == request.AgentId &&
                d.HandlingMode == "execute" && (d.Status == "delivering" || d.Status == "delivered"), ct))
            throw Stale();
        if (task.Status == WorkspaceTaskStatus.Assigned && binding.ExecutionId == null && binding.SessionId == null)
            return false;
        if (task.Status != WorkspaceTaskStatus.InProgress || binding.SessionId != lease.ConversationId ||
            task.Version != request.ExpectedVersion + 1) throw Stale();
        if (binding.ExecutionId == lease.RunId) return false;
        if (!await db.ExecutionRuns.AnyAsync(r => r.RunId == binding.ExecutionId &&
                r.CommandId == command.CommandId && r.Status == "lease_lost" && r.Attempt < command.AttemptCount, ct))
            throw Stale();
        binding.ExecutionId = lease.RunId;
        return true;
    }

    // Batch by the original delivery, including legacy bindings whose execution_id was lost on ACK.
    // Discard the body here. Task readers are not necessarily authorized to read the conversation.
    internal sealed record Proof(TaskOwnerTurn Origin, string RunId, TaskOwnerReply Reply);

    internal static async Task<Dictionary<string, Proof>> RepliesAsync(
        PlatformDbContext db, string workspace, IEnumerable<string> deliveries, CancellationToken ct)
    {
        var requests = deliveries.Distinct().Select(RequestId).ToArray();
        if (requests.Length == 0) return [];
        var rows = await (
            from c in db.ChatExecutionCommands.AsNoTracking()
            join r in db.ExecutionRuns on c.CommandId equals r.CommandId
            join e in db.ConversationEvents on new { Id = c.SessionId, Seq = c.TerminalSequence }
                equals new { Id = e.ConversationId, Seq = (long?)e.Sequence }
            where c.WorkspaceId == workspace && requests.Contains(c.ClientRequestId!) &&
                c.Status == "succeeded" && r.Status == "succeeded" && r.Attempt == c.AttemptCount &&
                r.ConversationId == c.SessionId && r.TurnId == c.TurnId && r.TerminalSequence == c.TerminalSequence &&
                r.StartedAt != null && r.CompletedAt >= r.StartedAt && e.WorkspaceId == workspace &&
                e.CommandId == c.CommandId && e.RunId == r.RunId && e.TurnId == c.TurnId &&
                e.Type == ConversationEventTypes.TurnCompleted
            select new { Command = c, r.RunId, r.StartedAt, r.CompletedAt, e.Payload }).ToListAsync(ct);
        Dictionary<string, Proof> replies = [];
        foreach (var row in rows)
        {
            if (Read(row.Command) is not { } owner || !HasReply(row.Payload)) continue;
            replies[owner.DeliveryId] = new(owner, row.RunId, new(owner.AssignmentId, owner.AgentId,
                DateTimeOffset.FromUnixTimeMilliseconds(row.StartedAt!.Value),
                DateTimeOffset.FromUnixTimeMilliseconds(row.CompletedAt!.Value)));
        }
        return replies;
    }

    private static bool HasReply(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.ValueEquals("Completed") &&
                root.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.String &&
                reply.GetString()?.Trim() is { Length: > 0 } text &&
                text != ConversationTerminalMessageFormatter.SyntheticEmptyReply &&
                ConversationTerminalMessageFormatter.Parse(payload) is { IsError: false };
        }
        catch (JsonException) { return false; }
    }
}
