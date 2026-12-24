using Imperial2030.Shared.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Imperial2030.Server.Services;

/// <summary>
/// Optional cross-instance invalidation bus for <see cref="GameSnapshotCache"/>.
/// When configured (e.g. Redis Pub/Sub), every local write invalidation is broadcast to peer
/// instances so they immediately bump their generation fence and evict their L1 cache entry.
/// </summary>
public interface ISnapshotInvalidationBus
{
    void PublishInvalidation(Guid gameId);
    IDisposable Subscribe(Action<Guid> onRemoteInvalidation);
}

/// <summary>
/// Immutable, caller-neutral cached snapshot of a game's board state plus its recent action tail.
/// Caller-specific fields (<c>IsCurrentUserInGame</c>, <c>IsCurrentUserHost</c>, <c>JoinCode</c>,
/// and live <see cref="PresenceTracker"/> flags) are stamped onto a fresh shallow copy per request.
/// </summary>
public sealed record CachedGameSnapshot(
    GameDetailDto BaseDto,
    string? PrivateJoinCode,
    IReadOnlyList<GameActionDto> RecentActions,
    bool HasAllActions);

/// <summary>
/// Write-invalidated in-memory snapshot cache for <c>GET /api/games/{id}</c>.
///
/// Every <c>GameUpdated</c> SignalR broadcast triggers all players and observers in a game to fetch
/// the exact same state simultaneously. Caching the caller-neutral board snapshot + recent action tail
/// turns 6–10+ concurrent PostgreSQL reads per move into 1 read, and invalidates immediately on every
/// write in <see cref="Controllers.GamesController"/>, <see cref="Controllers.ManeuverController"/>,
/// and <see cref="BotService"/>.
/// </summary>
public sealed class GameSnapshotCache : IDisposable
{
    public const int RecentActionsTailSize = 50;
    public const int MaxTrackedVersions = 4096;
    public static readonly TimeSpan DefaultSlidingExpiration = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultAbsoluteExpiration = TimeSpan.FromSeconds(30);

    private readonly IMemoryCache _cache;
    private readonly ISnapshotInvalidationBus? _invalidationBus;
    private readonly IDisposable? _busSubscription;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, long> _versions = new();
    private long _nextVersion;
    private long _evictedFloorVersion;

    /// <summary>Test seam: number of per-game generation entries currently retained in memory.</summary>
    internal int TrackedVersionCount
    {
        get
        {
            lock (_gate) return _versions.Count;
        }
    }

    public GameSnapshotCache(IMemoryCache cache, ISnapshotInvalidationBus? invalidationBus = null)
    {
        _cache = cache;
        _invalidationBus = invalidationBus;
        _busSubscription = _invalidationBus?.Subscribe(InvalidateLocal);
    }

    public void Dispose()
    {
        _busSubscription?.Dispose();
    }

    private static string Key(Guid gameId) => $"game-snapshot:{gameId:N}";

    public bool TryGet(Guid gameId, out CachedGameSnapshot? snapshot)
    {
        if (_cache.TryGetValue(Key(gameId), out CachedGameSnapshot? found) && found != null)
        {
            snapshot = found;
            return true;
        }
        snapshot = null;
        return false;
    }

    /// <summary>
    /// Captures the game's current invalidation generation before reading from the database.
    /// Pass the returned token to <see cref="TrySet"/> so an in-flight read cannot cache a
    /// pre-write snapshot after a concurrent mutation has already called <see cref="Invalidate"/>.
    /// </summary>
    public long CaptureVersion(Guid gameId)
    {
        lock (_gate)
        {
            return _versions.TryGetValue(gameId, out long version) ? version : _evictedFloorVersion;
        }
    }

    /// <summary>
    /// Stores <paramref name="snapshot"/> only if no <see cref="Invalidate"/> occurred for
    /// <paramref name="gameId"/> since <paramref name="expectedVersion"/> was captured.
    /// Returns <c>false</c> when a concurrent write raced with the read.
    /// </summary>
    public bool TrySet(Guid gameId, long expectedVersion, CachedGameSnapshot snapshot)
    {
        lock (_gate)
        {
            long currentVersion = _versions.TryGetValue(gameId, out long version)
                ? version
                : _evictedFloorVersion;
            if (currentVersion != expectedVersion)
            {
                return false;
            }

            var options = new MemoryCacheEntryOptions
            {
                SlidingExpiration = DefaultSlidingExpiration,
                AbsoluteExpirationRelativeToNow = DefaultAbsoluteExpiration
            };
            _cache.Set(Key(gameId), snapshot, options);
            return true;
        }
    }

    public void Invalidate(Guid gameId)
    {
        InvalidateLocal(gameId);
        _invalidationBus?.PublishInvalidation(gameId);
    }

    /// <summary>
    /// Bumps the local invalidation generation and evicts the L1 cache entry without re-publishing
    /// to peer nodes (used as the callback for remote invalidation events).
    /// </summary>
    public void InvalidateLocal(Guid gameId)
    {
        lock (_gate)
        {
            _versions[gameId] = ++_nextVersion;
            if (_versions.Count > MaxTrackedVersions)
            {
                PruneOldVersionsLocked();
            }
            _cache.Remove(Key(gameId));
        }
    }

    private void PruneOldVersionsLocked()
    {
        // Evict the oldest half of tracked game versions and advance _evictedFloorVersion so any
        // pre-pruning in-flight read fails safe (rejected by TrySet) rather than caching stale data.
        int targetRemove = _versions.Count - (MaxTrackedVersions / 2);
        if (targetRemove <= 0) return;

        var oldest = _versions.OrderBy(kv => kv.Value).Take(targetRemove).ToList();
        long maxEvicted = _evictedFloorVersion;
        foreach (var kv in oldest)
        {
            _versions.Remove(kv.Key);
            if (kv.Value > maxEvicted)
            {
                maxEvicted = kv.Value;
            }
        }
        _evictedFloorVersion = maxEvicted;
    }

    /// <summary>
    /// Attempts to satisfy an actions request (full or incremental <paramref name="sinceActionIndex"/>)
    /// from the cached recent-actions tail without touching the database.
    /// </summary>
    public static bool TrySliceRecentActions(
        CachedGameSnapshot snapshot,
        long? sinceActionIndex,
        out List<GameActionDto> actions)
    {
        if (!sinceActionIndex.HasValue)
        {
            if (snapshot.HasAllActions)
            {
                actions = snapshot.RecentActions.ToList();
                return true;
            }
            actions = new List<GameActionDto>();
            return false;
        }

        long threshold = sinceActionIndex.Value;
        if (snapshot.HasAllActions)
        {
            actions = snapshot.RecentActions.Where(a => a.OrderIndex > threshold).ToList();
            return true;
        }

        // RecentActions is a contiguous suffix ending at the newest action. If the caller already has
        // an OrderIndex at or after the oldest cached tail entry, every newer action is guaranteed to be
        // in RecentActions.
        if (snapshot.RecentActions.Count > 0 && threshold >= snapshot.RecentActions[0].OrderIndex)
        {
            actions = snapshot.RecentActions.Where(a => a.OrderIndex > threshold).ToList();
            return true;
        }

        actions = new List<GameActionDto>();
        return false;
    }

    /// <summary>
    /// Produces a caller-specific <see cref="GameDetailDto"/> without mutating the cached base object.
    /// </summary>
    public static GameDetailDto MaterializeForCaller(
        CachedGameSnapshot snapshot,
        string? userId,
        PresenceTracker? presence,
        List<GameActionDto> actions)
    {
        var b = snapshot.BaseDto;
        string gameIdStr = b.Id.ToString();

        bool isInGame = userId != null && b.Players.Any(p => !p.IsBot && p.UserId == userId);
        bool isHost = userId != null && b.Players.Any(p => !p.IsBot && p.UserId == userId && p.IsHost);

        var players = new List<PlayerDto>(b.Players.Count);
        foreach (var p in b.Players)
        {
            players.Add(new PlayerDto
            {
                Id = p.Id,
                UserId = p.UserId,
                UserName = p.UserName,
                IsHost = p.IsHost,
                Cash = p.Cash,
                IsBot = p.IsBot,
                IsOnline = p.IsBot || (presence?.IsUserOnline(p.UserId) ?? false),
                IsActiveInGame = p.IsBot || (presence?.IsUserActiveInGame(gameIdStr, p.UserId) ?? false),
                Bonds = p.Bonds
            });
        }

        return new GameDetailDto
        {
            Id = b.Id,
            Name = b.Name,
            Status = b.Status,
            CreatedAt = b.CreatedAt,
            FinishedAt = b.FinishedAt,
            PlayerCount = b.PlayerCount,
            MaxPlayers = b.MaxPlayers,
            IsPrivate = b.IsPrivate,
            JoinCode = isHost ? snapshot.PrivateJoinCode : null,
            IsCurrentUserInGame = isInGame,
            IsCurrentUserHost = isHost,
            HostName = b.HostName,
            MaxPower = b.MaxPower,
            TurnCount = b.TurnCount,
            VariantBonusOnlyForTaxIncreases = b.VariantBonusOnlyForTaxIncreases,
            WinnerName = b.WinnerName,
            IsPaused = b.IsPaused,
            AllowSeatTakeover = b.AllowSeatTakeover,
            OpenSeatCount = b.OpenSeatCount,
            IsAllBots = b.IsAllBots,
            Players = players,
            CurrentTurnNation = b.CurrentTurnNation,
            NationStates = b.NationStates,
            AvailableBonds = b.AvailableBonds,
            Territories = b.Territories,
            Units = b.Units,
            InvestorCardHolderId = b.InvestorCardHolderId,
            IsInvestorTurn = b.IsInvestorTurn,
            ActingPlayerId = b.ActingPlayerId,
            ManeuverState = b.ManeuverState,
            Actions = actions,
            PendingBattleTerritoryId = b.PendingBattleTerritoryId,
            PendingBattleAggressorNation = b.PendingBattleAggressorNation,
            PendingBattleDefenders = b.PendingBattleDefenders,
            PendingSwissBankForceNation = b.PendingSwissBankForceNation,
            PendingSwissBankResponders = b.PendingSwissBankResponders
        };
    }
}
