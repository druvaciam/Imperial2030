using Imperial2030.Server.Models;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace Imperial2030.Server.Data;

public static class GameQueries
{
    /// <summary>
    /// The game with everything an engine call may read or write: players (and their users, for names),
    /// nation states, bonds, units and territory states. One query shape for every caller that runs an
    /// engine, so no endpoint can leave out a collection the engine needs - an unloaded collection reads
    /// as empty, and a write to it creates duplicate rows (see <c>MoveNationFlagRowsTests</c>). Split
    /// query per .agents/AGENTS.md rule #19. Actions are not loaded: the logger numbers a new entry from
    /// the database when they are not.
    /// </summary>
    public static Task<Game?> LoadGameGraphAsync(this ApplicationDbContext context, Guid gameId) => context.Games
        .Include(g => g.Players).ThenInclude(p => p.User)
        .Include(g => g.NationStates)
        .Include(g => g.Bonds)
        .Include(g => g.Units)
        .Include(g => g.TerritoryStates)
        .AsSplitQuery()
        .FirstOrDefaultAsync(g => g.Id == gameId);

    /// <summary>
    /// Read-only board projection for <c>GET /api/games/{id}</c>: omits <see cref="Game.Actions"/> (loaded
    /// separately via indexed queries or served from <see cref="Services.GameSnapshotCache"/>), uses
    /// <c>AsNoTracking()</c> to avoid EF change-tracker overhead, and avoids redundant joins to
    /// <c>AspNetUsers</c> because <see cref="Helpers.GameDetailDtoBuilder"/> resolves controller/holder
    /// names directly from <see cref="Game.Players"/>.
    /// </summary>
    public static Task<Game?> LoadGameBoardNoTrackingAsync(this ApplicationDbContext context, Guid gameId) => context.Games
        .AsNoTracking()
        .Include(g => g.Players).ThenInclude(p => p.User)
        .Include(g => g.NationStates)
        .Include(g => g.Bonds)
        .Include(g => g.TerritoryStates)
        .Include(g => g.Units)
        .AsSplitQuery()
        .FirstOrDefaultAsync(g => g.Id == gameId);

    /// <summary>
    /// Loads the latest <paramref name="maxCount"/> actions for a game using the <c>(GameId, OrderIndex)</c>
    /// index, returning them in ascending <c>(OrderIndex, Timestamp)</c> order along with whether the returned
    /// list represents the complete action history.
    /// </summary>
    public static async Task<(List<GameActionDto> Actions, bool HasAllActions)> LoadRecentActionsAsync(
        this ApplicationDbContext context,
        Guid gameId,
        int maxCount)
    {
        var rows = await context.GameActions
            .AsNoTracking()
            .Where(a => a.GameId == gameId)
            .OrderByDescending(a => a.OrderIndex)
            .ThenByDescending(a => a.Timestamp)
            .Take(maxCount + 1)
            .Select(a => new GameActionDto
            {
                Id = a.Id,
                OrderIndex = a.OrderIndex,
                Timestamp = a.Timestamp,
                PlayerName = a.PlayerName,
                Nation = a.Nation,
                ActionType = a.ActionType,
                Message = a.Message,
                Metadata = a.Metadata ?? string.Empty
            })
            .ToListAsync();

        bool hasAll = rows.Count <= maxCount;
        if (!hasAll)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        rows.Reverse();
        return (rows, hasAll);
    }

    /// <summary>
    /// Loads actions for a game in ascending <c>(OrderIndex, Timestamp)</c> order, optionally filtered to
    /// strictly newer entries (<c>OrderIndex &gt; sinceActionIndex</c>) using the <c>(GameId, OrderIndex)</c> index.
    /// </summary>
    public static Task<List<GameActionDto>> LoadActionsSinceAsync(
        this ApplicationDbContext context,
        Guid gameId,
        long? sinceActionIndex)
    {
        IQueryable<GameAction> query = context.GameActions
            .AsNoTracking()
            .Where(a => a.GameId == gameId);

        if (sinceActionIndex.HasValue)
        {
            long threshold = sinceActionIndex.Value;
            query = query.Where(a => a.OrderIndex > threshold);
        }

        return query
            .OrderBy(a => a.OrderIndex)
            .ThenBy(a => a.Timestamp)
            .Select(a => new GameActionDto
            {
                Id = a.Id,
                OrderIndex = a.OrderIndex,
                Timestamp = a.Timestamp,
                PlayerName = a.PlayerName,
                Nation = a.Nation,
                ActionType = a.ActionType,
                Message = a.Message,
                Metadata = a.Metadata ?? string.Empty
            })
            .ToListAsync();
    }

    /// <summary>
    /// The game as <see cref="Helpers.GameDetailDtoBuilder"/> projects it: the read-only board graph plus
    /// the full action log.
    /// </summary>
    public static Task<Game?> LoadGameDetailAsync(this ApplicationDbContext context, Guid gameId) => context.Games
        .AsNoTracking()
        .Include(g => g.Players).ThenInclude(p => p.User)
        .Include(g => g.NationStates)
        .Include(g => g.Bonds)
        .Include(g => g.TerritoryStates)
        .Include(g => g.Units)
        .Include(g => g.Actions)
        .AsSplitQuery()
        .FirstOrDefaultAsync(g => g.Id == gameId);
}
