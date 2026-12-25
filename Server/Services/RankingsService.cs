using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Imperial2030.Server.Services;

/// <summary>
/// Maintains the materialized <see cref="PlayerRankingStat"/> table incrementally on game finish,
/// game deletion, and username change, and serves indexed O(log N) summary KPIs, current-user
/// standing, and virtualized slices at 1,000,000+ users without scanning Games/Players/Bonds.
/// </summary>
public class RankingsService
{
    private const string SummaryCacheKeyAll = "RankingsSummary_v2_all";
    private const string SummaryCacheKeyNonForked = "RankingsSummary_v2_nonforked";
    private static readonly TimeSpan SummaryCacheTtl = TimeSpan.FromSeconds(30);
    public const int BackfillBatchSize = 200;

    private readonly IMemoryCache _cache;
    // Serializes materialized-stat mutations so concurrent games finishing with the same player or
    // bot type (e.g., 32 simultaneous RL-9 games) never race on increment or unique-key inserts.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public RankingsService(IMemoryCache cache)
    {
        _cache = cache;
    }

    public void InvalidateCache()
    {
        _cache.Remove(SummaryCacheKeyAll);
        _cache.Remove(SummaryCacheKeyNonForked);
    }

    public async Task RecordFinishedGameAsync(
        ApplicationDbContext context,
        Game game,
        CancellationToken cancellationToken = default)
    {
        if (game.Status != GameStatus.Finished || game.IsRankingProcessed) return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (game.IsRankingProcessed) return;

            await EnsureScoringGraphLoadedAsync(context, game, cancellationToken);
            var userNames = await LoadHumanUserNamesAsync(context, new[] { game }, cancellationToken);
            await ApplyFinishedGamesLockedAsync(context, new[] { game }, userNames, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            InvalidateCache();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RevertDeletedGameAsync(
        ApplicationDbContext context,
        Game game,
        CancellationToken cancellationToken = default)
    {
        if (game.Status != GameStatus.Finished || !game.IsRankingProcessed) return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureScoringGraphLoadedAsync(context, game, cancellationToken);

            var entries = ExtractGamePlacements(game, userNames: null);
            if (entries.Count == 0) return;

            var scopes = game.IsForked ? new[] { false } : new[] { false, true };
            var keysToLoad = entries
                .SelectMany(e => scopes.Select(excludesForked => (e.IsBot, excludesForked, e.PlayerKey)))
                .Distinct()
                .ToList();

            var statsByKey = await LoadStatsForKeysAsync(
                context,
                keysToLoad,
                cancellationToken);

            var affectedForRecompute = new HashSet<(bool IsBot, bool ExcludesForked, string PlayerKey)>();
            var gameFinishedAt = game.FinishedAt ?? game.CreatedAt;

            foreach (var entry in entries)
            {
                foreach (var excludesForked in scopes)
                {
                    var key = (entry.IsBot, excludesForked, entry.PlayerKey);
                    if (!statsByKey.TryGetValue(key, out var stat))
                        continue;

                    stat.GamesPlayed = Math.Max(0, stat.GamesPlayed - 1);
                    if (entry.IsWin) stat.Wins = Math.Max(0, stat.Wins - 1);
                    stat.RankSum = Math.Max(0, stat.RankSum - entry.Placement);
                    stat.VpSum = Math.Max(0, stat.VpSum - entry.Score);

                    if (stat.GamesPlayed == 0)
                    {
                        context.PlayerRankingStats.Remove(stat);
                        statsByKey.Remove(key);
                    }
                    else
                    {
                        stat.RecalculateDerivedMetrics();
                        if (entry.Score >= stat.BestVp || gameFinishedAt >= stat.LastPlayedUtc)
                        {
                            affectedForRecompute.Add(key);
                        }
                    }
                }
            }

            foreach (var key in affectedForRecompute)
            {
                if (!statsByKey.TryGetValue(key, out var stat)) continue;
                await RecomputeBestVpAndLastPlayedAsync(context, stat, excludedGameId: game.Id, cancellationToken);
            }

            InvalidateCache();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdatePlayerDisplayNameAsync(
        ApplicationDbContext context,
        string userId,
        string newDisplayName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrWhiteSpace(newDisplayName)) return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var stats = await context.PlayerRankingStats
                .Where(r => !r.IsBot && r.PlayerKey == userId)
                .ToListAsync(cancellationToken);
            if (stats.Count > 0)
            {
                var truncated = TruncateDisplayName(newDisplayName);
                foreach (var stat in stats)
                {
                    stat.DisplayName = truncated;
                }
                await context.SaveChangesAsync(cancellationToken);
            }
            InvalidateCache();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Backfills <see cref="PlayerRankingStat"/> rows for any existing finished games with
    /// <c>IsRankingProcessed == false</c> in bounded batches so startup stays low-memory.
    /// </summary>
    public async Task<int> BackfillUnprocessedGamesAsync(
        ApplicationDbContext context,
        ILogger logger,
        int batchSize = BackfillBatchSize,
        CancellationToken cancellationToken = default)
    {
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");
        }

        int totalProcessed = 0;
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            // One-time idempotent upgrade path: if existing databases already have ExcludesForked=false
            // rows from processed games but zero ExcludesForked=true rows, populate the non-forked
            // partition so the "Exclude forked games" filter reflects historical non-forked games.
            bool hasAllScopeRows = await context.PlayerRankingStats.AsNoTracking()
                .AnyAsync(r => !r.ExcludesForked, cancellationToken);
            bool hasNonForkedRows = await context.PlayerRankingStats.AsNoTracking()
                .AnyAsync(r => r.ExcludesForked, cancellationToken);

            if (hasAllScopeRows && !hasNonForkedRows)
            {
                bool hasProcessedNonForkedGames = await context.Games.AsNoTracking()
                    .AnyAsync(g => g.Status == GameStatus.Finished && g.IsRankingProcessed && !g.IsForked, cancellationToken);
                if (hasProcessedNonForkedGames)
                {
                    bool hasProcessedForkedGames = await context.Games.AsNoTracking()
                        .AnyAsync(g => g.Status == GameStatus.Finished && g.IsRankingProcessed && g.IsForked, cancellationToken);

                    if (!hasProcessedForkedGames)
                    {
                        // Fast path: no forked games were ever processed, so every existing stat row is
                        // identical for the non-forked partition. Copy in bounded batches by Id.
                        Guid? lastId = null;
                        int copied = 0;
                        while (true)
                        {
                            var q = context.PlayerRankingStats.AsNoTracking()
                                .Where(r => !r.ExcludesForked);
                            if (lastId.HasValue)
                                q = q.Where(r => r.Id.CompareTo(lastId.Value) > 0);

                            var batch = await q
                                .OrderBy(r => r.Id)
                                .Take(batchSize)
                                .ToListAsync(cancellationToken);

                            if (batch.Count == 0) break;

                            foreach (var row in batch)
                            {
                                context.PlayerRankingStats.Add(new PlayerRankingStat
                                {
                                    Id = Guid.NewGuid(),
                                    PlayerKey = row.PlayerKey,
                                    IsBot = row.IsBot,
                                    ExcludesForked = true,
                                    DisplayName = row.DisplayName,
                                    GamesPlayed = row.GamesPlayed,
                                    Wins = row.Wins,
                                    WinRate = row.WinRate,
                                    RankSum = row.RankSum,
                                    AverageRank = row.AverageRank,
                                    VpSum = row.VpSum,
                                    AverageVp = row.AverageVp,
                                    BestVp = row.BestVp,
                                    LastPlayedUtc = row.LastPlayedUtc
                                });
                            }

                            await context.SaveChangesAsync(cancellationToken);
                            context.ChangeTracker.Clear();
                            copied += batch.Count;
                            lastId = batch[^1].Id;
                        }

                        if (copied > 0)
                        {
                            logger.LogInformation("Seeded {Count} non-forked player ranking stat row(s) from existing aggregates.", copied);
                            InvalidateCache();
                        }
                    }
                    else
                    {
                        // Mixed historical games: rebuild both partitions cleanly from finished games.
                        var existingStats = await context.PlayerRankingStats.ToListAsync(cancellationToken);
                        context.PlayerRankingStats.RemoveRange(existingStats);
                        var processedGames = await context.Games
                            .Where(g => g.Status == GameStatus.Finished && g.IsRankingProcessed)
                            .ToListAsync(cancellationToken);
                        foreach (var g in processedGames) g.IsRankingProcessed = false;
                        await context.SaveChangesAsync(cancellationToken);
                        context.ChangeTracker.Clear();
                    }
                }
            }

            while (true)
            {
                var batchIds = await context.Games.AsNoTracking()
                    .Where(g => g.Status == GameStatus.Finished && !g.IsRankingProcessed)
                    .OrderBy(g => g.FinishedAt)
                    .ThenBy(g => g.Id)
                    .Take(batchSize)
                    .Select(g => g.Id)
                    .ToListAsync(cancellationToken);

                if (batchIds.Count == 0) break;

                var batchGames = await context.Games
                    .Where(g => batchIds.Contains(g.Id))
                    .Include(g => g.Players)
                    .Include(g => g.NationStates)
                    .Include(g => g.Bonds)
                    .AsSplitQuery()
                    .ToListAsync(cancellationToken);

                var userNames = await LoadHumanUserNamesAsync(context, batchGames, cancellationToken);
                await ApplyFinishedGamesLockedAsync(context, batchGames, userNames, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                context.ChangeTracker.Clear();

                totalProcessed += batchGames.Count;
            }

            if (totalProcessed > 0)
            {
                logger.LogInformation("Backfilled player rankings for {Count} finished game(s).", totalProcessed);
                InvalidateCache();
            }
        }
        finally
        {
            _writeLock.Release();
        }

        return totalProcessed;
    }

    public async Task<RankingsSummaryDto> GetSummaryAsync(
        ApplicationDbContext context,
        string? currentUserId,
        bool excludeForked = false,
        CancellationToken cancellationToken = default)
    {
        var globalSummary = await GetOrComputeGlobalSummaryAsync(context, excludeForked, cancellationToken);

        PlayerRankingDto? currentUserStanding = null;
        if (!string.IsNullOrEmpty(currentUserId))
        {
            currentUserStanding = await GetUserStandingAsync(context, currentUserId, excludeForked, cancellationToken);
        }

        return new RankingsSummaryDto
        {
            TotalFinishedGames = globalSummary.TotalFinishedGames,
            TotalRankedPlayers = globalSummary.TotalRankedPlayers,
            TotalRankedBots = globalSummary.TotalRankedBots,
            TopPlayerName = globalSummary.TopPlayerName,
            TopPlayerWins = globalSummary.TopPlayerWins,
            TopPlayerWinRate = globalSummary.TopPlayerWinRate,
            HighestSingleGameVp = globalSummary.HighestSingleGameVp,
            HighestVpHolderName = globalSummary.HighestVpHolderName,
            GeneratedAtUtc = globalSummary.GeneratedAtUtc,
            CurrentUserStanding = currentUserStanding
        };
    }

    public async Task<RankingsSliceDto> GetSliceAsync(
        ApplicationDbContext context,
        bool isBot,
        int skip = 0,
        int take = GameConstants.DefaultRankingsSliceSize,
        string? sortBy = null,
        string? sortDir = null,
        string? search = null,
        bool excludeForked = false,
        CancellationToken cancellationToken = default)
    {
        skip = Math.Max(0, skip);
        take = take <= 0
            ? GameConstants.DefaultRankingsSliceSize
            : Math.Min(take, GameConstants.MaxRankingsSliceSize);

        var normalizedSortBy = (sortBy ?? "rank").Trim().ToLowerInvariant();
        bool descending = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        bool explicitSortDir = !string.IsNullOrWhiteSpace(sortDir);

        IQueryable<PlayerRankingStat> query = context.PlayerRankingStats.AsNoTracking()
            .Where(r => r.IsBot == isBot && r.ExcludesForked == excludeForked);

        var trimmedSearch = search?.Trim();
        bool hasSearch = !string.IsNullOrEmpty(trimmedSearch);
        int totalCount;
        if (hasSearch)
        {
            var likePattern = $"%{EscapeLikePattern(trimmedSearch!)}%";
            query = context.Database.IsNpgsql()
                ? query.Where(r => EF.Functions.ILike(r.DisplayName, likePattern, "\\"))
                : query.Where(r => EF.Functions.Like(r.DisplayName, likePattern, "\\"));
            totalCount = await query.CountAsync(cancellationToken);
        }
        else
        {
            // Reuse the cached 30s summary count on unfiltered virtual-scroll slices so scrolling
            // does not re-count 1,000,000 rows on every 50-row fetch.
            var summary = await GetOrComputeGlobalSummaryAsync(context, excludeForked, cancellationToken);
            totalCount = isBot ? summary.TotalRankedBots : summary.TotalRankedPlayers;
        }

        if (totalCount == 0 || skip >= totalCount)
        {
            return new RankingsSliceDto
            {
                TotalCount = totalCount,
                Skip = skip,
                Items = new List<PlayerRankingDto>()
            };
        }

        bool isDefaultRankAsc = normalizedSortBy == "rank" && (!explicitSortDir || !descending);
        bool isDefaultRankDesc = normalizedSortBy == "rank" && explicitSortDir && descending;

        IOrderedQueryable<PlayerRankingStat> ordered = (normalizedSortBy, descending) switch
        {
            ("rank", false) => ApplyLeaderboardOrderAsc(query),
            ("rank", true) => ApplyLeaderboardOrderDesc(query),
            ("name", false) => query.OrderBy(r => r.DisplayName).ThenBy(r => r.PlayerKey),
            ("name", true) => query.OrderByDescending(r => r.DisplayName).ThenByDescending(r => r.PlayerKey),
            ("games", false) => query.OrderBy(r => r.GamesPlayed).ThenByDescending(r => r.Wins).ThenBy(r => r.DisplayName),
            ("games", true) => query.OrderByDescending(r => r.GamesPlayed).ThenByDescending(r => r.Wins).ThenBy(r => r.DisplayName),
            ("wins", false) => query.OrderBy(r => r.Wins).ThenBy(r => r.WinRate).ThenBy(r => r.DisplayName),
            ("wins", true) => ApplyLeaderboardOrderAsc(query),
            ("winrate", false) => query.OrderBy(r => r.WinRate).ThenBy(r => r.Wins).ThenBy(r => r.DisplayName),
            ("winrate", true) => query.OrderByDescending(r => r.WinRate).ThenByDescending(r => r.Wins).ThenBy(r => r.DisplayName),
            ("avgrank", false) => query.OrderBy(r => r.AverageRank).ThenByDescending(r => r.Wins).ThenBy(r => r.DisplayName),
            ("avgrank", true) => query.OrderByDescending(r => r.AverageRank).ThenBy(r => r.Wins).ThenBy(r => r.DisplayName),
            ("avgvp", false) => query.OrderBy(r => r.AverageVp).ThenBy(r => r.DisplayName),
            ("avgvp", true) => query.OrderByDescending(r => r.AverageVp).ThenByDescending(r => r.Wins).ThenBy(r => r.DisplayName),
            ("bestvp", false) => query.OrderBy(r => r.BestVp),
            ("bestvp", true) => query.OrderByDescending(r => r.BestVp),
            ("lastplayed", false) => query.OrderBy(r => r.LastPlayedUtc).ThenBy(r => r.DisplayName),
            ("lastplayed", true) => query.OrderByDescending(r => r.LastPlayedUtc).ThenBy(r => r.DisplayName),
            _ => ApplyLeaderboardOrderAsc(query)
        };

        var rows = await ordered
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);

        var items = new List<PlayerRankingDto>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            int rank = isDefaultRankDesc && !hasSearch
                ? totalCount - skip - i
                : skip + i + 1;
            items.Add(ToDto(rows[i], rank));
        }

        return new RankingsSliceDto
        {
            TotalCount = totalCount,
            Skip = skip,
            Items = items
        };
    }

    private async Task<GlobalSummaryCache> GetOrComputeGlobalSummaryAsync(
        ApplicationDbContext context,
        bool excludeForked,
        CancellationToken cancellationToken)
    {
        var cacheKey = excludeForked ? SummaryCacheKeyNonForked : SummaryCacheKeyAll;
        if (_cache.TryGetValue(cacheKey, out GlobalSummaryCache? cached) && cached != null)
        {
            return cached;
        }

        int totalFinishedGames = excludeForked
            ? await context.Games.AsNoTracking()
                .CountAsync(g => g.Status == GameStatus.Finished && !g.IsForked, cancellationToken)
            : await context.Games.AsNoTracking()
                .CountAsync(g => g.Status == GameStatus.Finished, cancellationToken);

        int totalRankedPlayers = await context.PlayerRankingStats.AsNoTracking()
            .CountAsync(r => !r.IsBot && r.ExcludesForked == excludeForked, cancellationToken);

        int totalRankedBots = await context.PlayerRankingStats.AsNoTracking()
            .CountAsync(r => r.IsBot && r.ExcludesForked == excludeForked, cancellationToken);

        var topHuman = await ApplyLeaderboardOrderAsc(
                context.PlayerRankingStats.AsNoTracking().Where(r => !r.IsBot && r.ExcludesForked == excludeForked))
            .Select(r => new { r.DisplayName, r.Wins, r.WinRate })
            .FirstOrDefaultAsync(cancellationToken);

        var bestVpHolder = await context.PlayerRankingStats.AsNoTracking()
            .Where(r => !r.IsBot && r.ExcludesForked == excludeForked)
            .OrderByDescending(r => r.BestVp)
            .ThenBy(r => r.DisplayName)
            .Select(r => new { r.BestVp, r.DisplayName })
            .FirstOrDefaultAsync(cancellationToken);

        if (bestVpHolder == null)
        {
            bestVpHolder = await context.PlayerRankingStats.AsNoTracking()
                .Where(r => r.IsBot && r.ExcludesForked == excludeForked)
                .OrderByDescending(r => r.BestVp)
                .ThenBy(r => r.DisplayName)
                .Select(r => new { r.BestVp, r.DisplayName })
                .FirstOrDefaultAsync(cancellationToken);
        }

        var computed = new GlobalSummaryCache(
            TotalFinishedGames: totalFinishedGames,
            TotalRankedPlayers: totalRankedPlayers,
            TotalRankedBots: totalRankedBots,
            TopPlayerName: topHuman?.DisplayName,
            TopPlayerWins: topHuman?.Wins ?? 0,
            TopPlayerWinRate: topHuman?.WinRate ?? 0.0,
            HighestSingleGameVp: bestVpHolder?.BestVp ?? 0,
            HighestVpHolderName: bestVpHolder?.DisplayName,
            GeneratedAtUtc: DateTime.UtcNow);

        _cache.Set(cacheKey, computed, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = SummaryCacheTtl
        });

        return computed;
    }

    private static async Task<PlayerRankingDto?> GetUserStandingAsync(
        ApplicationDbContext context,
        string userId,
        bool excludeForked,
        CancellationToken cancellationToken)
    {
        var myRow = await context.PlayerRankingStats.AsNoTracking()
            .FirstOrDefaultAsync(r => !r.IsBot && r.ExcludesForked == excludeForked && r.PlayerKey == userId, cancellationToken);
        if (myRow == null) return null;

        int aheadCount = await context.PlayerRankingStats.AsNoTracking()
            .Where(r => !r.IsBot && r.ExcludesForked == excludeForked && (
                r.Wins > myRow.Wins ||
                (r.Wins == myRow.Wins && r.WinRate > myRow.WinRate) ||
                (r.Wins == myRow.Wins && r.WinRate == myRow.WinRate && r.AverageRank < myRow.AverageRank) ||
                (r.Wins == myRow.Wins && r.WinRate == myRow.WinRate && r.AverageRank == myRow.AverageRank && r.AverageVp > myRow.AverageVp) ||
                (r.Wins == myRow.Wins && r.WinRate == myRow.WinRate && r.AverageRank == myRow.AverageRank && r.AverageVp == myRow.AverageVp && string.Compare(r.DisplayName, myRow.DisplayName) < 0)))
            .CountAsync(cancellationToken);

        return ToDto(myRow, aheadCount + 1);
    }

    private static IOrderedQueryable<PlayerRankingStat> ApplyLeaderboardOrderAsc(IQueryable<PlayerRankingStat> query) =>
        query
            .OrderByDescending(r => r.Wins)
            .ThenByDescending(r => r.WinRate)
            .ThenBy(r => r.AverageRank)
            .ThenByDescending(r => r.AverageVp)
            .ThenBy(r => r.DisplayName);

    private static IOrderedQueryable<PlayerRankingStat> ApplyLeaderboardOrderDesc(IQueryable<PlayerRankingStat> query) =>
        query
            .OrderBy(r => r.Wins)
            .ThenBy(r => r.WinRate)
            .ThenByDescending(r => r.AverageRank)
            .ThenBy(r => r.AverageVp)
            .ThenByDescending(r => r.DisplayName);

    private static async Task EnsureScoringGraphLoadedAsync(
        ApplicationDbContext context,
        Game game,
        CancellationToken cancellationToken)
    {
        var entry = context.Entry(game);
        if (!entry.Collection(g => g.Players).IsLoaded && game.Players.Count == 0)
            await entry.Collection(g => g.Players).LoadAsync(cancellationToken);
        if (!entry.Collection(g => g.NationStates).IsLoaded && game.NationStates.Count == 0)
            await entry.Collection(g => g.NationStates).LoadAsync(cancellationToken);
        if (!entry.Collection(g => g.Bonds).IsLoaded && game.Bonds.Count == 0)
            await entry.Collection(g => g.Bonds).LoadAsync(cancellationToken);
    }

    private static async Task<Dictionary<string, string>> LoadHumanUserNamesAsync(
        ApplicationDbContext context,
        IEnumerable<Game> games,
        CancellationToken cancellationToken)
    {
        var userIds = games
            .SelectMany(g => g.Players)
            .Where(p => !p.IsBot && !string.IsNullOrEmpty(p.UserId))
            .Select(p => p.UserId!)
            .Distinct()
            .ToList();

        if (userIds.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);

        return await context.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName })
            .ToDictionaryAsync(
                u => u.Id,
                u => !string.IsNullOrWhiteSpace(u.UserName) ? u.UserName : GameConstants.SystemPlayerName,
                StringComparer.Ordinal,
                cancellationToken);
    }

    private static async Task ApplyFinishedGamesLockedAsync(
        ApplicationDbContext context,
        IReadOnlyList<Game> games,
        IReadOnlyDictionary<string, string> userNames,
        CancellationToken cancellationToken)
    {
        var allEntries = new List<(Game Game, GamePlacement Entry)>();
        foreach (var game in games)
        {
            if (game.Status != GameStatus.Finished || game.IsRankingProcessed) continue;
            var placements = ExtractGamePlacements(game, userNames);
            foreach (var p in placements)
            {
                allEntries.Add((game, p));
            }
            game.IsRankingProcessed = true;
        }

        if (allEntries.Count == 0) return;

        var keys = allEntries
            .SelectMany(x => (x.Game.IsForked ? new[] { false } : new[] { false, true })
                .Select(excludesForked => (x.Entry.IsBot, excludesForked, x.Entry.PlayerKey)))
            .Distinct()
            .ToList();

        var statsByKey = await LoadStatsForKeysAsync(context, keys, cancellationToken);

        foreach (var (game, entry) in allEntries)
        {
            var finishedAt = game.FinishedAt ?? game.CreatedAt;
            var scopes = game.IsForked ? new[] { false } : new[] { false, true };
            foreach (var excludesForked in scopes)
            {
                var key = (entry.IsBot, excludesForked, entry.PlayerKey);
                if (!statsByKey.TryGetValue(key, out var stat))
                {
                    stat = new PlayerRankingStat
                    {
                        Id = Guid.NewGuid(),
                        PlayerKey = entry.PlayerKey,
                        IsBot = entry.IsBot,
                        ExcludesForked = excludesForked,
                        DisplayName = TruncateDisplayName(entry.DisplayName),
                        GamesPlayed = 0,
                        Wins = 0,
                        RankSum = 0,
                        VpSum = 0,
                        BestVp = int.MinValue,
                        LastPlayedUtc = finishedAt
                    };
                    context.PlayerRankingStats.Add(stat);
                    statsByKey[key] = stat;
                }
                else if (!string.IsNullOrWhiteSpace(entry.DisplayName))
                {
                    stat.DisplayName = TruncateDisplayName(entry.DisplayName);
                }

                stat.GamesPlayed++;
                if (entry.IsWin) stat.Wins++;
                stat.RankSum += entry.Placement;
                stat.VpSum += entry.Score;
                if (entry.Score > stat.BestVp) stat.BestVp = entry.Score;
                if (finishedAt > stat.LastPlayedUtc) stat.LastPlayedUtc = finishedAt;
                stat.RecalculateDerivedMetrics();
            }
        }
    }

    private static async Task<Dictionary<(bool IsBot, bool ExcludesForked, string PlayerKey), PlayerRankingStat>> LoadStatsForKeysAsync(
        ApplicationDbContext context,
        IReadOnlyList<(bool IsBot, bool ExcludesForked, string PlayerKey)> keys,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(bool IsBot, bool ExcludesForked, string PlayerKey), PlayerRankingStat>();
        if (keys.Count == 0) return result;

        foreach (var group in keys.GroupBy(k => (k.IsBot, k.ExcludesForked)))
        {
            bool isBot = group.Key.IsBot;
            bool excludesForked = group.Key.ExcludesForked;
            var playerKeys = group.Select(k => k.PlayerKey).Distinct().ToList();
            var rows = await context.PlayerRankingStats
                .Where(r => r.IsBot == isBot && r.ExcludesForked == excludesForked && playerKeys.Contains(r.PlayerKey))
                .ToListAsync(cancellationToken);
            foreach (var row in rows) result[(row.IsBot, row.ExcludesForked, row.PlayerKey)] = row;
        }

        return result;
    }

    private static async Task RecomputeBestVpAndLastPlayedAsync(
        ApplicationDbContext context,
        PlayerRankingStat stat,
        Guid excludedGameId,
        CancellationToken cancellationToken)
    {
        IQueryable<Player> playerQuery = stat.IsBot
            ? context.Players.AsNoTracking().Where(p => p.IsBot && p.BotType == stat.PlayerKey && p.GameId != excludedGameId && p.Game!.Status == GameStatus.Finished)
            : context.Players.AsNoTracking().Where(p => !p.IsBot && p.UserId == stat.PlayerKey && p.GameId != excludedGameId && p.Game!.Status == GameStatus.Finished);

        if (stat.ExcludesForked)
        {
            playerQuery = playerQuery.Where(p => !p.Game!.IsForked);
        }

        var remaining = await playerQuery
            .Select(p => new
            {
                p.Id,
                p.GameId,
                p.Cash,
                FinishedAt = p.Game!.FinishedAt ?? p.Game.CreatedAt
            })
            .ToListAsync(cancellationToken);

        if (remaining.Count == 0)
        {
            stat.BestVp = 0;
            return;
        }

        var gameIds = remaining.Select(r => r.GameId).Distinct().ToList();
        var playerIds = remaining.Select(r => r.Id).ToList();

        var nationPowers = await context.NationStates.AsNoTracking()
            .Where(ns => gameIds.Contains(ns.GameId))
            .Select(ns => new { ns.GameId, ns.Nation, ns.Power })
            .ToListAsync(cancellationToken);

        var heldBonds = await context.Bonds.AsNoTracking()
            .Where(b => b.HolderId != null && playerIds.Contains(b.HolderId.Value))
            .Select(b => new { b.GameId, HolderId = b.HolderId!.Value, b.Nation, b.Interest })
            .ToListAsync(cancellationToken);

        var powerByGameNation = nationPowers.ToDictionary(n => (n.GameId, n.Nation), n => n.Power);
        var bondsByHolder = heldBonds.GroupBy(b => b.HolderId).ToDictionary(g => g.Key, g => g.ToList());

        int bestVp = int.MinValue;
        DateTime lastPlayed = DateTime.MinValue;
        foreach (var row in remaining)
        {
            int score = row.Cash;
            if (bondsByHolder.TryGetValue(row.Id, out var pBonds))
            {
                foreach (var bond in pBonds)
                {
                    if (powerByGameNation.TryGetValue((row.GameId, bond.Nation), out int power))
                    {
                        score += bond.Interest * RondelData.GetPowerFactor(power);
                    }
                }
            }
            if (score > bestVp) bestVp = score;
            if (row.FinishedAt > lastPlayed) lastPlayed = row.FinishedAt;
        }

        stat.BestVp = bestVp == int.MinValue ? 0 : bestVp;
        if (lastPlayed != DateTime.MinValue) stat.LastPlayedUtc = lastPlayed;
    }

    private static List<GamePlacement> ExtractGamePlacements(
        Game game,
        IReadOnlyDictionary<string, string>? userNames)
    {
        var ranked = game.GetRankedPlayers();
        var placements = new List<GamePlacement>(ranked.Count);

        for (int i = 0; i < ranked.Count; i++)
        {
            var player = ranked[i];
            int score = game.CalculateScore(player.Id);
            int placement = i + 1;
            bool isWin = placement == 1;

            if (!player.IsBot && !string.IsNullOrEmpty(player.UserId))
            {
                string displayName = player.User?.UserName
                    ?? (userNames != null && userNames.TryGetValue(player.UserId, out var resolved) ? resolved : null)
                    ?? GameConstants.SystemPlayerName;

                placements.Add(new GamePlacement(
                    IsBot: false,
                    PlayerKey: player.UserId,
                    DisplayName: displayName,
                    Placement: placement,
                    IsWin: isWin,
                    Score: score));
            }
            else if (player.IsBot && !string.IsNullOrWhiteSpace(player.BotType))
            {
                var botKey = player.BotType.Trim();
                placements.Add(new GamePlacement(
                    IsBot: true,
                    PlayerKey: botKey,
                    DisplayName: botKey,
                    Placement: placement,
                    IsWin: isWin,
                    Score: score));
            }
        }

        return placements;
    }

    private static string TruncateDisplayName(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length > GameConstants.MaxRankingDisplayNameLength
            ? trimmed[..GameConstants.MaxRankingDisplayNameLength]
            : trimmed;
    }

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static PlayerRankingDto ToDto(PlayerRankingStat row, int rank) => new()
    {
        Rank = rank,
        PlayerKey = row.PlayerKey,
        DisplayName = row.DisplayName,
        IsBot = row.IsBot,
        GamesPlayed = row.GamesPlayed,
        Wins = row.Wins,
        WinRate = row.WinRate,
        AverageRank = row.AverageRank,
        AverageVp = row.AverageVp,
        BestVp = row.BestVp,
        LastPlayedUtc = row.LastPlayedUtc
    };

    private readonly record struct GamePlacement(
        bool IsBot,
        string PlayerKey,
        string DisplayName,
        int Placement,
        bool IsWin,
        int Score);

    private sealed record GlobalSummaryCache(
        int TotalFinishedGames,
        int TotalRankedPlayers,
        int TotalRankedBots,
        string? TopPlayerName,
        int TopPlayerWins,
        double TopPlayerWinRate,
        int HighestSingleGameVp,
        string? HighestVpHolderName,
        DateTime GeneratedAtUtc);
}
