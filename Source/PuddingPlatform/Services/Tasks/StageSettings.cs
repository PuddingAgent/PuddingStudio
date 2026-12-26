using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using static PuddingPlatform.Services.Tasks.StageStorage;

namespace PuddingPlatform.Services.Tasks;

public sealed class StageSettings(IDbContextFactory<PlatformDbContext> factory)
{
    public async Task<object> ReadAsync(string ws, string user, string kind, string? id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (kind == "throttling") return await Limits(db, ws, ct);
        if (kind == "templates")
        {
            var items = await Templates(db, ws, ct);
            return id == null ? new { items } : items.SingleOrDefault(i => i.TemplateId == id) ?? throw Missing();
        }
        var packs = await Packs(db, ws, user, ct);
        return id == null ? new { items = packs } : packs.SingleOrDefault(i => i.PackId == id) ?? throw Missing();
    }

    private static StageException Missing() => new("stage.policy_not_found", 404);

    public async Task<object> TemplateAsync(string ws, string? id, DispatchPolicyTemplateDto? input, int? expected, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var previous = id == null ? null : (await Templates(db, ws, ct)).SingleOrDefault(i => i.TemplateId == id) ?? throw Missing();
        if (input == null)
        {
            if (previous?.IsSystem != false || await db.WorkspaceTasks.AnyAsync(t =>
                t.WorkspaceId == ws && t.DispatchPolicyTemplateId == id, ct)) throw new StageException("stage.policy_protected", 409);
            await db.Database.ExecuteSqlAsync($"DELETE FROM dispatch_policy_templates WHERE ws={ws} AND id={id}", ct);
            await tx.CommitAsync(ct);
            return new { deleted = true };
        }
        if (previous != null) Version(expected, previous.Version);
        if (string.IsNullOrWhiteSpace(input.Name)) throw new StageException("stage.invalid_template");
        StagePolicy.Validate(input.Steps);
        if (previous?.IsSystem == true && !previous.Steps.Select(s => s.Enabled).SequenceEqual(input.Steps.Select(s => s.Enabled)))
            throw new StageException("stage.policy_protected", 409);
        var packs = await Packs(db, ws, "", ct);
        if (input.Steps.SelectMany(x => x.RulePackIds).Except(packs.Select(x => x.PackId)).Any()) throw Missing();
        var saved = input with { TemplateId = id ?? Id(), WorkspaceId = ws, IsSystem = previous?.IsSystem ?? false,
            IsDefault = previous?.IsDefault ?? false, Version = (previous?.Version ?? 0) + 1, UpdatedAtUtc = DateTimeOffset.UtcNow };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO dispatch_policy_templates VALUES({ws},{saved.TemplateId},{Json(saved)})
            ON CONFLICT(ws,id) DO UPDATE SET body=excluded.body
            """, ct);
        await tx.CommitAsync(ct);
        return saved;
    }

    public async Task<object> PackAsync(string ws, string user, string? id, VerificationRulePackDto? input, int? expected, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var previous = id == null ? null : (await Packs(db, ws, user, ct)).SingleOrDefault(i => i.PackId == id) ?? throw Missing();
        if (input == null)
        {
            if (previous?.IsSystem != false || await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == ws &&
                t.VerificationRulePackIdsJson != null && t.VerificationRulePackIdsJson.Contains(id!), ct) ||
                (await Templates(db, ws, ct)).Any(t => t.Steps.Any(s => s.RulePackIds.Contains(id))) ||
                await db.Database.SqlQuery<int>($"SELECT 1 Value FROM task_stages WHERE ws={ws} AND instr(body,{id})>0").AnyAsync(ct))
                throw new StageException("stage.policy_protected", 409);
            await db.Database.ExecuteSqlAsync($"DELETE FROM verification_rule_packs WHERE ws={ws} AND id={id}", ct);
            await tx.CommitAsync(ct);
            return new { deleted = true };
        }
        if (previous != null) Version(expected, previous.Version);
        if (input.Scope is not ("workspace" or "user") || previous != null && previous.Scope != input.Scope ||
            string.IsNullOrWhiteSpace(input.Name) || input.ChecklistItems == null ||
            input.ChecklistItems.Any(x => x == null || string.IsNullOrWhiteSpace(x.Title) || string.IsNullOrWhiteSpace(x.Code)) ||
            input.ChecklistItems.DistinctBy(x => x.Code).Count() != input.ChecklistItems.Length)
            throw new StageException("stage.invalid_pack");
        var saved = input with { PackId = id ?? Id(), WorkspaceId = ws, IsSystem = false,
            OwnerUserId = input.Scope == "user" ? user : null, Version = (previous?.Version ?? 0) + 1, UpdatedAtUtc = DateTimeOffset.UtcNow };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO verification_rule_packs VALUES({ws},{saved.PackId},{saved.OwnerUserId},{Json(saved)})
            ON CONFLICT(ws,id) DO UPDATE SET body=excluded.body
            """, ct);
        await tx.CommitAsync(ct);
        return saved;
    }

    public async Task<WorkspaceDispatchThrottlingDto> UpdateAsync(string ws, string user, WorkspaceDispatchThrottlingDto input,
        int? expected, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var current = await Limits(db, ws, ct);
        Version(expected, current.Revision);
        if (new[] { input.MaxConcurrentResearch, input.MaxConcurrentPlan, input.MaxConcurrentImplement,
            input.MaxConcurrentVerify }.Any(n => n is < 0 or > 16)) throw new StageException("stage.invalid_limit");
        var saved = input with { WorkspaceId = ws, MaxConcurrentPerCliAgent = 1, PriorityStrategy = "priority_then_fifo",
            ActiveCounts = null, Revision = current.Revision + 1, UpdatedAtUtc = DateTimeOffset.UtcNow };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO workspace_dispatch_throttling VALUES({ws},{Json(saved)})
            ON CONFLICT(ws) DO UPDATE SET body=excluded.body
            """, ct);
        await Emit(db, ws, "throttling-" + ws, "workspace.throttling.updated", user, saved, ct);
        await tx.CommitAsync(ct);
        return saved with { ActiveCounts = current.ActiveCounts };
    }
}
