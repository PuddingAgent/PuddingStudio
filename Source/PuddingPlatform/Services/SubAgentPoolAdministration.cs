using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

public sealed class SubAgentPoolAdministration(IDbContextFactory<PlatformDbContext> dbFactory)
{
    public async Task<IReadOnlyList<SubAgentPoolEntryDto>> ListAsync(CancellationToken ct)
    {
        // 短生命周期 context：Web 请求不该与后台 worker 共用一份跟踪状态。
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var entries = await db.AgentPool
            .AsNoTracking()
            .Where(e => e.DeletedAt == null)
            .OrderBy(e => e.LastUsedAt == null || e.LastUsedAt == string.Empty)
            .ThenByDescending(e => e.LastUsedAt)
            .Select(e => new SubAgentPoolEntryDto
            {
                PoolId = e.PoolId,
                Name = e.Name,
                Role = e.Role,
                Responsibility = e.Responsibility,
                AvatarKey = e.AvatarKey,
                ModelId = e.ModelId,
                TemplateId = e.TemplateId,
                Status = e.Status,
                TaskCount = e.TaskCount,
                LastUsedAt = e.LastUsedAt,
                LastSuccess = e.LastSuccess,
                SubSessionId = e.SubSessionId,
                OwnerSessionId = e.OwnerSessionId,
                CreatedAt = e.CreatedAt,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 花费随列表一次带回，而不是让前端对每个成员各发一次 /runs：
        // 「团队里谁最贵」是个排行榜问题，逐条往返会把它变成 N 次请求 + N 次等待。
        // 账本行的 SubAgentId 列存的正是条目的 sub_session_id（写入时同源），
        // 所以按它归集；改名、换模板都不会断开。
        var sessionIds = entries
            .Select(e => e.SubSessionId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (sessionIds.Count > 0)
        {
            var ledgerRows = await db.TokenUsageEvents
                .AsNoTracking()
                .Where(e => e.SubAgentId != null && sessionIds.Contains(e.SubAgentId))
                .Select(e => new { e.SubAgentId, e.TotalTokens, e.TotalCost })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var spendBySession = ledgerRows
                .GroupBy(x => x.SubAgentId!, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => SummarizeSpend(g.Select(x => (x.TotalTokens, x.TotalCost)).ToList()),
                    StringComparer.Ordinal);

            foreach (var item in entries)
            {
                if (!string.IsNullOrWhiteSpace(item.SubSessionId)
                    && spendBySession.TryGetValue(item.SubSessionId, out var entrySpend))
                {
                    item.Spend = entrySpend;
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// 把一批账本行汇总成界面契约。
    /// <para>
    /// <b>两处调用方（列表与运行历史）必须共用这一个实现：</b>各写一份同义公式，
    /// 同一位成员在两个界面显示不同金额只是时间问题。
    /// </para>
    /// <para>
    /// 未计价 = <c>cost == 0 且 tokens &gt; 0</c>。资源池没登记价格时账本只能写 0，
    /// 与「确实没花钱」在库里长得一样，所以必须单独数出来，而不是折进总额。
    /// </para>
    /// </summary>
    /// <returns>没有任何账本行时返回 <c>null</c>：没有账本不等于花了 0 元。</returns>
    private static SubAgentSpendDto? SummarizeSpend(
        IReadOnlyCollection<(long TotalTokens, decimal TotalCost)> rows)
    {
        if (rows.Count == 0)
        {
            return null;
        }

        return new SubAgentSpendDto
        {
            TotalTokens = rows.Sum(x => x.TotalTokens),
            PricedCost = rows.Sum(x => x.TotalCost),
            PricedCalls = rows.Count(x => x.TotalCost > 0m),
            UnpricedCalls = rows.Count(x => x.TotalCost == 0m && x.TotalTokens > 0),
        };
    }

    public async Task<bool> UpdateAsync(string name, UpdateSubAgentPoolEntryRequest body, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var entity = await db.AgentPool
            .FirstOrDefaultAsync(e => e.Name == name && e.DeletedAt == null, ct)
            .ConfigureAwait(false);

        if (entity is null) return false;

        if (body.Responsibility is not null)
        {
            entity.Responsibility = body.Responsibility;
        }

        if (body.AvatarKey is not null)
        {
            entity.AvatarKey = body.AvatarKey;
        }

        if (body.Role is not null)
        {
            // 与 model_id 同一口径：空串归一化成 NULL，库里「没设」只有一种表示。
            entity.Role = body.Role.Length == 0 ? null : body.Role;
        }

        if (body.ModelId is not null)
        {
            // 空串归一化成 NULL：「跟随派发方」在库里有且只有一种表示，
            // 否则会出现 NULL 与 '' 两种「都没设」的写法，读回时要各自处理。
            entity.ModelId = body.ModelId.Length == 0 ? null : body.ModelId;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<SubAgentRunsPageDto?> GetRunsAsync(string name, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, 100);

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // 只取两列：本端点判定存在性只需要 sub_session_id。
        var entry = await db.AgentPool
            .AsNoTracking()
            .Where(e => e.DeletedAt == null && e.Name == name)
            .Select(e => new { e.SubSessionId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (entry is null) return null;

        if (string.IsNullOrWhiteSpace(entry.SubSessionId))
        {
            // 条目存在但还没有会话标识：等价于「零条历史」，不是错误。
            // 但仍需返回信封形状 —— 让前端只处理一种响应结构，而不是两种。
            return new SubAgentRunsPageDto();
        }

        // total 是同一谓词下的全量计数：与下面 Take 之前的过滤条件必须逐字一致，
        // 否则 truncated 会凭空为真或为假。
        var total = await db.SubAgentRuns
            .AsNoTracking()
            .CountAsync(r => r.SubSessionId == entry.SubSessionId, ct)
            .ConfigureAwait(false);

        var runs = await db.SubAgentRuns
            .AsNoTracking()
            .Where(r => r.SubSessionId == entry.SubSessionId)
            .OrderByDescending(r => r.Id)
            .Take(take)
            .Select(r => new SubAgentRunDto
            {
                RunId = r.RunId,
                Status = r.Status,
                TemplateId = r.TemplateId,
                StartedAt = r.StartedAt,
                CompletedAt = r.CompletedAt,
                TotalRounds = r.TotalRounds,
                TotalToolCalls = r.TotalToolCalls,
                TotalDurationMs = r.TotalDurationMs,
                ErrorMessage = r.ErrorMessage,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 花费汇总与运行历史是同一批 run 的两面：汇总是「这个成员一共花了多少」，
        // 历史是「每一次花了多少」。归集键用 sub_session_id —— 账本的 SubAgentId 列
        // 存的正是这个值（FileSubAgentRunStore 写入时同源），因此改名/换模板都不会断开。
        //
        // ⚠️ 未计价是**真实存在**的状态，不是边界情况：资源池 pricePer1MTokens 缺失时
        // TokenUsageRecorder 只能把 TotalCost 写成 0，与「真的花了 0 元」在库里长得一样。
        // 因此这里额外数出未计价行数，让界面能说「还有 N 次没有价格」，
        // 而不是把「价格未知」静默汇进总额。
        // 投影两列后在内存聚合，而不是 SQL 端 SUM/COUNT：
        // SQLite 提供程序把 decimal 存为 TEXT，SQL 端对 decimal 求 SUM 不受支持，
        // 而 SUM(CASE WHEN decimal > 0 ...) 会退化为字符串比较（"0.0000" > "0" 误判为真）。
        // 代价是把这个子会话的全部账本行拉回内存；它是一个片区的历史（实测最大百行量级），
        // 且本端点只在管理面板打开时调用。若将来单条目行数过万，应改为
        // 「SQL 端按 double 求和 + 显式精度取舍」，而不是把这里改成不完整采样。
        var ledger = await db.TokenUsageEvents
            .AsNoTracking()
            .Where(e => e.SubAgentId == entry.SubSessionId)
            .Select(e => new { e.TotalTokens, e.TotalCost })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var spend = SummarizeSpend(ledger.Select(x => (x.TotalTokens, x.TotalCost)).ToList());

        return new SubAgentRunsPageDto
        {
            Items = runs,
            Total = total,
            Truncated = total > runs.Count,
            Spend = spend,
        };
    }
}
