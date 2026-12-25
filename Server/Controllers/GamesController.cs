using Imperial2030.Server.Data;
using Imperial2030.Server.Engine;
using Imperial2030.Server.Models;
using Imperial2030.Server.Helpers;
using Imperial2030.Shared.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Server.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using System;
using System.Linq;
using System.Text.Json;

namespace Imperial2030.Server.Controllers;

[Route("api/[controller]")]
[ApiController]
[Authorize]
public class GamesController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHubContext<Imperial2030.Server.Hubs.GameHub> _hubContext;
    private readonly Imperial2030.Server.Services.PresenceTracker _presenceTracker;
    private readonly Imperial2030.Server.Services.BotService _botService;
    private readonly Imperial2030.Server.Services.INotificationService _notificationService;
    private readonly ILogger<GamesController> _logger;
    private readonly Imperial2030.Server.Services.BotTypeCatalog _botTypeCatalog;
    private readonly Imperial2030.Server.Services.IGameLockManager _gameLocks;
    private readonly Imperial2030.Server.Services.GameSnapshotCache? _snapshotCache;
    private readonly Imperial2030.Server.Services.RankingsService? _rankingsService;

    // logger, botTypeCatalog, gameLocks, snapshotCache, and rankingsService are optional so the many direct
    // `new GamesController(...)` constructions in Tests/ keep working; DI supplies the real ones in production.
    public GamesController(ApplicationDbContext context, UserManager<ApplicationUser> userManager, IHubContext<Imperial2030.Server.Hubs.GameHub> hubContext, Imperial2030.Server.Services.PresenceTracker presenceTracker, Imperial2030.Server.Services.BotService botService, Imperial2030.Server.Services.INotificationService notificationService, ILogger<GamesController>? logger = null, Imperial2030.Server.Services.BotTypeCatalog? botTypeCatalog = null, Imperial2030.Server.Services.IGameLockManager? gameLocks = null, Imperial2030.Server.Services.GameSnapshotCache? snapshotCache = null, Imperial2030.Server.Services.RankingsService? rankingsService = null)
    {
        _context = context;
        _userManager = userManager;
        _hubContext = hubContext;
        _presenceTracker = presenceTracker;
        _botService = botService;
        _notificationService = notificationService;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<GamesController>.Instance;
        _botTypeCatalog = botTypeCatalog ?? new Imperial2030.Server.Services.BotTypeCatalog();
        _gameLocks = gameLocks ?? Imperial2030.Server.Services.GameLockManager.Shared;
        _snapshotCache = snapshotCache;
        _rankingsService = rankingsService;
    }

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static IQueryable<GameDto> ProjectToGameDto(IQueryable<Game> query, string? currentUserId) =>
        query.Select(g => new GameDto
        {
            Id = g.Id,
            Name = g.Name,
            Status = g.Status,
            CreatedAt = g.CreatedAt,
            FinishedAt = g.FinishedAt,
            PlayerCount = g.Players.Count,
            MaxPlayers = g.MaxPlayers,
            IsPrivate = g.IsPrivate,
            VariantBonusOnlyForTaxIncreases = g.VariantBonusOnlyForTaxIncreases,
            // Null-guarded: an anonymous caller has no id, and bots have a null UserId, so an
            // unguarded comparison would match every bot player.
            JoinCode = currentUserId != null && g.Players.Any(p => p.UserId == currentUserId && p.IsHost) ? g.JoinCode : null,
            IsCurrentUserInGame = currentUserId != null && g.Players.Any(p => p.UserId == currentUserId),
            IsCurrentUserHost = currentUserId != null && g.Players.Any(p => p.IsHost && p.UserId == currentUserId),
            HostName = g.Players.Where(p => p.IsHost).Select(p => !string.IsNullOrEmpty(p.BotName) ? p.BotName : (p.User != null ? p.User.UserName : null)).FirstOrDefault(),
            MaxPower = g.NationStates.Any() ? g.NationStates.Max(ns => ns.Power) : 0,
            TurnCount = g.TurnCount,
            WinnerName = g.WinnerName,
            IsPaused = g.IsPaused,
            IsAllBots = g.Players.Any() && g.Players.All(p => p.IsBot),
            AllowSeatTakeover = g.AllowSeatTakeover,
            OpenSeatCount = g.AllowSeatTakeover && g.Status == GameStatus.InProgress
                ? g.Players.Count(p => p.IsBot)
                : 0
        });

    private void PopulateActivePlayerCounts(IEnumerable<GameDto> items)
    {
        foreach (var item in items)
        {
            item.ActivePlayerCount = item.Status == GameStatus.InProgress
                ? _presenceTracker.GetActivePlayerCount(item.Id.ToString())
                : 0;
        }
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<ActionResult<IEnumerable<GameDto>>> GetGames(CancellationToken cancellationToken = default)
    {
        var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        // Two-stage capped query: keeps the legacy unpaged endpoint O(1) via IX_Games_CreatedAt so an
        // anonymous caller cannot trigger an unbounded full-table scan + correlated subqueries across
        // tens of thousands of games. Callers needing full browsing should use GET /api/games/paged.
        var recentIds = await _context.Games.AsNoTracking()
            .OrderByDescending(g => g.CreatedAt)
            .ThenByDescending(g => g.Id)
            .Take(GameConstants.MaxUnpagedGamesLimit)
            .Select(g => g.Id)
            .ToListAsync(cancellationToken);

        if (recentIds.Count == 0)
        {
            return new List<GameDto>();
        }

        var items = await ProjectToGameDto(
                _context.Games.AsNoTracking().Where(g => recentIds.Contains(g.Id)),
                currentUserId)
            .ToListAsync(cancellationToken);

        var orderById = new Dictionary<Guid, int>(recentIds.Count);
        for (int i = 0; i < recentIds.Count; i++)
        {
            orderById[recentIds[i]] = i;
        }
        items.Sort((a, b) => orderById[a.Id].CompareTo(orderById[b.Id]));
        PopulateActivePlayerCounts(items);

        return items;
    }

    [HttpGet("paged")]
    [AllowAnonymous]
    public async Task<ActionResult<PagedResult<GameDto>>> GetPagedGames(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = GameConstants.DefaultLobbyPageSize,
        [FromQuery] bool includeLobby = true,
        [FromQuery] bool includeInProgress = true,
        [FromQuery] bool includeFinished = true,
        [FromQuery] bool onlyMine = false,
        [FromQuery] string? search = null,
        [FromQuery] bool onlyActive = false,
        [FromQuery] string? player = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = pageSize <= 0
            ? GameConstants.DefaultLobbyPageSize
            : Math.Min(pageSize, GameConstants.MaxLobbyPageSize);

        var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var allowedStatuses = new List<GameStatus>(3);
        if (includeLobby) allowedStatuses.Add(GameStatus.Lobby);
        if (includeInProgress) allowedStatuses.Add(GameStatus.InProgress);
        if (includeFinished) allowedStatuses.Add(GameStatus.Finished);

        if (allowedStatuses.Count == 0 || (onlyMine && currentUserId == null) || (onlyActive && !includeInProgress))
        {
            return new PagedResult<GameDto>
            {
                Items = new List<GameDto>(),
                TotalCount = 0,
                Page = page,
                PageSize = pageSize
            };
        }

        HashSet<Guid>? activeGameIds = null;
        if (onlyActive)
        {
            activeGameIds = _presenceTracker.GetActiveGameIds();
            if (activeGameIds.Count == 0)
            {
                return new PagedResult<GameDto>
                {
                    Items = new List<GameDto>(),
                    TotalCount = 0,
                    Page = page,
                    PageSize = pageSize
                };
            }
        }

        IQueryable<Game> baseQuery = _context.Games.AsNoTracking();

        if (activeGameIds != null)
        {
            baseQuery = baseQuery.Where(g => g.Status == GameStatus.InProgress && activeGameIds.Contains(g.Id));
        }
        else if (allowedStatuses.Count == 1)
        {
            var singleStatus = allowedStatuses[0];
            baseQuery = baseQuery.Where(g => g.Status == singleStatus);
        }
        else if (allowedStatuses.Count < 3)
        {
            baseQuery = baseQuery.Where(g => allowedStatuses.Contains(g.Status));
        }

        if (onlyMine)
        {
            baseQuery = baseQuery.Where(g => g.Players.Any(p => p.UserId == currentUserId));
        }

        var trimmedSearch = search?.Trim();
        if (!string.IsNullOrEmpty(trimmedSearch))
        {
            var likePattern = $"%{EscapeLikePattern(trimmedSearch)}%";
            // PostgreSQL LIKE is case-sensitive, whereas SQLite and SQL Server are case-insensitive.
            baseQuery = _context.Database.IsNpgsql()
                ? baseQuery.Where(g => EF.Functions.ILike(g.Name, likePattern, "\\"))
                : baseQuery.Where(g => EF.Functions.Like(g.Name, likePattern, "\\"));
        }

        var trimmedPlayer = player?.Trim();
        if (!string.IsNullOrEmpty(trimmedPlayer))
        {
            var playerLikePattern = $"%{EscapeLikePattern(trimmedPlayer)}%";
            // Match human players by UserName (requiring !IsBot so throwaway import accounts linked via
            // UserId never produce false hits), and bot/imported players by BotName or BotType.
            baseQuery = _context.Database.IsNpgsql()
                ? baseQuery.Where(g => g.Players.Any(p =>
                    (!p.IsBot && p.User != null && p.User.UserName != null && EF.Functions.ILike(p.User.UserName, playerLikePattern, "\\"))
                    || (p.IsBot && (
                        (p.BotName != null && EF.Functions.ILike(p.BotName, playerLikePattern, "\\"))
                        || (p.BotType != null && EF.Functions.ILike(p.BotType, playerLikePattern, "\\"))))))
                : baseQuery.Where(g => g.Players.Any(p =>
                    (!p.IsBot && p.User != null && p.User.UserName != null && EF.Functions.Like(p.User.UserName, playerLikePattern, "\\"))
                    || (p.IsBot && (
                        (p.BotName != null && EF.Functions.Like(p.BotName, playerLikePattern, "\\"))
                        || (p.BotType != null && EF.Functions.Like(p.BotType, playerLikePattern, "\\"))))));
        }

        var totalCount = await baseQuery.CountAsync(cancellationToken);
        if (totalCount == 0)
        {
            return new PagedResult<GameDto>
            {
                Items = new List<GameDto>(),
                TotalCount = 0,
                Page = page,
                PageSize = pageSize
            };
        }

        // Game.Status is stored via enum-to-string conversion on relational databases ("Lobby" >
        // "InProgress" > "Finished" alphabetically — the exact reverse of the enum's numeric order
        // Lobby=0, InProgress=1, Finished=2). Ordering directly by Status DESC on relational
        // providers lets the (Status, CreatedAt) B-tree index satisfy the query via a backward
        // index scan instead of a full-table CASE WHEN sort; non-relational providers (InMemory)
        // compare the enum's integer value so ascending preserves the same Lobby -> InProgress -> Finished order.
        IOrderedQueryable<Game> orderedQuery = (allowedStatuses.Count == 1 || onlyActive)
            ? baseQuery
                .OrderByDescending(g => g.CreatedAt)
                .ThenByDescending(g => g.Id)
            : _context.Database.IsRelational()
                ? baseQuery
                    .OrderByDescending(g => g.Status)
                    .ThenByDescending(g => g.CreatedAt)
                    .ThenByDescending(g => g.Id)
                : baseQuery
                    .OrderBy(g => g.Status)
                    .ThenByDescending(g => g.CreatedAt)
                    .ThenByDescending(g => g.Id);

        // Two-stage query: fetch only the current page's IDs first so the correlated subqueries in
        // ProjectToGameDto run for at most PageSize rows instead of every game in the database.
        var pageIds = await orderedQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(g => g.Id)
            .ToListAsync(cancellationToken);

        if (pageIds.Count == 0)
        {
            return new PagedResult<GameDto>
            {
                Items = new List<GameDto>(),
                TotalCount = totalCount,
                Page = page,
                PageSize = pageSize
            };
        }

        var items = await ProjectToGameDto(
                _context.Games.AsNoTracking().Where(g => pageIds.Contains(g.Id)),
                currentUserId)
            .ToListAsync(cancellationToken);

        var orderById = new Dictionary<Guid, int>(pageIds.Count);
        for (int i = 0; i < pageIds.Count; i++)
        {
            orderById[pageIds[i]] = i;
        }
        items.Sort((a, b) => orderById[a.Id].CompareTo(orderById[b.Id]));
        PopulateActivePlayerCounts(items);

        return new PagedResult<GameDto>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    [HttpPost]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<GameDto>> CreateGame([FromBody] CreateGameRequest req)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        var game = new Game
        {
            Name = req.Name,
            MaxPlayers = req.MaxPlayers,
            IsPrivate = req.IsPrivate,
            JoinCode = req.IsPrivate ? GenerateJoinCode() : null,
            VariantBonusOnlyForTaxIncreases = req.VariantBonusOnlyForTaxIncreases
        };
        _context.Games.Add(game);

        var player = new Player
        {
            GameId = game.Id,
            UserId = userId,
            IsHost = true
        };
        _context.Players.Add(player);

        await _context.SaveChangesAsync();

        var gameDto = new GameDto
        {
            Id = game.Id,
            Name = game.Name,
            Status = game.Status,
            CreatedAt = game.CreatedAt,
            FinishedAt = game.FinishedAt,
            WinnerName = game.WinnerName,
            PlayerCount = 1,
            MaxPlayers = game.MaxPlayers,
            IsPrivate = game.IsPrivate,
            JoinCode = game.JoinCode,
            MaxPower = game.NationStates.Any() ? game.NationStates.Max(ns => ns.Power) : 0,
            TurnCount = game.TurnCount,
            VariantBonusOnlyForTaxIncreases = game.VariantBonusOnlyForTaxIncreases,
            IsPaused = game.IsPaused,
            // The creator is, by construction, the sole player and the host.
            IsCurrentUserInGame = true,
            IsCurrentUserHost = true,
            HostName = User.Identity?.Name
        };

        // Broadcast a caller-neutral copy to the lobby so other connected clients never receive the
        // creator's private JoinCode or host/membership flags.
        var broadcastDto = new GameDto
        {
            Id = gameDto.Id,
            Name = gameDto.Name,
            Status = gameDto.Status,
            CreatedAt = gameDto.CreatedAt,
            FinishedAt = gameDto.FinishedAt,
            WinnerName = gameDto.WinnerName,
            PlayerCount = gameDto.PlayerCount,
            MaxPlayers = gameDto.MaxPlayers,
            IsPrivate = gameDto.IsPrivate,
            JoinCode = null,
            MaxPower = gameDto.MaxPower,
            TurnCount = gameDto.TurnCount,
            VariantBonusOnlyForTaxIncreases = gameDto.VariantBonusOnlyForTaxIncreases,
            IsPaused = gameDto.IsPaused,
            IsCurrentUserInGame = false,
            IsCurrentUserHost = false,
            HostName = gameDto.HostName,
            IsAllBots = gameDto.IsAllBots
        };

        await _hubContext.Clients.All.SendAsync("GameCreated", broadcastDto);

        return CreatedAtAction(nameof(GetGames), new { id = game.Id }, gameDto);
    }

    [HttpPost("{gameId}/join")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> JoinGame(Guid gameId, [FromBody] JoinGameRequest? req)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.Games.Include(g => g.Players).FirstOrDefaultAsync(g => g.Id == gameId);
        if (game == null) return NotFound();

        if (game.Status != GameStatus.Lobby)
            return BadRequest("Game has already started or is finished.");

        if (game.Players.Any(p => p.UserId == userId))
            return BadRequest("You are already in this game.");

        if (game.Players.Count >= game.MaxPlayers)
            return BadRequest("Game is full.");

        if (game.IsPrivate)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.JoinCode) || !string.Equals(req.JoinCode, game.JoinCode, StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Invalid join code provided for a private game.");
            }
        }

        var player = new Player
        {
            GameId = game.Id,
            UserId = userId,
            IsHost = false
        };
        _context.Players.Add(player);
        GameLogger.LogJoinGame(_context, game, User.Identity?.Name ?? GameConstants.SystemPlayerName);
        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);

        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);

        return Ok();
    }

    [HttpPost("{gameId}/leave")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> LeaveGame(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        if (game.Status == GameStatus.Finished || game.Status == GameStatus.InProgress)
        {
            return BadRequest("Cannot leave a game that has already started. It remains in your history.");
        }

        var player = game.Players.FirstOrDefault(p => p.UserId == userId);
        if (player == null) return BadRequest("You are not in this game.");

        // Clear assets (FK constraints)
        foreach (var bond in game.Bonds.Where(b => b.HolderId == player.Id))
        {
            bond.HolderId = null;
            // bond.Holder = null; // EF should handle this via ID
            _context.Entry(bond).State = EntityState.Modified;
        }

        foreach (var ns in game.NationStates.Where(n => n.ControllerId == player.Id))
        {
            ns.ControllerId = null;
            // ns.Controller = null;
            _context.Entry(ns).State = EntityState.Modified;
        }

        // Must save these changes before removing player? 
        // Or EF can figure it out in one transaction if we nullify first.

        // Remove player from the DB context
        _context.Players.Remove(player);
        // Also remove from the in-memory collection so .Any() evaluates correctly
        game.Players.Remove(player);

        bool hasHumanPlayers = game.Players.Any(p => !p.IsBot);

        if (!hasHumanPlayers && game.Status != GameStatus.Finished)
        {
            await _context.GameActions.Where(a => a.GameId == gameId).ExecuteDeleteAsync();
            _context.Bonds.RemoveRange(game.Bonds);
            _context.NationStates.RemoveRange(game.NationStates);
            _context.TerritoryStates.RemoveRange(game.TerritoryStates);
            _context.Units.RemoveRange(game.Units);
            _context.Players.RemoveRange(game.Players);
            _context.Games.Remove(game);
            await _context.SaveChangesAsync();
        }
        else
        {
            // If the player was the host, assign a new host if there are other players
            if (player.IsHost)
            {
                var newHost = game.Players.FirstOrDefault(p => !p.IsBot) ?? game.Players.FirstOrDefault();
                if (newHost != null)
                {
                    newHost.IsHost = true;
                    _context.Entry(newHost).State = EntityState.Modified;
                }
            }

            GameLogger.LogLeaveGame(_context, game, User.Identity?.Name ?? GameConstants.SystemPlayerName);
            await _context.SaveChangesAsync();
        }

        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);

        return Ok();
    }

    [HttpDelete("{gameId}")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> DeleteGame(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        // Imported (and bot-vs-bot exhibition) games have no real human host — the importer never gets a
        // Player row of their own — so the normal host-only check can never pass for them. Any signed-in,
        // non-guest user may delete an all-bot game instead; a game with any real player still requires
        // being that player and being the host.
        bool isAllBotGame = game.Players.Any() && game.Players.All(p => p.IsBot);
        if (!isAllBotGame)
        {
            var player = game.Players.FirstOrDefault(p => p.UserId == userId);
            if (player == null || !player.IsHost) return Forbid();
        }

        if (game.Status == GameStatus.Finished && game.IsRankingProcessed && _rankingsService != null)
        {
            await _rankingsService.RevertDeletedGameAsync(_context, game);
        }

        await _context.GameActions.Where(a => a.GameId == gameId).ExecuteDeleteAsync();

        _context.Bonds.RemoveRange(game.Bonds);
        _context.NationStates.RemoveRange(game.NationStates);
        _context.TerritoryStates.RemoveRange(game.TerritoryStates);
        _context.Units.RemoveRange(game.Units);
        _context.Players.RemoveRange(game.Players);

        _context.Games.Remove(game);
        await _context.SaveChangesAsync();

        // Nobody disconnects when a game is deleted, so PresenceTracker's per-connection cleanup would
        // never reach this game's entries and they would sit in the singleton for the process lifetime.
        _presenceTracker.RemoveGame(gameId.ToString());
        _snapshotCache?.Invalidate(gameId);
        _rankingsService?.InvalidateCache();

        await _hubContext.Clients.All.SendAsync("GameDeleted", gameId);
        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);
        return Ok();
    }

    [HttpGet("{gameId}")]
    [AllowAnonymous]
    public async Task<ActionResult<GameDetailDto>> GetGame(Guid gameId, [FromQuery] long? sinceActionIndex = null)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        GameDetailDto? dto;

        if (_snapshotCache != null)
        {
            if (!_snapshotCache.TryGet(gameId, out var snapshot) || snapshot == null)
            {
                const int maxSnapshotLoadAttempts = 2;
                for (int attempt = 0; attempt < maxSnapshotLoadAttempts; attempt++)
                {
                    long version = _snapshotCache.CaptureVersion(gameId);
                    var game = await _context.LoadGameBoardNoTrackingAsync(gameId);
                    if (game == null) return NotFound();

                    var (recentActions, hasAllActions) = await _context.LoadRecentActionsAsync(
                        gameId,
                        Imperial2030.Server.Services.GameSnapshotCache.RecentActionsTailSize);
                    var baseDto = GameDetailDtoBuilder.Build(game, userId: null, _context, presence: null);
                    baseDto.Actions = new List<GameActionDto>();

                    var candidate = new Imperial2030.Server.Services.CachedGameSnapshot(
                        baseDto,
                        game.JoinCode,
                        recentActions,
                        hasAllActions);
                    snapshot = candidate;

                    if (_snapshotCache.TrySet(gameId, version, candidate))
                    {
                        break;
                    }

                    // A write invalidated this game while our DB queries were in flight; avoid caching
                    // or serving a potentially torn board+actions read and reload once.
                    if (_snapshotCache.TryGet(gameId, out var fresher) && fresher != null)
                    {
                        snapshot = fresher;
                        break;
                    }
                }
            }

            if (!Imperial2030.Server.Services.GameSnapshotCache.TrySliceRecentActions(snapshot!, sinceActionIndex, out var actions))
            {
                actions = await _context.LoadActionsSinceAsync(gameId, sinceActionIndex);
            }

            dto = Imperial2030.Server.Services.GameSnapshotCache.MaterializeForCaller(snapshot!, userId, _presenceTracker, actions);
        }
        else
        {
            var game = await _context.LoadGameBoardNoTrackingAsync(gameId);
            if (game == null) return NotFound();

            dto = BuildGameDetailDto(game, userId);
            dto.Actions = await _context.LoadActionsSinceAsync(gameId, sinceActionIndex);
        }

        if (dto.Status == GameStatus.InProgress)
        {
            bool botTurn = false;
            if (dto.IsInvestorTurn && dto.ActingPlayerId.HasValue)
            {
                var actor = dto.Players.FirstOrDefault(p => p.Id == dto.ActingPlayerId);
                if (actor != null && actor.IsBot) botTurn = true;
            }
            else if (!dto.IsInvestorTurn)
            {
                var ns = dto.NationStates.FirstOrDefault(n => n.Nation == dto.CurrentTurnNation);
                if (ns?.ControllerId != null)
                {
                    var controller = dto.Players.FirstOrDefault(p => p.Id == ns.ControllerId);
                    if (controller != null && controller.IsBot) botTurn = true;
                }
            }

            if (!botTurn && dto.PendingBattleTerritoryId != null && dto.PendingBattleDefenders.Any())
            {
                var botDefenders = dto.PendingBattleDefenders.Where(nation =>
                {
                    var ns = dto.NationStates.FirstOrDefault(n => n.Nation == nation);
                    if (ns == null || ns.ControllerId == null) return false;
                    var controller = dto.Players.FirstOrDefault(p => p.Id == ns.ControllerId);
                    return controller != null && controller.IsBot;
                }).ToList();
                if (botDefenders.Any()) botTurn = true;
            }

            if (!botTurn && dto.PendingSwissBankForceNation != null && dto.PendingSwissBankResponders.Any())
            {
                var botResponders = dto.PendingSwissBankResponders.Select(id => dto.Players.FirstOrDefault(p => p.Id == id)).Where(p => p != null && p.IsBot).ToList();
                if (botResponders.Any()) botTurn = true;
            }

            if (botTurn)
            {
                _botService.TriggerBotTurn(gameId);
            }
        }

        return dto;
    }

    // The projection lives in GameDetailDtoBuilder so ReplaySessionManager can build the same DTO shape
    // for an in-memory replay session. Excludes GetGame's post-build bot-turn trigger, which only makes
    // sense for a real, persisted game.
    internal GameDetailDto BuildGameDetailDto(Game game, string? userId) => GameDetailDtoBuilder.Build(game, userId, _context, _presenceTracker);

    [HttpGet("{gameId}/export")]
    [AllowAnonymous]
    public async Task<IActionResult> ExportGame(Guid gameId)
    {
        var game = await _context.Games.Include(g => g.Actions).AsSplitQuery().FirstOrDefaultAsync(g => g.Id == gameId);
        if (game == null) return NotFound();
        if (game.Status != GameStatus.Finished) return BadRequest("Only finished games can be exported.");

        var json = GameExportBuilder.ToJson(game);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        var safeName = string.Join("_", game.Name.Split(Path.GetInvalidFileNameChars()));
        return File(bytes, "application/json", $"{safeName}_{game.Id}.json");
    }

    // Never stacks a repeat " (Imported)" suffix (a game can be exported and re-imported any number of
    // times — export doesn't care whether its source was itself an import) and always fits within
    // Game.Name's [MaxLength(50)], truncating the original name rather than the suffix so the result stays
    // recognizable as an import. Without this, each import/export cycle grew the name by " (Imported)"
    // until it overflowed the column and every subsequent import of that lineage failed outright.
    private static string BuildImportedGameName(string? originalGameName)
    {
        const string suffix = " (Imported)";
        const int maxNameLength = GameConstants.MaxGameNameLength;
        string baseName = string.IsNullOrWhiteSpace(originalGameName) ? "Imported Game" : originalGameName.Trim();
        if (baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return baseName.Length > maxNameLength ? baseName[..maxNameLength] : baseName;
        }
        string name = baseName + suffix;
        if (name.Length <= maxNameLength) return name;
        int keep = Math.Max(0, maxNameLength - suffix.Length);
        return baseName[..Math.Min(keep, baseName.Length)] + suffix;
    }

    [HttpPost("import")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<GameDto>> ImportGame([FromBody] GameExportDto import)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        if (import?.Actions == null || import.Actions.Count == 0) return BadRequest("Import file has no actions.");

        var orderedActions = import.Actions.OrderBy(a => a.OrderIndex).ToList();
        var startGameAction = orderedActions.FirstOrDefault(a => a.ActionType == "StartGame");
        if (startGameAction == null || string.IsNullOrEmpty(startGameAction.Metadata))
        {
            return BadRequest("Import file is missing its StartGame roster/setup metadata (exported from an older server version?).");
        }

        GameSetupMetadata? setupMeta;
        try
        {
            setupMeta = JsonSerializer.Deserialize<GameSetupMetadata>(startGameAction.Metadata, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return BadRequest("Could not parse the StartGame action's metadata.");
        }
        if (setupMeta == null || setupMeta.Players.Count < 2 || setupMeta.NationDistribution.Count == 0)
        {
            return BadRequest("Import file's roster/nation-distribution snapshot is missing or incomplete.");
        }

        var rosterIds = setupMeta.Players.Select(p => p.PlayerId).ToHashSet();
        if (setupMeta.NationDistribution.Values.Any(pid => !rosterIds.Contains(pid)))
        {
            return BadRequest("Nation distribution references a player not present in the roster snapshot.");
        }

        var newGameId = Guid.NewGuid();

        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        if (_context.Database.IsRelational())
        {
            transaction = await _context.Database.BeginTransactionAsync();
        }

        try
        {
            var newGame = new Game
            {
                Id = newGameId,
                Name = BuildImportedGameName(import.OriginalGameName),
                Status = GameStatus.Lobby,
                MaxPlayers = setupMeta.MaxPlayers > 0 ? setupMeta.MaxPlayers : setupMeta.Players.Count,
                // An imported game is a finished, all-bot replay archive with throwaway accounts (no real user
                // is ever a member or host), so preserving IsPrivate = true locks everyone — including the
                // importer — out of watching or forking it.
                IsPrivate = false,
                VariantBonusOnlyForTaxIncreases = setupMeta.VariantBonusOnlyForTaxIncreases
            };
            _context.Games.Add(newGame);
            await _context.SaveChangesAsync();

            // Kept non-bot for the duration of replay below — see GameSetupHelper.ReconstructRosterAndSetupAsync
            // for why, and for why each player gets a real, throwaway ApplicationUser (never logged into) as
            // its UserId rather than a bare placeholder string. Flipped to a real, non-interactive bot once
            // replay succeeds; UserId is left pointing at that throwaway account permanently (satisfying the
            // FK — nothing ever surfaces it as a real player since every UI surface displays BotName instead).
            await GameSetupHelper.ReconstructRosterAndSetupAsync(_context, newGameId, setupMeta, _userManager, User.Identity?.Name);

            var replayService = new Imperial2030.Server.Services.GameReplayService();
            var replayResult = await replayService.ReplayActionsAsync(_context, newGameId, orderedActions);

            if (!replayResult.Success)
            {
                if (transaction != null) { await transaction.RollbackAsync(); }
                return BadRequest($"Import failed while replaying action #{replayResult.FailedActionOrderIndex} ({replayResult.FailedActionType}): {replayResult.ErrorMessage}");
            }

            // Replay succeeded: the roster can now safely become non-interactive bots (no more replay in
            // flight for BotService to race against) and the game should already be Finished as a natural
            // consequence of replaying a source game whose own action log ended in a finished state.
            var importedPlayers = await _context.Players.Where(p => p.GameId == newGameId).ToListAsync();
            foreach (var p in importedPlayers)
            {
                p.IsBot = true;
            }
            var finalGame = await _context.Games.FirstAsync(g => g.Id == newGameId);
            if (finalGame.Status != GameStatus.Finished)
            {
                return BadRequest($"Import replayed successfully but the resulting game is '{finalGame.Status}', not Finished — the source export may be incomplete.");
            }
            // WinnerName was already computed and saved mid-replay (inside the replayed Taxation/EndGame
            // action, via GameHelper.SetWinnerNameAsync -> PlayerHelper.GetPlayerName) while every player was
            // still IsBot = false to keep BotService from racing the replay — GetPlayerName's non-bot branch
            // falls back to the throwaway ApplicationUser's UserName in that state, not the intended BotName.
            // Recompute now that IsBot is correctly true for the whole roster.
            await finalGame.SetWinnerNameAsync(_context);
            await _context.SaveChangesAsync();

            if (_rankingsService != null)
            {
                await _rankingsService.RecordFinishedGameAsync(_context, finalGame);
            }

            if (transaction != null) { await transaction.CommitAsync(); }
            _rankingsService?.InvalidateCache();

            var dto = new GameDto
            {
                Id = finalGame.Id,
                Name = finalGame.Name,
                Status = finalGame.Status,
                CreatedAt = finalGame.CreatedAt,
                FinishedAt = finalGame.FinishedAt,
                WinnerName = finalGame.WinnerName,
                PlayerCount = importedPlayers.Count,
                MaxPlayers = finalGame.MaxPlayers,
                IsPrivate = finalGame.IsPrivate,
                VariantBonusOnlyForTaxIncreases = finalGame.VariantBonusOnlyForTaxIncreases,
                IsPaused = finalGame.IsPaused,
                // An imported game is all bots; the importer never becomes a player in it.
                IsCurrentUserInGame = false,
                IsCurrentUserHost = false,
                HostName = importedPlayers.FirstOrDefault(p => p.IsHost)?.BotName,
                IsAllBots = true
            };
            return Ok(dto);
        }
        catch (Exception ex)
        {
            if (transaction != null) { await transaction.RollbackAsync(); }
            _logger.LogError(ex, "ImportGame failed");
            return StatusCode(500, ErrorResponses.Internal(HttpContext?.TraceIdentifier));
        }
    }

    // --- "Start Replay": paced, in-memory playback of any finished game's own action log (Server/Services/
    // ReplaySessionManager.cs). Never touches this game's real rows — only ever reads its Actions. ---

    [HttpPost("{gameId}/replay/start")]
    [AllowAnonymous]
    // ReplaySessionManager's caps bound how many sessions one caller may HOLD; this bounds how fast they
    // can churn them. Without it, start/stop/start stays under the cap forever while costing a full
    // source-game load and reseed on every cycle.
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Imperial2030.Server.Configuration.RateLimitPolicies.Replay)]
    public async Task<IActionResult> StartReplay(Guid gameId, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        // Capacity is decided FIRST, before the source game and its entire action log are loaded and
        // projected into DTOs below. This endpoint is [AllowAnonymous], so if admission were checked after
        // that work, every rejected request would still cost a multi-collection query and thousands of
        // allocations — the cap would protect memory while leaving the database open to the same flood.
        var ownerKey = ReplayOwnerKey();
        var admission = replaySessionManager.CheckAdmission(ownerKey);
        if (admission != Imperial2030.Server.Services.ReplayAdmission.Accepted)
        {
            return ReplayCapacityResponse(admission);
        }

        var sourceGame = await _context.Games.Include(g => g.Actions).AsSplitQuery().FirstOrDefaultAsync(g => g.Id == gameId);
        if (sourceGame == null) return NotFound();
        if (sourceGame.Status != GameStatus.Finished) return BadRequest("Only finished games can be replayed.");

        var orderedActions = sourceGame.Actions.OrderBy(a => a.OrderIndex).ThenBy(a => a.Timestamp).Select(a => new GameActionDto
        {
            Id = a.Id,
            OrderIndex = a.OrderIndex,
            Timestamp = a.Timestamp,
            PlayerName = a.PlayerName,
            Nation = a.Nation,
            ActionType = a.ActionType,
            Message = a.Message,
            Metadata = a.Metadata ?? string.Empty
        }).ToList();

        var startGameAction = orderedActions.FirstOrDefault(a => a.ActionType == "StartGame");
        if (startGameAction == null || string.IsNullOrEmpty(startGameAction.Metadata))
        {
            return BadRequest("This game predates the roster/setup snapshot needed for replay.");
        }

        GameSetupMetadata? setupMeta;
        try
        {
            setupMeta = JsonSerializer.Deserialize<GameSetupMetadata>(startGameAction.Metadata, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return BadRequest("Could not parse the StartGame action's metadata.");
        }
        if (setupMeta == null || setupMeta.Players.Count < 2 || setupMeta.NationDistribution.Count == 0)
        {
            return BadRequest("Roster/nation-distribution snapshot is missing or incomplete.");
        }

        // Re-checked inside StartReplayAsync under its admission lock — the check above is only an early-out,
        // and capacity can legitimately fill between the two.
        var start = await replaySessionManager.StartReplayAsync(sourceGame, orderedActions, setupMeta, ownerKey);
        if (start.Admission != Imperial2030.Server.Services.ReplayAdmission.Accepted || start.SessionId == null)
        {
            return ReplayCapacityResponse(start.Admission);
        }

        return Ok(start.SessionId.Value);
    }

    /// <summary>
    /// Identifies a caller for per-caller replay capacity. Uses the transport-level remote address and
    /// deliberately ignores X-Forwarded-For, which a client can set freely — honouring it would hand an
    /// attacker a fresh budget per request. Same trade-off and the same reverse-proxy caveat as the auth
    /// rate limiter; see AuthSecurity.
    /// </summary>
    private string ReplayOwnerKey() =>
        ResolveReplayOwnerKey(User, HttpContext?.Connection.RemoteIpAddress?.ToString());

    /// <summary>
    /// Identifies a caller for per-caller replay capacity.
    ///
    /// Prefers the authenticated identity, falling back to the transport-level remote address only when
    /// there is none. Keying on the address alone was wrong in deployment: behind a reverse proxy that
    /// does not rewrite the connection address (nginx on the VPS), every caller collapses into ONE owner
    /// and shares a single five-session budget — a signed-in user was refused with "You already have the
    /// maximum number of replay sessions open" because unrelated traffic had consumed it.
    ///
    /// An identity is safe to trust here in a way a header is not: the server minted and signature-checked
    /// the token it came from, whereas X-Forwarded-For is attacker-controlled and honouring it would hand
    /// out a fresh budget per request. Guests carry a token too, so they are keyed per guest rather than
    /// lumped together.
    ///
    /// Genuinely anonymous callers (the Vue viewer, which sends no token) still share one bucket per
    /// address, and therefore one bucket in total behind a proxy. That is deliberate: an unauthenticated
    /// flood is precisely what the per-caller cap exists to blunt, and ReplaySessionManager's global
    /// MaxConcurrentSessions is the backstop that actually protects the process. The prefixes keep the two
    /// namespaces distinct so a user id shaped like an address cannot land in that address's bucket.
    /// </summary>
    internal static string ResolveReplayOwnerKey(System.Security.Claims.ClaimsPrincipal? user, string? remoteAddress)
    {
        var userId = user?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrEmpty(userId)) return $"user:{userId}";

        return $"ip:{remoteAddress ?? "unknown"}";
    }

    private ObjectResult ReplayCapacityResponse(Imperial2030.Server.Services.ReplayAdmission admission)
    {
        string message = admission == Imperial2030.Server.Services.ReplayAdmission.CallerAtCapacity
            ? "You already have the maximum number of replay sessions open. Close one and try again."
            : "The server is running its maximum number of replay sessions. Please try again shortly.";

        return StatusCode(StatusCodes.Status429TooManyRequests, message);
    }

    [HttpGet("replay/{replaySessionId}")]
    [AllowAnonymous]
    public ActionResult<ReplayStateDto> GetReplayState(Guid replaySessionId, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        var session = replaySessionManager.Get(replaySessionId);
        if (session == null) return NotFound();

        return Ok(new ReplayStateDto
        {
            ReplaySessionId = session.Id,
            SourceGameId = session.SourceGameId,
            CurrentActionIndex = session.CurrentActionIndex,
            TotalActions = session.Actions.Count,
            IsPaused = session.IsPaused,
            PacingMs = session.PacingMs,
            IsComplete = session.IsComplete,
            ErrorMessage = session.ErrorMessage,
            Game = session.LatestSnapshot
        });
    }

    /// <summary>
    /// Sets the playback speed (delay between actions) for one replay session. The requested value is
    /// normalized server-side onto the allowed range/step, and the applied value is returned so the
    /// client shows what actually took effect rather than what it asked for.
    /// </summary>
    [HttpPost("replay/{replaySessionId}/speed")]
    [AllowAnonymous]
    public IActionResult SetReplaySpeed(Guid replaySessionId, [FromQuery] int pacingMs, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        var applied = replaySessionManager.SetSpeed(replaySessionId, pacingMs);
        if (applied == null) return NotFound();
        return Ok(new { PacingMs = applied.Value });
    }

    [HttpPost("replay/{replaySessionId}/pause")]
    [AllowAnonymous]
    public IActionResult PauseReplay(Guid replaySessionId, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        if (replaySessionManager.Get(replaySessionId) == null) return NotFound();
        replaySessionManager.Pause(replaySessionId);
        return Ok();
    }

    [HttpPost("replay/{replaySessionId}/resume")]
    [AllowAnonymous]
    public IActionResult ResumeReplay(Guid replaySessionId, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        if (replaySessionManager.Get(replaySessionId) == null) return NotFound();
        replaySessionManager.Resume(replaySessionId);
        return Ok();
    }

    [HttpPost("replay/{replaySessionId}/reset")]
    [AllowAnonymous]
    public async Task<IActionResult> ResetReplay(Guid replaySessionId, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        var reset = await replaySessionManager.ResetAsync(replaySessionId);
        if (!reset) return NotFound();
        return Ok();
    }

    /// <summary>
    /// Jumps a replay session directly to the requested 0-based action index (clamped server-side to
    /// the session's action range) and returns the index actually applied once its snapshot is ready.
    /// </summary>
    [HttpPost("replay/{replaySessionId}/seek")]
    [AllowAnonymous]
    public async Task<IActionResult> SeekReplay(Guid replaySessionId, [FromQuery] int actionIndex, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        var applied = await replaySessionManager.SeekAsync(replaySessionId, actionIndex);
        if (applied == null) return NotFound();
        return Ok(new { ActionIndex = applied.Value });
    }

    private static string BuildForkedGameName(string? customName, string? originalGameName, int oneBasedActionNumber)
    {
        const int maxNameLength = GameConstants.MaxGameNameLength;
        if (!string.IsNullOrWhiteSpace(customName))
        {
            var trimmed = customName.Trim();
            return trimmed.Length > maxNameLength ? trimmed[..maxNameLength] : trimmed;
        }

        string suffix = $" (Fork #{oneBasedActionNumber})";
        string baseName = string.IsNullOrWhiteSpace(originalGameName) ? "Forked Game" : originalGameName.Trim();
        string full = baseName + suffix;
        if (full.Length <= maxNameLength) return full;
        int keep = Math.Max(0, maxNameLength - suffix.Length);
        return baseName[..Math.Min(keep, baseName.Length)] + suffix;
    }

    private static string FormatForkBotName(PlayerRosterEntry entry, string botType)
    {
        string raw = !string.IsNullOrWhiteSpace(entry.DisplayName)
            ? entry.DisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(entry.BotName) ? entry.BotName.Trim() : "Bot");

        // Strip an existing trailing "(OldBotType)" tag so switching RL-9 -> RL-10 yields "Bot Alpha (RL-10)"
        // rather than stacking "Bot Alpha (RL-9) (RL-10)".
        int openIdx = raw.LastIndexOf(" (", StringComparison.Ordinal);
        if (openIdx > 0 && raw.EndsWith(')'))
        {
            raw = raw[..openIdx].TrimEnd();
        }

        return $"{raw} ({botType})";
    }

    private string ResolveDefaultForkBotType(PlayerRosterEntry entry, IReadOnlyList<string> availableBots)
    {
        if (entry.IsBot && !string.IsNullOrWhiteSpace(entry.BotType)
            && availableBots.Contains(entry.BotType, StringComparer.Ordinal))
        {
            return entry.BotType;
        }
        if (availableBots.Contains(GameConstants.BestRlBotType, StringComparer.Ordinal))
        {
            return GameConstants.BestRlBotType;
        }
        return availableBots.FirstOrDefault() ?? "Default";
    }

    /// <summary>
    /// Creates a new live (InProgress) game forked from a finished game at the specified 0-based action
    /// index, reconstructing the exact board state via <see cref="GameReplayService"/> and assigning the
    /// requested seat to the caller (or all seats to bots). When <see cref="ForkGameRequest.AllowSeatTakeover"/>
    /// is true, the forked game starts paused so other signed-in players can jump into bot seats first.
    /// </summary>
    [HttpPost("{gameId}/fork")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<GameDto>> ForkGame(Guid gameId, [FromBody] ForkGameRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (request == null) return BadRequest("Fork request body is required.");

        var sourceGame = await _context.Games
            .Include(g => g.Players)
            .Include(g => g.Actions)
            .AsSplitQuery()
            .FirstOrDefaultAsync(g => g.Id == gameId);
        if (sourceGame == null) return NotFound();
        if (sourceGame.IsPrivate
            && sourceGame.Players.Any(p => !p.IsBot)
            && !sourceGame.Players.Any(p => !p.IsBot && p.UserId == userId))
        {
            return Forbid();
        }
        if (sourceGame.Status != GameStatus.Finished)
        {
            return BadRequest("Only finished games can be forked from replay.");
        }

        var orderedActions = sourceGame.Actions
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
            .ToList();

        if (orderedActions.Count == 0)
        {
            return BadRequest("Source game has no logged actions.");
        }
        if (request.ActionIndex < 0 || request.ActionIndex >= orderedActions.Count)
        {
            return BadRequest($"ActionIndex must be between 0 and {orderedActions.Count - 1}.");
        }

        var startGameAction = orderedActions.FirstOrDefault(a => a.ActionType == "StartGame");
        if (startGameAction == null || string.IsNullOrEmpty(startGameAction.Metadata))
        {
            return BadRequest("This game predates the roster/setup snapshot needed for forking.");
        }

        GameSetupMetadata? setupMeta;
        try
        {
            setupMeta = JsonSerializer.Deserialize<GameSetupMetadata>(startGameAction.Metadata, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return BadRequest("Could not parse the StartGame action's metadata.");
        }
        if (setupMeta == null || setupMeta.Players.Count < 2 || setupMeta.NationDistribution.Count == 0)
        {
            return BadRequest("Roster/nation-distribution snapshot is missing or incomplete.");
        }

        var rosterInSeatingOrder = setupMeta.Players.OrderBy(p => p.PlayerId).ToList();
        if (request.HumanSeatIndex.HasValue
            && (request.HumanSeatIndex.Value < 0 || request.HumanSeatIndex.Value >= rosterInSeatingOrder.Count))
        {
            return BadRequest($"HumanSeatIndex must be between 0 and {rosterInSeatingOrder.Count - 1}.");
        }

        var availableBots = GetAvailableBotTypes();
        if (request.SeatBotTypes != null)
        {
            foreach (var (seatIdx, requestedBotType) in request.SeatBotTypes)
            {
                if (seatIdx < 0 || seatIdx >= rosterInSeatingOrder.Count)
                {
                    return BadRequest($"SeatBotTypes contains out-of-range seat index {seatIdx}.");
                }
                if (string.IsNullOrWhiteSpace(requestedBotType)
                    || !availableBots.Contains(requestedBotType, StringComparer.Ordinal))
                {
                    return BadRequest($"Unsupported bot type '{requestedBotType}' for seat {seatIdx}.");
                }
            }
        }

        var newGameId = Guid.NewGuid();
        string forkedName = BuildForkedGameName(request.Name, sourceGame.Name, request.ActionIndex + 1);
        string? joinCode = request.IsPrivate ? GenerateJoinCode() : null;

        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        if (_context.Database.IsRelational())
        {
            transaction = await _context.Database.BeginTransactionAsync();
        }

        try
        {
            var newGame = new Game
            {
                Id = newGameId,
                Name = forkedName,
                Status = GameStatus.Lobby,
                MaxPlayers = setupMeta.MaxPlayers > 0 ? setupMeta.MaxPlayers : rosterInSeatingOrder.Count,
                IsPrivate = request.IsPrivate,
                JoinCode = joinCode,
                VariantBonusOnlyForTaxIncreases = setupMeta.VariantBonusOnlyForTaxIncreases,
                AllowSeatTakeover = request.AllowSeatTakeover,
                IsForked = true
            };
            _context.Games.Add(newGame);
            await _context.SaveChangesAsync();

            await GameSetupHelper.ReconstructRosterAndSetupAsync(
                _context, newGameId, setupMeta,
                userManager: null,
                startedBy: User.Identity?.Name,
                persistNullUserIds: true);

            var replayService = new Imperial2030.Server.Services.GameReplayService();
            var replayResult = await replayService.ReplayActionsAsync(
                _context, newGameId, orderedActions,
                stopAfterIndex: request.ActionIndex);

            if (!replayResult.Success)
            {
                if (transaction != null) { await transaction.RollbackAsync(); }
                return BadRequest($"Fork failed while replaying action #{replayResult.FailedActionOrderIndex} ({replayResult.FailedActionType}): {replayResult.ErrorMessage}");
            }

            var forkedGame = await _context.Games.FirstAsync(g => g.Id == newGameId);
            if (forkedGame.Status != GameStatus.InProgress)
            {
                if (transaction != null) { await transaction.RollbackAsync(); }
                return BadRequest("Cannot fork after the game has already finished. Jump to an earlier action first.");
            }

            // Backdate historical prefix actions so GameMap's recent-move animation window does not draw
            // hundreds of pre-fork arrows when players open the forked game.
            var backdatedUtc = DateTime.UtcNow - TimeSpan.FromHours(1);
            var prefixActions = await _context.GameActions.Where(a => a.GameId == newGameId).ToListAsync();
            foreach (var action in prefixActions)
            {
                action.Timestamp = backdatedUtc;
            }

            var forkedPlayers = (await _context.Players.Where(p => p.GameId == newGameId).ToListAsync())
                .GetOrderedPlayers()
                .ToList();

            for (int seatIdx = 0; seatIdx < forkedPlayers.Count; seatIdx++)
            {
                var player = forkedPlayers[seatIdx];
                var originalEntry = rosterInSeatingOrder[seatIdx];

                if (request.HumanSeatIndex.HasValue && seatIdx == request.HumanSeatIndex.Value)
                {
                    player.UserId = userId;
                    player.IsBot = false;
                    player.IsHost = true;
                    player.BotName = null;
                    player.BotType = null;
                }
                else
                {
                    string botType = request.SeatBotTypes != null && request.SeatBotTypes.TryGetValue(seatIdx, out var overrideBot)
                        ? overrideBot
                        : ResolveDefaultForkBotType(originalEntry, availableBots);

                    player.UserId = null;
                    player.IsBot = true;
                    player.IsHost = false;
                    player.BotType = botType;
                    player.BotName = FormatForkBotName(originalEntry, botType);
                }
            }

            // Start paused when open for other players so friends can inspect the board and claim seats
            // before bots move; the host resumes once everyone is seated.
            if (request.AllowSeatTakeover)
            {
                forkedGame.IsPaused = true;
            }

            await _context.SaveChangesAsync();
            if (transaction != null) { await transaction.CommitAsync(); }

            int maxPower = await _context.NationStates
                .Where(ns => ns.GameId == newGameId)
                .Select(ns => (int?)ns.Power)
                .MaxAsync() ?? 0;

            bool isAllBots = forkedPlayers.All(p => p.IsBot);
            int openSeatCount = forkedGame.AllowSeatTakeover ? forkedPlayers.Count(p => p.IsBot) : 0;
            string? hostName = request.HumanSeatIndex.HasValue
                ? User.Identity?.Name
                : null;

            var dto = new GameDto
            {
                Id = forkedGame.Id,
                Name = forkedGame.Name,
                Status = forkedGame.Status,
                CreatedAt = forkedGame.CreatedAt,
                FinishedAt = forkedGame.FinishedAt,
                WinnerName = forkedGame.WinnerName,
                PlayerCount = forkedPlayers.Count,
                MaxPlayers = forkedGame.MaxPlayers,
                IsPrivate = forkedGame.IsPrivate,
                JoinCode = request.HumanSeatIndex.HasValue ? forkedGame.JoinCode : null,
                IsCurrentUserInGame = request.HumanSeatIndex.HasValue,
                IsCurrentUserHost = request.HumanSeatIndex.HasValue,
                HostName = hostName,
                MaxPower = maxPower,
                TurnCount = forkedGame.TurnCount,
                VariantBonusOnlyForTaxIncreases = forkedGame.VariantBonusOnlyForTaxIncreases,
                IsPaused = forkedGame.IsPaused,
                IsAllBots = isAllBots,
                AllowSeatTakeover = forkedGame.AllowSeatTakeover,
                OpenSeatCount = openSeatCount
            };

            var broadcastDto = new GameDto
            {
                Id = dto.Id,
                Name = dto.Name,
                Status = dto.Status,
                CreatedAt = dto.CreatedAt,
                FinishedAt = dto.FinishedAt,
                WinnerName = dto.WinnerName,
                PlayerCount = dto.PlayerCount,
                MaxPlayers = dto.MaxPlayers,
                IsPrivate = dto.IsPrivate,
                JoinCode = null,
                IsCurrentUserInGame = false,
                IsCurrentUserHost = false,
                HostName = dto.HostName,
                MaxPower = dto.MaxPower,
                TurnCount = dto.TurnCount,
                VariantBonusOnlyForTaxIncreases = dto.VariantBonusOnlyForTaxIncreases,
                IsPaused = dto.IsPaused,
                IsAllBots = dto.IsAllBots,
                AllowSeatTakeover = dto.AllowSeatTakeover,
                OpenSeatCount = dto.OpenSeatCount
            };

            await _hubContext.Clients.All.SendAsync("GameCreated", broadcastDto);

            if (!forkedGame.IsPaused)
            {
                _botService.TriggerBotTurn(newGameId);
            }

            return Ok(dto);
        }
        catch (Exception ex)
        {
            if (transaction != null) { await transaction.RollbackAsync(); }
            _logger.LogError(ex, "ForkGame failed for source game {SourceGameId} at action {ActionIndex}", gameId, request.ActionIndex);
            return StatusCode(500, ErrorResponses.Internal(HttpContext?.TraceIdentifier));
        }
    }

    /// <summary>
    /// Lets a signed-in non-guest user take over an existing bot seat in an open InProgress game
    /// (<see cref="Game.AllowSeatTakeover"/> == true), preserving all of that seat's cash, bonds,
    /// nation control, and turn state.
    /// </summary>
    [HttpPost("{gameId}/claim-seat")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> ClaimSeat(Guid gameId, [FromBody] ClaimSeatRequest req)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (req == null || req.PlayerId == Guid.Empty) return BadRequest("A valid PlayerId is required.");

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.Games
            .Include(g => g.Players)
            .FirstOrDefaultAsync(g => g.Id == gameId);
        if (game == null) return NotFound();
        if (game.Status != GameStatus.InProgress)
        {
            return BadRequest("Seats can only be claimed while a game is in progress.");
        }
        if (!game.AllowSeatTakeover)
        {
            return BadRequest("This game is not open for other players to join.");
        }
        if (game.Players.Any(p => !p.IsBot && p.UserId == userId))
        {
            return BadRequest("You are already playing in this game.");
        }
        if (game.IsPrivate)
        {
            if (string.IsNullOrWhiteSpace(req.JoinCode)
                || !string.Equals(req.JoinCode.Trim(), game.JoinCode, StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Invalid join code provided for a private game.");
            }
        }

        var targetSeat = game.Players.FirstOrDefault(p => p.Id == req.PlayerId);
        if (targetSeat == null) return NotFound("Seat not found in this game.");
        if (!targetSeat.IsBot) return BadRequest("That seat is already controlled by a human player.");

        bool hasHumanHost = game.Players.Any(p => !p.IsBot && p.IsHost);

        targetSeat.UserId = userId;
        targetSeat.IsBot = false;
        targetSeat.IsHost = !hasHumanHost;
        targetSeat.BotName = null;
        targetSeat.BotType = null;

        string actorName = User.Identity?.Name ?? GameConstants.SystemPlayerName;
        GameLogger.LogJoinGame(_context, game, actorName);
        await _context.SaveChangesAsync();

        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        return Ok();
    }

    /// <summary>
    /// Lets the host (or any signed-in non-guest on an all-bot game) open or close remaining bot seats
    /// for other players to take over during an InProgress game.
    /// </summary>
    [HttpPost("{gameId}/toggle-open-seats")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> ToggleOpenSeats(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.Games
            .Include(g => g.Players)
            .FirstOrDefaultAsync(g => g.Id == gameId);
        if (game == null) return NotFound("Game not found.");
        if (game.Status != GameStatus.InProgress)
        {
            return BadRequest("Game is not in progress.");
        }

        bool isAllBots = game.Players.All(p => p.IsBot);
        bool isHost = game.Players.Any(p => !p.IsBot && p.UserId == userId && p.IsHost);
        if (!isHost && !isAllBots)
        {
            return Forbid();
        }

        game.AllowSeatTakeover = !game.AllowSeatTakeover;
        await _context.SaveChangesAsync();

        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        return Ok(new { AllowSeatTakeover = game.AllowSeatTakeover });
    }

    [HttpPost("replay/{replaySessionId}/stop")]
    [AllowAnonymous]
    public async Task<IActionResult> StopReplay(Guid replaySessionId, [FromServices] Imperial2030.Server.Services.ReplaySessionManager replaySessionManager)
    {
        var stopped = await replaySessionManager.StopAsync(replaySessionId);
        if (!stopped) return NotFound();
        return Ok();
    }

    private static readonly string[] BotNames = { "Bot Alpha", "Bot Bravo", "Bot Charlie", "Bot Delta", "Bot Echo", "Bot Foxtrot" };

    [HttpGet("available-bots")]
    [AllowAnonymous]
    public IActionResult GetAvailableBots()
    {
        var bots = GetAvailableBotTypes();
        return Ok(bots);
    }

    // Discovered once by BotTypeCatalog rather than scanning the deployment directory per call.
    private IReadOnlyList<string> GetAvailableBotTypes() => _botTypeCatalog.Available;

    [HttpPost("{gameId}/add-bot")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> AddBot(Guid gameId, [FromQuery] string? botType = null)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.Games.Include(g => g.Players).FirstOrDefaultAsync(g => g.Id == gameId);
        if (game == null) return NotFound();
        if (game.Status != GameStatus.Lobby) return BadRequest("Game must be in lobby.");

        var host = game.Players.FirstOrDefault(p => p.UserId == userId);
        if (host == null || !host.IsHost) return Forbid();
        if (game.Players.Count >= game.MaxPlayers) return BadRequest("Game is full.");

        var existingNames = game.Players.Where(p => p.IsBot).Select(p => p.BotName ?? "").ToList();
        string botName = $"Bot {game.Players.Count + 1}";
        foreach (var name in BotNames)
        {
            if (!existingNames.Any(en => en.StartsWith(name)))
            {
                botName = name;
                break;
            }
        }

        var botTypes = GetAvailableBotTypes();
        var randomBotType = botTypes[Random.Shared.Next(botTypes.Count)];
        var selectedBotType = string.IsNullOrEmpty(botType) || !botTypes.Contains(botType) ? randomBotType : botType;

        var bot = new Player
        {
            UserId = null,
            GameId = gameId,
            IsHost = false,
            IsBot = true,
            BotName = botName + $" ({selectedBotType})",
            BotType = selectedBotType
        };

        _context.Players.Add(bot);
        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);
        return Ok();
    }

    [HttpPost("{gameId}/remove-bot/{playerId}")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> RemoveBot(Guid gameId, Guid playerId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.Games.Include(g => g.Players).FirstOrDefaultAsync(g => g.Id == gameId);
        if (game == null) return NotFound();
        if (game.Status != GameStatus.Lobby) return BadRequest("Game must be in lobby.");

        var host = game.Players.FirstOrDefault(p => p.UserId == userId);
        if (host == null || !host.IsHost) return Forbid();

        var bot = game.Players.FirstOrDefault(p => p.Id == playerId && p.IsBot);
        if (bot == null) return NotFound("Bot not found.");

        _context.Players.Remove(bot);
        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);
        return Ok();
    }

    [HttpPost("{gameId}/start")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<IActionResult> StartGame(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var gameCheck = await _context.Games.Include(g => g.Players).FirstOrDefaultAsync(g => g.Id == gameId);
        if (gameCheck == null) return NotFound();
        var playerCheck = gameCheck.Players.FirstOrDefault(p => p.UserId == userId);
        if (playerCheck == null) return BadRequest("You are not in this game.");
        if (!playerCheck.IsHost) return Forbid();
        if (gameCheck.Players.Count < GameConstants.MinPlayers) return BadRequest($"Need at least {GameConstants.MinPlayers} players to start.");
        int allowedMax = Math.Min(GameConstants.MaxPlayers, gameCheck.MaxPlayers > 0 ? gameCheck.MaxPlayers : GameConstants.MaxPlayers);
        if (gameCheck.Players.Count > allowedMax) return BadRequest($"Cannot start a game with {gameCheck.Players.Count} players (maximum is {allowedMax}).");
        if (gameCheck.Status != GameStatus.Lobby) return BadRequest("Game is not in lobby state.");

        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        if (_context.Database.IsRelational())
        {
            transaction = await _context.Database.BeginTransactionAsync();
        }

        try
        {
            // Atomically transition the game out of Lobby state to prevent concurrent StartGame requests
            if (_context.Database.IsRelational())
            {
                var rowsUpdated = await _context.Games
                    .Where(g => g.Id == gameId && g.Status == GameStatus.Lobby)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.Status, GameStatus.InProgress));

                if (rowsUpdated == 0)
                {
                    if (transaction != null) await transaction.RollbackAsync();
                    return BadRequest("Game is already starting or not in lobby state.");
                }
            }

            // Ensure the tracked entity knows about this change for later saves
            gameCheck.Status = GameStatus.InProgress;

            // Deals the flag cards and starting bonds, assigns governments and the investor card, and logs
            // the deal on the StartGame action - which is what lets the game be set up again from its log.
            var started = GameLifecycle.Start(_context, gameCheck, forcedDistribution: null, User.Identity?.Name ?? GameConstants.SystemPlayerName);
            if (!started.Ok)
            {
                gameCheck.Status = GameStatus.Lobby;
                if (transaction != null) await transaction.RollbackAsync();
                return BadRequest(started.Error);
            }
            await _context.SaveChangesAsync();
            if (transaction != null) await transaction.CommitAsync();
            _snapshotCache?.Invalidate(gameId);

            // Fire notification after starting the game
            _ = _notificationService.NotifyGameStartedAsync(gameCheck);

            await _hubContext.Clients.All.SendAsync("GameUpdated", gameId);
            await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameStarted", gameId);

            // Trigger bot if first nation is bot-controlled
            _botService.TriggerBotTurn(gameId);

            return Ok();
        }
        catch (Exception ex)
        {
            gameCheck.Status = GameStatus.Lobby;
            if (transaction != null)
            {
                try { await transaction.RollbackAsync(); } catch { }
            }
            _logger.LogError(ex, "StartGame failed for game {GameId}", gameId);
            return StatusCode(500, ErrorResponses.Internal(HttpContext?.TraceIdentifier));
        }
        finally
        {
            if (transaction != null) await transaction.DisposeAsync();
        }
    }

    private string GenerateJoinCode()
    {
        return JoinCodeGenerator.Generate();
    }

    [HttpPost("{gameId}/move/{nation}/{targetSlot}")]
    public async Task<IActionResult> MoveNation(Guid gameId, Nation nation, int targetSlot)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        // The caller must be the nation's government - checked before the engine runs, because it mutates.
        var nationState = game.NationStates.FirstOrDefault(n => n.Nation == nation);
        if (nationState == null || nationState.ControllerId == null) return BadRequest("No controller for this nation.");
        var controller = game.Players.First(p => p.Id == nationState.ControllerId);
        if (controller.UserId != userId) return Forbid();

        var result = RondelEngine.MoveNation(_context, game, nation, targetSlot);
        if (!result.Ok) return BadRequest(result.Error);

        if (result.SwissBankForcedStop)
        {
            await _context.SaveChangesAsync();
            _snapshotCache?.Invalidate(gameId);
            await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);
            _botService.TriggerBotTurn(gameId);
            return Ok();
        }

        // A Maneuver landing with nothing of a kind to move ends that phase at once (p.10, step 3 for the
        // flags). The bot walks its units first and ends the phases itself; here each move does.
        ManeuverEngine.TryAutoAdvanceManeuver(_context, game, nation);
        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);

        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        // Trigger bot if Investor Phase was activated for a bot
        if (game.IsInvestorTurn)
        {
            _botService.TriggerBotTurn(gameId);
        }

        return Ok();
    }


    [HttpPost("{gameId}/production")]
    public async Task<IActionResult> ExecuteProduction(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        // Controller Check - the caller must be the acting nation's government, before the engine mutates.
        var nationState = game.NationStates.First(n => n.Nation == game.CurrentTurnNation);
        if (nationState.ControllerId == null) return BadRequest("No controller.");
        var controller = game.Players.First(p => p.Id == nationState.ControllerId);
        if (controller.UserId != userId) return Forbid();

        var result = ProductionEngine.ExecuteProduction(_context, game);
        if (!result.Ok) return BadRequest(result.Error);

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        return result.ProducedCount > 0
            ? Ok($"Produced {result.ProducedCount} units.")
            : Ok("No units produced (all factories blockaded or none exist).");
    }

    [HttpPost("{gameId}/investor-action")]
    public async Task<IActionResult> PerformInvestment(Guid gameId, [FromBody] InvestmentActionDto action)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();
        if (!game.IsInvestorTurn) return BadRequest("Not investor turn.");
        if (game.ActingPlayerId == null) return BadRequest("No acting player.");

        // The caller must be the acting investor - checked before the engine runs, because it mutates.
        var actingPlayer = game.Players.FirstOrDefault(p => p.Id == game.ActingPlayerId);
        if (actingPlayer == null || actingPlayer.UserId != userId) return Forbid();

        if (action.ActionType == "Buy")
        {
            if (action.BondId == null) return BadRequest("BondId required.");

            var bought = InvestorEngine.Buy(_context, game, action.BondId.Value, action.TradeInBondId);
            if (!bought.Ok) return BadRequest(bought.Error);

            var investmentToast = ToastBuilder.BuildInvestmentToast(
                bought.ActorName, bought.Nation, bought.BondCost, bought.TradeInCost, bought.TookControl, bought.PreviousControllerName);
            await _hubContext.Clients.Group(gameId.ToString()).SendAsync("ShowToast", investmentToast, false);
        }
        else
        {
            var passed = InvestorEngine.Pass(_context, game);
            if (!passed.Ok) return BadRequest(passed.Error);
        }

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        // Trigger bot if next turn is bot-controlled
        _botService.TriggerBotTurn(gameId);

        return Ok();
    }

    public class InvestmentActionDto
    {
        public string ActionType { get; set; } = "Pass"; // "Pass" or "Buy"
        public Guid? BondId { get; set; }
        public Guid? TradeInBondId { get; set; }
    }

    [HttpPost("{gameId}/build-factory/{territoryId}")]
    public async Task<IActionResult> BuildFactory(Guid gameId, string territoryId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        // Controller Check - the caller must be the acting nation's government, before the engine mutates.
        var nationState = game.NationStates.First(n => n.Nation == game.CurrentTurnNation);
        if (nationState.ControllerId == null) return BadRequest("No controller for this nation.");
        var controller = game.Players.First(p => p.Id == nationState.ControllerId);
        if (controller.UserId != userId) return Forbid();

        var result = FactoryEngine.BuildFactory(_context, game, territoryId);
        if (!result.Ok) return BadRequest(result.Error);

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        return Ok();
    }

    [HttpPost("{gameId}/end-turn")]
    public async Task<IActionResult> EndTurn(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        // Controller Check - the caller must be the acting nation's government, before the engine mutates.
        var nationState = game.NationStates.First(n => n.Nation == game.CurrentTurnNation);
        if (nationState.ControllerId == null) return BadRequest("No controller for this nation.");
        var controller = game.Players.First(p => p.Id == nationState.ControllerId);
        if (controller.UserId != userId) return Forbid();

        var result = TurnEngine.EndTurn(_context, game);
        if (!result.Ok) return BadRequest(result.Error);

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);

        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        // Trigger bot if next nation is bot-controlled
        _botService.TriggerBotTurn(gameId);

        return Ok();
    }

    [HttpPost("{gameId}/taxation")]
    public async Task<IActionResult> ExecuteTaxation(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        var nation = game.CurrentTurnNation;

        // Controller Check - the caller must be the acting nation's government, before the engine mutates.
        var nationState = game.NationStates.First(n => n.Nation == nation);
        if (nationState.ControllerId == null) return BadRequest("No controller for this nation.");
        var controller = game.Players.First(p => p.Id == nationState.ControllerId);
        if (controller.UserId != userId) return Forbid();

        var result = TaxationEngine.ExecuteTaxation(_context, game);
        if (!result.Ok) return BadRequest(result.Error);

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);

        if (result.GameEnded)
        {
            await game.SetWinnerNameAsync(_context);
            _context.Entry(game).State = EntityState.Modified;
            await _context.SaveChangesAsync();
            if (_rankingsService != null)
            {
                await _rankingsService.RecordFinishedGameAsync(_context, game);
            }
            _snapshotCache?.Invalidate(gameId);

            await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId); // Notify update FIRST so clients see 25 Power
            await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameEnded", gameId); // Notify end

            _ = _notificationService.NotifyGameFinishedAsync(game, $"Ended by {nation} reaching {GameConstants.MaxPowerPoints} Power");

            return Ok(new { Message = "Game Over", Winner = nation });
        }

        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        // Trigger bot if next nation is bot-controlled
        _botService.TriggerBotTurn(gameId);

        return Ok(new
        {
            TaxRevenue = result.TotalTaxRevenue,
            SoldiersPay = result.SoldiersPay,
            Bonus = result.Bonus,
            PowerGain = result.PowerGain
        });
    }

    [HttpPost("{gameId}/import")]
    public async Task<IActionResult> ExecuteImport(Guid gameId, [FromBody] ImportRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        // Controller Check - the caller must be the acting nation's government, before the engine mutates.
        var nationState = game.NationStates.First(n => n.Nation == game.CurrentTurnNation);
        if (nationState.ControllerId == null) return BadRequest("No controller.");
        var controller = game.Players.First(p => p.Id == nationState.ControllerId);
        if (controller.UserId != userId) return Forbid();

        var units = request.Units.Select(u => (u.UnitType, u.TerritoryId)).ToList();
        var result = ImportEngine.Import(_context, game, units);
        if (!result.Ok) return BadRequest(result.Error);

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);

        return Ok();
    }

    [HttpPost("{gameId}/swissbank-response")]
    public async Task<IActionResult> SwissBankResponse(Guid gameId, [FromBody] SwissBankResponseRequest request)
    {
        using var gameLock = await _gameLocks.AcquireAsync(gameId);

        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound();

        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var responder = game.Players.FirstOrDefault(p => p.UserId == userId);
        if (responder == null) return Forbid();

        var result = InvestorEngine.RespondToSwissBank(_context, game, responder, request.ForceStop);
        if (!result.Ok) return BadRequest(result.Error);

        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict("Swiss Bank state changed concurrently. Please refresh and try again.");
        }

        _snapshotCache?.Invalidate(gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("ShowToast", ToastBuilder.BuildSwissBankToast(result.ResponderName, result.Nation, isForceStop: result.ForcedStop), false);
        _botService.TriggerBotTurn(gameId);
        return Ok();
    }

    [HttpPost("{gameId}/toggle-pause")]
    public async Task<IActionResult> TogglePause(Guid gameId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        using var gameLock = await _gameLocks.AcquireAsync(gameId);
        var game = await _context.LoadGameGraphAsync(gameId);

        if (game == null) return NotFound("Game not found.");
        if (game.Status != GameStatus.InProgress) return BadRequest("Game is not in progress.");

        var humanPlayers = game.Players.Where(p => !p.IsBot).ToList();
        var myPlayer = humanPlayers.FirstOrDefault(p => p.UserId == userId);

        if (humanPlayers.Count > 1)
        {
            // Multi-human games only allow the host to pause/unpause while seats are open for joining
            // (or to resume a game that was started paused for friends to claim seats).
            if (!game.AllowSeatTakeover && !game.IsPaused)
                return BadRequest("Pause is only available in single-player games.");
            if (myPlayer == null || !myPlayer.IsHost)
                return Forbid();
        }
        else if (humanPlayers.Count == 1)
        {
            if (myPlayer == null) return Forbid();
        }
        else
        {
            // All-bot open fork started paused: allow any signed-in non-guest user to resume/pause.
            if (!game.AllowSeatTakeover || userId == null || User.IsInRole("Guest"))
                return Forbid();
        }

        game.IsPaused = !game.IsPaused;
        _context.Entry(game).Property(g => g.IsPaused).IsModified = true;

        string actorName = myPlayer?.User?.UserName ?? User.Identity?.Name ?? "Player";
        if (game.IsPaused)
        {
            GameLogger.LogPauseGame(_context, game, actorName);
        }
        else
        {
            GameLogger.LogResumeGame(_context, game, actorName);
        }

        await _context.SaveChangesAsync();
        _snapshotCache?.Invalidate(gameId);

        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("GameUpdated", gameId);
        await _hubContext.Clients.Group(gameId.ToString()).SendAsync("ShowToast", ToastBuilder.BuildPauseToast(game.IsPaused), false);

        if (!game.IsPaused)
        {
            _botService.TriggerBotTurn(gameId, delayMs: 0);
        }

        return Ok(new { IsPaused = game.IsPaused });
    }
}

public class SwissBankResponseRequest
{
    public bool ForceStop { get; set; }
}
