using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Abstractions;
using PuddingPlatform.Services;

namespace PuddingHost.Controllers;

/// <summary>
/// 子代理池（团队管理 → 子代理视图）的**只读**数据出口。
///
/// <para>
/// 在此之前池条目只存在于 <c>agent_pool</c> 表，Web 侧没有任何端点能读到它，
/// 于是界面只能显示空列表 —— 有数据和没这个功能，在用户眼里长得一样。
/// 本控制器只补「管理端出口」这一段：
/// <para>
/// <b>读路径由应用服务查库</b>（理由见下方：内存池有就绪门，读接口不该因未预热而报错）。
/// </para>
/// <para>
/// <b>展示字段由应用服务写库，不经过池实例</b>：<c>agent_pool</c> 表是事实源，池的内存条目是跟随它的缓存。
/// 之所以能这么写，是因为本控制器的写只碰展示字段，而这些字段的执行消费者都在使用点重新查库
/// 或每单刷新 —— 角色见 <c>SubAgentPool.RefreshDeclaredRoleLockedAsync</c>，
/// 模型见 <c>ISubAgentPool.GetDeclaredModelIdAsync</c>，模板见 <c>GetDeclaredTemplateIdAsync</c>。
/// 状态类字段（status / task_count / active_execution_id）恰好相反：它们就在内存里且被抢占/收尾
/// 逻辑判定，改它们必须走池。
/// 三个读面因此同源：面板查库、派活每单回读、工具侧 <c>pool_action="list"</c> 走
/// <c>ListOwnedByDeclaredAsync</c>，同样按 <c>pool_id</c> 回读声明列并写回缓存。
/// </para>
/// <para>
/// **鉴权与路由**照抄 <see cref="SubAgentDelegationAdminController"/>：
/// 只认登录态 Admin JWT（<c>Roles = "admin"</c>）。池里是「谁在替我干活」的清单，
/// 与委派策略同级，不应各自发明一套闸门。
/// </para>
/// <para>
/// **为什么不注入 <c>SubAgentPool</c> 单例**：它是内存池，带就绪门 —— 未 Ready 时
/// <c>List()</c> 会抛，而「池还在预热」不该表现为一个读接口报错。应用服务通过独立上下文查库，
/// 于是 Core 刚启动、池尚未 Ready 时界面也能如实显示库里的条目。
/// </para>
/// <para>
/// **空池返回 200 + <c>[]</c>，绝不返回 404**：对界面来说「一个条目都没有」和
/// 「这个端点不存在」是两件完全不同的事 —— 前者应显示空状态与「创建」引导，
/// 后者是部署/路由故障。用 404 表达空列表会把后者伪装成前者。
/// </para>
/// </summary>
[ApiController]
[Route("api/admin/sub-agent-pool")]
[Authorize(
    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme,
    Roles = "admin")]
public sealed class SubAgentPoolAdminController(
    SubAgentPoolAdministration administration,
    ISubAgentPool subAgentPool)
    : ControllerBase
{
    /// <summary>
    /// 池条目列表（**只读**）：已软删的墓碑行不返回；最近使用的排在前面。
    /// <para>
    /// 排序：<c>last_used_at DESC</c>，空值排最后。库列是 NOT NULL，实际空值表现为空串，
    /// 因此两条都要处理；否则空串会因为在 DESC 里「最小」而落到末尾以外的位置
    /// （取决于 SQLite 的排序实现，这属于会随版本变化的细节，不靠它）。
    /// </para>
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<SubAgentPoolEntryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SubAgentPoolEntryDto>>> Get(
        CancellationToken ct)
    {
        return Ok(await administration.ListAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// 池容量上限（只读）。
    /// <para>
    /// <b>为什么要有一个端点：</b>上限来自配置 <c>SubAgentPool:MaxCapacity</c>（缺省 15），
    /// 平时只出现在启动日志里。达到上限时 <c>CreateAsync</c> 抛
    /// 「Sub-agent pool is full」—— 界面此前看不到这个数字，用户会在建第 16 个成员时
    /// 突然撞墙，且不知道墙在哪。
    /// </para>
    /// <para>
    /// <b>只返回上限，不返回已用数：</b>「会不会满」的真实判据是内存池的条目数，
    /// 而列表读的是库。池尚未加载完时两者不同，用库计数当分子会比不显示更误导。
    /// 已用数就是列表本身的条数，由界面自己数。
    /// </para>
    /// <para>
    /// <b>休眠不释放容量：</b>只有销毁（写 <c>deleted_at</c>）才让条目退出计数。
    /// 这条差异由界面在休眠按钮处说明，端点不重复表达。
    /// </para>
    /// <para>
    /// <b>已知保留字：</b>路由段 <c>capacity</c> 是字面量，优先于详情端点的
    /// <c>{name}</c>。因此名为 <c>capacity</c> 的池条目无法用
    /// <c>GET /api/admin/sub-agent-pool/capacity</c> 取详情 —— 它会被这里接走。
    /// </para>
    /// </summary>
    /// <returns>容量上限。</returns>
    [HttpGet("capacity")]
    [ProducesResponseType<SubAgentPoolCapacityDto>(StatusCodes.Status200OK)]
    public ActionResult<SubAgentPoolCapacityDto> GetCapacity() =>
        Ok(new SubAgentPoolCapacityDto { Capacity = subAgentPool.MaxCapacity });

    /// <summary>
    /// 销毁池条目：库迁 <c>dead</c>（写 <c>deleted_at</c>）→ 删内存条目 → 若原本 busy 则级联取消执行循环。
    /// 语义完全透传 <see cref="ISubAgentPool.DestroyAsync"/>，本端点不额外发明行为。
    /// <para>
    /// <b>为什么先 <see cref="ISubAgentPool.GetSnapshotAsync"/>：</b>未从库加载时，
    /// <c>DestroyAsync</c> 会因内存里看不到该条目而返回 false —— 那是「还没读回来」，
    /// 不是「条目不存在」。先等加载把这两种情况分开，才能给出可信的 404/409。
    /// </para>
    /// <para>
    /// <b>一个必须如实说明的限制：</b>池是进程内缓存，本进程看不到别的进程创建的条目。
    /// 因此列表里看得见的条目不一定删得掉；后者返回 409 而非 404，因为「存在但本进程无权动它」
    /// 与「不存在」对调用方是两件不同的事。
    /// </para>
    /// </summary>
    /// <param name="name">池内展示名（未软删时唯一）。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpDelete("{name}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { error = "name_required", detail = "池条目名不能为空。" });
        }

        IReadOnlyList<PooledSubAgent> snapshot;
        try
        {
            snapshot = await subAgentPool.GetSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (PoolNotReadyException ex)
        {
            // 恢复失败不等于没有条目：如实报「池未就绪」，让运维去看启动日志。
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { error = "pool_not_ready", detail = ex.Message });
        }

        // 快照取自库（真源），因此「快照里没有」= 库里没有这个活着的条目：
        // 要么名字拼错，要么它已被销毁（软删后不再进快照）。
        // 这与 409 是两件事 —— 混成一个会让人去查「归属」，而实际只是打错了一个字。
        var exists = snapshot.Any(e => string.Equals(e.Name, name, StringComparison.Ordinal));
        if (!exists)
        {
            return NotFound(new
            {
                error = "not_found",
                detail = $"池内没有名为 '{name}' 的条目：名字拼错，或它已被销毁。",
            });
        }

        var destroyed = await subAgentPool.DestroyAsync(name, ct).ConfigureAwait(false);
        if (destroyed)
        {
            return NoContent();
        }

        // 走到这里说明「库里有、本进程销毁不了」。两种可能且不细分：
        // 条目由另一进程创建（本进程内存里没有它），或库拒绝了状态迁移。
        // 两者的处置都是「换进程操作 / 先查库里的实际状态」，与名字打错完全不同。
        return Conflict(new
        {
            error = "destroy_rejected",
            detail = "条目在库中存在，但本进程无法完成销毁：它可能由另一进程创建" +
                     "（本进程内存里没有它），或库拒绝了状态迁移。",
        });
    }

    /// <summary>
    /// 休眠池条目：库迁 <c>sleeping</c>（<b>不</b>写 <c>deleted_at</c>）→ 改内存状态。
    /// <para>
    /// 与 DELETE 的区别要说清楚：休眠后条目仍在池里，下次 <c>ExecuteAsync</c> 仍会复用
    /// 同一 <c>sub_session_id</c>（KV-cache 就靠这个）；销毁则彻底退出，名字可被新条目占用。
    /// </para>
    /// <para>
    /// <b>为什么是 POST 而不是 PATCH：</b>休眠是一次带副作用的状态转换（会取消当前执行令牌），
    /// 不是对属性的幂等修改。用 PATCH 会让调用方以为可以随便重试。
    /// </para>
    /// </summary>
    /// <param name="name">池内展示名（未软删时唯一）。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpPost("{name}/sleep")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Sleep(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { error = "name_required", detail = "池条目名不能为空。" });
        }

        try
        {
            await subAgentPool.GetSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (PoolNotReadyException ex)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { error = "pool_not_ready", detail = ex.Message });
        }

        var slept = await subAgentPool.SleepAsync(name, ct).ConfigureAwait(false);
        if (slept)
        {
            return NoContent();
        }

        return Conflict(new
        {
            error = "sleep_rejected",
            detail = "无法休眠：条目不在本进程池内、已 dead、或库拒绝了状态迁移。" +
                     "若列表里看得见它，说明它由另一进程创建或本进程尚未加载。",
        });
    }

    /// <summary>
    /// 修改池条目的展示字段（备注 / 头像键 / 角色 / 模型路由）。
    /// <para>
    /// <b>这里可以直接写库、不经过池实例</b>：备注、头像键、模型路由都不在
    /// <see cref="PooledSubAgent"/> 快照里，内存缓存根本不持有它们，
    /// 「库改了内存没改」不构成分叉。状态类字段（status / task_count /
    /// active_execution_id）恰好相反：它们就在内存里，必须走池。
    /// </para>
    /// <para>
    /// <b><c>role</c> 每单都会从库刷新：</b><c>ExecuteAsync</c> 在构建执行请求前调用
    /// <c>RefreshDeclaredRoleLockedAsync</c>，后者按 <c>pool_id</c> 读库并覆盖内存值，
    /// 因此面板改完这一列，同一进程的下一单就用新角色。刷新失败时退回缓存值并记 warning，
    /// 不阻断派活。工具侧 <c>pool_action="list"</c> 也走 <c>ListOwnedByDeclaredAsync</c>，
    /// 同样按 <c>pool_id</c> 回读声明列并写回缓存 —— 面板、派活、列表三处不会各说一套。
    /// </para>
    /// <para>
    /// <b>模型路由同样在使用点回读：</b>派活未显式指定 model 时，<c>SubAgentTool</c> 先调
    /// <c>GetDeclaredModelIdAsync</c> 取本列，取到即用它解析路由；显式 model 仍优先，
    /// 本列为空时退回平台默认。所以「改完下次就用它跑」对未显式指定 model 的派活成立，
    /// 对调用方显式指定的派活不成立。
    /// </para>
    /// <para>
    /// <b>只做部分更新</b>：请求体里没给的字段保持原值，不把 null 当成「清空」。
    /// 要清空得显式传空字符串，这与「没传」是两件事。
    /// </para>
    /// </summary>
    [HttpPatch("{name}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(
        string name,
        [FromBody] UpdateSubAgentPoolEntryRequest body,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { error = "name_required", detail = "池条目名不能为空。" });
        }

        if (body.Responsibility is { Length: > 200 })
        {
            return BadRequest(new { error = "responsibility_too_long", detail = "备注最长 200 字。" });
        }

        if (body.AvatarKey is { Length: > 32 })
        {
            return BadRequest(new { error = "avatar_key_too_long", detail = "头像键最长 32 字符。" });
        }

        if (body.Role is { Length: > 64 })
        {
            return BadRequest(new { error = "role_too_long", detail = "角色标签最长 64 字符。" });
        }

        // 空串是「清空 → 跟随派发方」，不参与格式校验；非空必须是 providerId/modelId。
        if (body.ModelId is { Length: > 0 } modelId)
        {
            if (modelId.Length > 128)
            {
                return BadRequest(new
                {
                    error = "model_id_too_long",
                    detail = "模型路由最长 128 字符（形如 providerId/modelId）。",
                });
            }

            var slash = modelId.IndexOf('/', StringComparison.Ordinal);
            if (slash <= 0 || slash == modelId.Length - 1 ||
                modelId.IndexOf('/', slash + 1) >= 0)
            {
                return BadRequest(new
                {
                    error = "model_id_invalid",
                    detail = "模型路由必须写成 providerId/modelId，例如 deepseek/deepseek-flash。",
                });
            }
        }

        if (!await administration.UpdateAsync(name, body, ct).ConfigureAwait(false))
        {
            // 这里 404 是诚实的：本端点在库里找，不依赖进程内缓存，
            // 所以「找不到」就是真的不存在，而不是「本进程没加载」。
            return NotFound(new { error = "not_found", detail = $"不存在名为 '{name}' 的池条目。" });
        }
        return NoContent();
    }

    /// <summary>
    /// 某池条目的运行历史（**只读**，最近的在前）。
    /// <para>
    /// <b>为什么这条端点对「管理」是必需的：</b>此前管理视图只够看骨架 ——
    /// 名字、状态、任务数、最近使用时间。管理者看不到这个成员具体跑过什么、
    /// 每次跑了多久、用了多少轮工具、失败时报的什么错。没有运行历史的团队管理，
    /// 与只看花名册没有区别。
    /// </para>
    /// <para>
    /// <b>关联键是 <c>sub_session_id</c>，不是名字：</b><c>sub_agent_runs</c> 里没有池名，
    /// 而 <c>agent_pool.sub_session_id</c> 正是「复用同一会话」的那个稳定标识
    /// （池条目休眠/唤醒都保持它）。所以历史天然按会话归集，跨池条目改名也不会丢。
    /// </para>
    /// <para>
    /// <b>排序用自增主键而不是 <c>started_at</c> 文本：</b>后者是 ISO-8601 字符串列，
    /// 同偏移量下字典序确实等于时间序，但那是「碰巧成立」而不是契约；
    /// 一旦将来写入方带上非零偏移，排序就会错乱。自增 Id 天然是创建顺序。
    /// </para>
    /// <para>
    /// <b>名字不存在返回 404，条目存在但没有运行历史返回 200 + <c>[]</c>：</b>
    /// 「这个人从没干过活」与「这个人在不在团队里」是两件事，
    /// 合并成一个响应会让界面对新成员显示成错误。
    /// </para>
    /// </summary>
    /// <para>
    /// <b>返回分页信封而不是裸数组：</b>数组无法表达「被截断了」。
    /// 一个跑过 200 次的成员，界面拿到 20 条会显示得像「就这 20 条」，
    /// 于是「总共跑了 20 次」这个错误结论没有任何地方可以纠正它。
    /// <c>total</c> 是全量计数，<c>truncated</c> 是 <c>total &gt; items.Count</c> 的直接结论。
    /// </para>
    /// </summary>
    /// <param name="name">池内展示名（未软删时唯一）。</param>
    /// <param name="limit">最多返回多少条（1..100，越界自动夹取）。</param>
    /// <param name="ct">取消令牌。</param>
    [HttpGet("{name}/runs")]
    [ProducesResponseType<SubAgentRunsPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SubAgentRunsPageDto>> GetRuns(
        string name,
        [FromQuery] int limit = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { error = "name_required", detail = "池条目名不能为空。" });
        }

        var page = await administration.GetRunsAsync(name, limit, ct).ConfigureAwait(false);
        if (page is null)
        {
            return NotFound(new
            {
                error = "not_found",
                detail = $"池内没有名为 '{name}' 的条目：名字拼错，或它已被销毁。",
            });
        }

        return Ok(page);
    }
}
