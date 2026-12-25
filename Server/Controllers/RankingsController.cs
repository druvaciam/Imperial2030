using System.Security.Claims;
using Imperial2030.Server.Data;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Imperial2030.Server.Controllers;

[Route("api/[controller]")]
[ApiController]
public class RankingsController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly RankingsService _rankingsService;

    public RankingsController(ApplicationDbContext context, RankingsService rankingsService)
    {
        _context = context;
        _rankingsService = rankingsService;
    }

    [HttpGet("summary")]
    [AllowAnonymous]
    public async Task<ActionResult<RankingsSummaryDto>> GetSummary(
        [FromQuery] bool excludeForked = false,
        CancellationToken cancellationToken = default)
    {
        var currentUserId = User.IsInRole(GameConstants.GuestRole)
            ? null
            : User.FindFirstValue(ClaimTypes.NameIdentifier);

        var summary = await _rankingsService.GetSummaryAsync(_context, currentUserId, excludeForked, cancellationToken);
        return Ok(summary);
    }

    [HttpGet("items")]
    [AllowAnonymous]
    public async Task<ActionResult<RankingsSliceDto>> GetItems(
        [FromQuery] string tab = "players",
        [FromQuery] int skip = 0,
        [FromQuery] int take = GameConstants.DefaultRankingsSliceSize,
        [FromQuery] string? sortBy = "rank",
        [FromQuery] string? sortDir = "asc",
        [FromQuery] string? search = null,
        [FromQuery] bool excludeForked = false,
        CancellationToken cancellationToken = default)
    {
        bool isBot = string.Equals(tab, "bots", StringComparison.OrdinalIgnoreCase);
        var slice = await _rankingsService.GetSliceAsync(
            _context,
            isBot,
            skip,
            take,
            sortBy,
            sortDir,
            search,
            excludeForked,
            cancellationToken);
        return Ok(slice);
    }
}
