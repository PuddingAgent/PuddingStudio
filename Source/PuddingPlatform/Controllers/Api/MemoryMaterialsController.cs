using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingMemoryEngine.Data;

namespace PuddingPlatform.Controllers.Api;

[ApiController]
[Authorize(Roles = "admin")]
[Route("api/admin/memory-notes/{workspaceId}/{agentId}/materials")]
public sealed class MemoryMaterialsController(IDbContextFactory<MemoryLibraryDbContext> factory) : ControllerBase
{
    [HttpGet]
    [WorkspaceEvidenceAccess(readOnly: true)]
    public async Task<IActionResult> Read(string workspaceId, string agentId, CancellationToken ct,
        [FromQuery] int offset = 0, [FromQuery] string? q = null, [FromQuery] string? noteId = null)
    {
        if (offset < 0 || q?.Length > 128) return BadRequest();
        await using var db = await factory.CreateDbContextAsync(ct);
        var scoped = from c in db.Chapters.AsNoTracking()
                     join b in db.Books on c.BookId equals b.BookId
                     join l in db.Libraries on b.LibraryId equals l.LibraryId
                     where l.WorkspaceId == workspaceId && l.AgentId == agentId && c.AgentInstanceId == agentId
                     select c;
        var items = scoped.Where(c => c.Status == "material");
        if (!string.IsNullOrWhiteSpace(noteId))
            items = items.Where(c => scoped.Any(n => n.Status == "active" && n.ChapterId == noteId &&
                n.ReferenceType == "material" && n.SourceReference == c.ChapterId));
        if (!string.IsNullOrWhiteSpace(q)) items = items.Where(c => c.Content.Contains(q.Trim()));
        var total = await items.CountAsync(ct);
        var results = await items.OrderByDescending(c => c.CreatedAt).ThenBy(c => c.ChapterId)
            .Skip(offset).Take(20).Select(c => new { c.ChapterId, c.CreatedAt, c.Content }).ToListAsync(ct);
        return Ok(new { total, items = results });
    }
}
