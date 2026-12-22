using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Imperial2030.Server.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Imperial2030.Server.Services;

public enum ObserverRejectionReason
{
    None = 0,
    PerGameLimitReached = 1,
    ServerLimitReached = 2
}

public class PresenceTracker
{
    private readonly ConcurrentDictionary<string, string> _connectionUsers = new();
    private readonly ConcurrentDictionary<string, int> _userConnections = new();

    // gameId -> (observerKey -> connection count) for distinct-viewer UI badge counts.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _gameObservers = new();
    // All observer admission state below is guarded exclusively by _observerAdmissionLock:
    //   _connectionObservedGames: connectionId -> (gameId -> observerKey)
    //   _gameObserverConnectionCounts / _totalObserverConnections: live per-game & global connection caps.
    private readonly object _observerAdmissionLock = new();
    private readonly Dictionary<string, Dictionary<string, string>> _connectionObservedGames = new();
    private readonly Dictionary<string, int> _gameObserverConnectionCounts = new();
    private int _totalObserverConnections;

    // gameId -> (userId -> connection count)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _gamePlayers = new();
    // connectionId -> list of gameIds played
    private readonly ConcurrentDictionary<string, HashSet<string>> _connectionPlayedGames = new();

    public ObserverLimits Limits { get; }

    public PresenceTracker() : this(ObserverLimits.FromCurrentHardware())
    {
    }

    [ActivatorUtilitiesConstructor]
    public PresenceTracker(ObserverLimits limits)
    {
        Limits = limits ?? throw new ArgumentNullException(nameof(limits));
    }

    public void UserConnected(string userId, string connectionId)
    {
        _connectionUsers[connectionId] = userId;
        _userConnections.AddOrUpdate(userId, 1, (_, count) => count + 1);
    }

    public (Dictionary<string, int> ObserverUpdates, Dictionary<string, List<string>> PlayerUpdates) UserDisconnected(string connectionId)
    {
        var observerUpdates = new Dictionary<string, int>();
        var playerUpdates = new Dictionary<string, List<string>>(); // gameId -> list of userIds that disconnected play status

        // Release any observed games even for anonymous connections that never registered in _connectionUsers.
        List<KeyValuePair<string, string>>? observedEntries = null;
        lock (_observerAdmissionLock)
        {
            if (_connectionObservedGames.Remove(connectionId, out var observedGames))
            {
                observedEntries = observedGames.ToList();
                foreach (var entry in observedEntries)
                {
                    DecrementObserverConnectionCountLocked(entry.Key);
                }
            }
        }

        if (observedEntries != null)
        {
            foreach (var (gameId, observerKey) in observedEntries)
            {
                if (_gameObservers.TryGetValue(gameId, out var observers))
                {
                    DecrementOrRemove(observers, observerKey);
                    observerUpdates[gameId] = observers.Count(kvp => kvp.Value > 0);
                    DropIfEmpty(_gameObservers, gameId, observers);
                }
            }
        }

        if (_connectionUsers.TryRemove(connectionId, out var userId))
        {
            DecrementOrRemove(_userConnections, userId);

            if (_connectionPlayedGames.TryRemove(connectionId, out var playedGames))
            {
                HashSet<string> gamesToUpdate;
                lock (playedGames) { gamesToUpdate = new HashSet<string>(playedGames); }

                foreach (var gameId in gamesToUpdate)
                {
                    if (_gamePlayers.TryGetValue(gameId, out var players))
                    {
                        DecrementOrRemove(players, userId);

                        if (!playerUpdates.ContainsKey(gameId)) playerUpdates[gameId] = new List<string>();
                        playerUpdates[gameId].Add(userId);

                        DropIfEmpty(_gamePlayers, gameId, players);
                    }
                }
            }
        }
        return (observerUpdates, playerUpdates);
    }

    /// <summary>
    /// Atomically admits an observer connection if both the per-game and server-wide connection
    /// limits allow it. Idempotent when the same <paramref name="connectionId"/> is already watching
    /// <paramref name="gameId"/>.
    /// </summary>
    public bool TryAddObserver(
        string gameId,
        string observerKey,
        string connectionId,
        out int observerCount,
        out ObserverRejectionReason rejectionReason)
    {
        lock (_observerAdmissionLock)
        {
            if (_connectionObservedGames.TryGetValue(connectionId, out var existing) && existing.ContainsKey(gameId))
            {
                observerCount = GetObserverCount(gameId);
                rejectionReason = ObserverRejectionReason.None;
                return true;
            }

            int gameCount = _gameObserverConnectionCounts.GetValueOrDefault(gameId, 0);
            if (gameCount >= Limits.MaxObserversPerGame)
            {
                observerCount = GetObserverCount(gameId);
                rejectionReason = ObserverRejectionReason.PerGameLimitReached;
                return false;
            }

            if (_totalObserverConnections >= Limits.MaxTotalObservers)
            {
                observerCount = GetObserverCount(gameId);
                rejectionReason = ObserverRejectionReason.ServerLimitReached;
                return false;
            }

            if (existing == null)
            {
                existing = new Dictionary<string, string>();
                _connectionObservedGames[connectionId] = existing;
            }
            existing[gameId] = observerKey;
            _gameObserverConnectionCounts[gameId] = gameCount + 1;
            _totalObserverConnections++;
        }

        var observers = _gameObservers.GetOrAdd(gameId, _ => new ConcurrentDictionary<string, int>());
        observers.AddOrUpdate(observerKey, 1, (_, count) => count + 1);

        observerCount = observers.Count(kvp => kvp.Value > 0);
        rejectionReason = ObserverRejectionReason.None;
        return true;
    }

    public int AddObserver(string gameId, string userId, string connectionId)
    {
        TryAddObserver(gameId, userId, connectionId, out int count, out _);
        return count;
    }

    public int RemoveObserver(string gameId, string userId, string connectionId)
    {
        TryRemoveObserver(gameId, connectionId, out int remaining);
        return remaining;
    }

    public bool TryRemoveObserver(string gameId, string connectionId, out int remainingObservers)
    {
        string? removedKey = null;
        lock (_observerAdmissionLock)
        {
            if (_connectionObservedGames.TryGetValue(connectionId, out var observed)
                && observed.Remove(gameId, out removedKey))
            {
                DecrementObserverConnectionCountLocked(gameId);
                if (observed.Count == 0)
                {
                    _connectionObservedGames.Remove(connectionId);
                }
            }
        }

        if (removedKey == null)
        {
            remainingObservers = GetObserverCount(gameId);
            return false;
        }

        if (_gameObservers.TryGetValue(gameId, out var observers))
        {
            DecrementOrRemove(observers, removedKey);
            remainingObservers = observers.Count(kvp => kvp.Value > 0);
            DropIfEmpty(_gameObservers, gameId, observers);
            return true;
        }

        remainingObservers = 0;
        return true;
    }

    public int GetObserverCount(string gameId)
    {
        if (_gameObservers.TryGetValue(gameId, out var observers))
        {
            return observers.Count(kvp => kvp.Value > 0);
        }
        return 0;
    }

    public int GetObserverConnectionCount(string gameId)
    {
        lock (_observerAdmissionLock)
        {
            return _gameObserverConnectionCounts.GetValueOrDefault(gameId, 0);
        }
    }

    public int TotalObserverConnectionCount
    {
        get
        {
            lock (_observerAdmissionLock)
            {
                return _totalObserverConnections;
            }
        }
    }

    public void AddActivePlayer(string gameId, string userId, string connectionId)
    {
        _connectionPlayedGames.AddOrUpdate(connectionId,
            _ => new HashSet<string> { gameId },
            (_, set) => { lock (set) { set.Add(gameId); } return set; });

        var players = _gamePlayers.GetOrAdd(gameId, _ => new ConcurrentDictionary<string, int>());
        players.AddOrUpdate(userId, 1, (_, count) => count + 1);
    }

    public void RemoveActivePlayer(string gameId, string userId, string connectionId)
    {
        if (_connectionPlayedGames.TryGetValue(connectionId, out var set))
        {
            lock (set) { set.Remove(gameId); }
        }

        if (_gamePlayers.TryGetValue(gameId, out var players))
        {
            DecrementOrRemove(players, userId);
            DropIfEmpty(_gamePlayers, gameId, players);
        }
    }

    public bool IsUserActiveInGame(string gameId, string userId)
    {
        if (_gamePlayers.TryGetValue(gameId, out var players))
        {
            return players.TryGetValue(userId, out var count) && count > 0;
        }
        return false;
    }

    public int GetActivePlayerCount(string gameId)
    {
        if (_gamePlayers.TryGetValue(gameId, out var players))
        {
            return players.Count(kvp => kvp.Value > 0);
        }
        return 0;
    }

    public HashSet<Guid> GetActiveGameIds()
    {
        var activeIds = new HashSet<Guid>();
        foreach (var (gameIdStr, players) in _gamePlayers)
        {
            if (Guid.TryParse(gameIdStr, out var gameId) && players.Any(kvp => kvp.Value > 0))
            {
                activeIds.Add(gameId);
            }
        }
        return activeIds;
    }

    public bool IsUserOnline(string userId)
    {
        return _userConnections.TryGetValue(userId, out var count) && count > 0;
    }

    /// <summary>
    /// Forgets a game outright. Called when a game is deleted: nobody has disconnected, so the
    /// per-connection cleanup paths above would never reach these entries.
    /// </summary>
    public void RemoveGame(string gameId)
    {
        lock (_observerAdmissionLock)
        {
            if (_gameObserverConnectionCounts.Remove(gameId, out int removedCount))
            {
                _totalObserverConnections = System.Math.Max(0, _totalObserverConnections - removedCount);
            }

            List<string>? emptyConnections = null;
            foreach (var kvp in _connectionObservedGames)
            {
                if (kvp.Value.Remove(gameId) && kvp.Value.Count == 0)
                {
                    emptyConnections ??= new List<string>();
                    emptyConnections.Add(kvp.Key);
                }
            }
            if (emptyConnections != null)
            {
                foreach (var connId in emptyConnections)
                {
                    _connectionObservedGames.Remove(connId);
                }
            }
        }

        _gameObservers.TryRemove(gameId, out _);
        _gamePlayers.TryRemove(gameId, out _);
    }

    private void DecrementObserverConnectionCountLocked(string gameId)
    {
        if (_gameObserverConnectionCounts.TryGetValue(gameId, out int current))
        {
            if (current <= 1)
            {
                _gameObserverConnectionCounts.Remove(gameId);
            }
            else
            {
                _gameObserverConnectionCounts[gameId] = current - 1;
            }
        }
        _totalObserverConnections = System.Math.Max(0, _totalObserverConnections - 1);
    }

    // --- Diagnostics -------------------------------------------------------------------------------
    // The presence API filters zero-valued entries out, so a leaked entry is invisible through it. These
    // expose the raw dictionary sizes so the pruning above is actually assertable.

    public int TrackedUserCount => _userConnections.Count;
    public int TrackedObserverGameCount => _gameObservers.Count;
    public int TrackedActivePlayerGameCount => _gamePlayers.Count;

    // --- Pruning helpers ---------------------------------------------------------------------------

    /// <summary>
    /// Decrements a per-key connection count, removing the key once it reaches zero instead of leaving a
    /// permanent 0 behind.
    /// </summary>
    private static void DecrementOrRemove(ConcurrentDictionary<string, int> counts, string key)
    {
        int updated = counts.AddOrUpdate(key, 0, (_, count) => System.Math.Max(0, count - 1));
        if (updated != 0) return;

        // Value-matched removal: a reconnect that raced with this will have bumped the count above zero,
        // and this call then leaves it alone rather than dropping a live entry.
        counts.TryRemove(new KeyValuePair<string, int>(key, 0));
    }

    /// <summary>
    /// Drops a game's per-user dictionary once nobody is left in it.
    /// </summary>
    /// <remarks>
    /// Reference-matched removal, then re-added if a concurrent Add* populated the very instance being
    /// removed. Presence is advisory UI state, so the remaining window is a count that corrects itself on
    /// the next join or disconnect rather than anything the game rules depend on.
    /// </remarks>
    private static void DropIfEmpty(ConcurrentDictionary<string, ConcurrentDictionary<string, int>> games,
                                    string gameId,
                                    ConcurrentDictionary<string, int> entries)
    {
        if (!entries.IsEmpty) return;

        if (games.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, int>>(gameId, entries))
            && !entries.IsEmpty)
        {
            games.TryAdd(gameId, entries);
        }
    }
}
