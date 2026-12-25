using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Mvc;
using PuddingCliQuota;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 本机 CLI 工具额度查询 API（本期支持 <c>agy</c> / <c>antigravity</c>）。
/// 走 <see cref="ICliQuotaService"/> 内存缓存，支持 <c>?refresh=true</c> 强制刷新；
/// 失败时返回 <c>isAvailable = false</c> 与明确原因，绝不伪造数值。
/// </summary>
[Authorize]
[ApiController]
[Route("api/cli-quotas")]
public sealed class CliQuotaApiController(ICliQuotaService quotaService) : ControllerBase
{
    /// <summary>查询所有受支持 CLI 工具（或指定 <paramref name="tool"/>）的额度快照。</summary>
    [HttpGet]
    public async Task<ActionResult<List<CliQuotaDto>>> List(
        [FromQuery] string? tool = null,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(tool))
        {
            return await RespondAsync(quotaService.GetQuotaAsync(tool, refresh, ct),
                single => new List<CliQuotaDto> { CliQuotaMapping.ToDto(single) }, ct);
        }

        return await RespondAsync(quotaService.ListQuotasAsync(refresh, ct),
            list => list.Select(CliQuotaMapping.ToDto).ToList(), ct);
    }

    /// <summary>查询单个 CLI 工具的额度快照（支持 <c>agy</c> / <c>antigravity</c>）。</summary>
    [HttpGet("{tool}")]
    public async Task<ActionResult<CliQuotaDto>> Get(
        string tool,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        return await RespondAsync(quotaService.GetQuotaAsync(tool, refresh, ct), CliQuotaMapping.ToDto, ct);
    }

    private async Task<ActionResult<TResult>> RespondAsync<T, TResult>(
        Task<T> query, Func<T, TResult> project, CancellationToken ct)
    {
        // 额度命令可能运行 30 秒。保留快速查询的 MVC 响应，慢查询用合法 JSON 前导空白
        // 保持代理连接，最终仍只输出一个对象或数组，不触发第二次命令。
        if (query.IsCompleted) return Ok(project(await query));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        while (!query.IsCompleted)
        {
            var tick = timer.WaitForNextTickAsync(ct).AsTask();
            if (await Task.WhenAny(query, tick) == query || !await tick) break;
            if (!Response.HasStarted)
            {
                Response.ContentType = "application/json; charset=utf-8";
                Response.Headers.CacheControl = "no-store, no-transform";
                Response.Headers["X-Accel-Buffering"] = "no";
                HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            }
            await Response.WriteAsync(" ", ct);
            await Response.Body.FlushAsync(ct);
        }
        var result = project(await query);
        if (!Response.HasStarted) return Ok(result);

        var options = HttpContext.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value;
        await JsonSerializer.SerializeAsync(Response.Body, result, options.JsonSerializerOptions, ct);
        return new EmptyResult();
    }
}
