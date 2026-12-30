using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.Mobile;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingHost.Services;

namespace PuddingHost.Tests;

public sealed class MobileStudioCliApprovalsTests
{
    private static readonly BridgeSession Session = new("ws", "cli-agent", "actor", "session", "cli:antigravity", "rev");

    [Fact]
    public async Task ActiveLeaseSkipsHumanRequestAndJournalsDecision()
    {
        var connection = $"Data Source=file:cli-lease-{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var keeper = new SqliteConnection(connection);
        await keeper.OpenAsync();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<PlatformDbContext>(o => o.UseSqlite(connection))
            .AddSingleton<ICommittedEventSignal, CommittedEventSignal>()
            .AddSingleton<IExecutionJournal, SqliteExecutionJournal>()
            .AddSingleton<ApprovalDecisionProjection>(PuddingPlatform.Services.Mobile.ApprovalGrants.ProjectAsync)
            .AddSingleton<IConversationEventStore, ConversationEventStore>()
            .AddSingleton<IToolApprovalAllowlistStore, InMemoryToolApprovalAllowlistStore>()
            .AddSingleton<IToolApprovalAuditStore, InMemoryToolApprovalAuditStore>()
            .AddScoped<ApprovalGrants>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.EnsureCreatedAsync();
        await MobileSchema.EnsureAsync(db);
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(2);
        var turn = new BridgeTurn(Session, "turn", "op", "attempt", new BridgeOrigin.UserChat());
        var run = new ExecutionRunEntity
        {
            RunId = "run", CommandId = "cmd", ConversationId = Session.SessionId, TurnId = turn.TurnId,
            WorkerId = "worker", Status = "running", Attempt = 1, LeaseUntil = expires.ToUnixTimeMilliseconds()
        };
        db.ExecutionRuns.Add(run);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO tool_approval_leases(lease_id,workspace_id,user_id,agent_id,tool_name,scope_pattern,lease_scope,
                expires_at_utc,created_from_approval_id,created_at_utc)
            VALUES('grant','ws','actor','cli-agent','studio_turn_context','studio_turn_context','agent_workspace_tool',
                {expires},'prior',{now})
            """);
        var lease = new ExecutionLease(run.CommandId, run.WorkerId, Session.WorkspaceId, Session.SessionId,
            turn.TurnId, run.RunId, run.FencingToken, expires) { TraceId = null };
        var gate = new StudioCliApprovals(lease, services.GetRequiredService<IServiceScopeFactory>(), null);
        var result = await gate.RequestAsync(new(new(turn, "request", "call"), "studio_turn_context", null,
            now.AddSeconds(3)), default);
        Assert.Equal("allow_once", result);
        var audit = await db.ConversationEvents.SingleAsync();
        Assert.Equal("cli.tool.decision", audit.Type);
        Assert.Equal("grant", JsonSerializer.Deserialize<JsonElement>(audit.Payload).GetProperty("grantId").GetString());
    }
}
