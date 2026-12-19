using Microsoft.AspNetCore.Authorization;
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
            var single = await quotaService.GetQuotaAsync(tool, refresh, ct);
            return Ok(new List<CliQuotaDto> { CliQuotaMapping.ToDto(single) });
        }

        var list = await quotaService.ListQuotasAsync(refresh, ct);
        return Ok(list.Select(CliQuotaMapping.ToDto).ToList());
    }

    /// <summary>查询单个 CLI 工具的额度快照（支持 <c>agy</c> / <c>antigravity</c>）。</summary>
    [HttpGet("{tool}")]
    public async Task<ActionResult<CliQuotaDto>> Get(
        string tool,
        [FromQuery] bool refresh = false,
        CancellationToken ct = default)
    {
        var snapshot = await quotaService.GetQuotaAsync(tool, refresh, ct);
        return Ok(CliQuotaMapping.ToDto(snapshot));
    }
}
