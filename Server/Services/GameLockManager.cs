namespace Imperial2030.Server.Services;

/// <summary>
/// Per-game mutual exclusion contract used by controllers and <see cref="BotService"/> to serialize
/// mutations on the same game (<see cref="Guid"/>). Implemented in-process by <see cref="GameLockManager"/>
/// for single-node deployments and backed by Redis/Valkey via <see cref="RedisGameLockManager"/> when
/// running multiple app instances.
/// </summary>
public interface IGameLockManager
{
    Task<IDisposable> AcquireAsync(Guid gameId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Serializes mutating operations on the same game (<see cref="Guid"/>) within the server process so
/// concurrent HTTP requests (e.g., simultaneous lobby joins, simultaneous multi-defender battle responses,
/// or a human action racing with <see cref="BotService"/>) cannot read stale state and violate invariants
/// or trigger <c>DbUpdateConcurrencyException</c>.
///
/// Entries are reference-counted and evicted when the last holder/waiter releases, so finished games do
/// not accumulate in memory over the lifetime of the process.
/// </summary>
public sealed class GameLockManager : IGameLockManager
{
    /// <summary>
    /// Fallback instance for direct controller/service construction in unit tests that do not go through DI.
    /// Production and integration test hosts register a per-host singleton via DI.
    /// </summary>
    public static GameLockManager Shared { get; } = new();

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Guid, LockEntry> _locks = new();

    /// <summary>Test seam: number of currently active/contended per-game lock entries.</summary>
    internal int ActiveLockCount
    {
        get
        {
            lock (_gate) return _locks.Count;
        }
    }

    public async Task<IDisposable> AcquireAsync(Guid gameId, CancellationToken cancellationToken = default)
    {
        LockEntry entry;
        lock (_gate)
        {
            if (!_locks.TryGetValue(gameId, out entry!))
            {
                entry = new LockEntry();
                _locks[gameId] = entry;
            }
            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            DecrementAndCleanup(gameId, entry);
            throw;
        }

        return new Lease(this, gameId, entry);
    }

    private void Release(Guid gameId, LockEntry entry)
    {
        entry.Semaphore.Release();
        DecrementAndCleanup(gameId, entry);
    }

    private void DecrementAndCleanup(Guid gameId, LockEntry entry)
    {
        bool shouldDispose = false;
        lock (_gate)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 && _locks.TryGetValue(gameId, out var current) && ReferenceEquals(current, entry))
            {
                _locks.Remove(gameId);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private sealed class Lease : IDisposable
    {
        private readonly GameLockManager _owner;
        private readonly Guid _gameId;
        private readonly LockEntry _entry;
        private int _disposed;

        public Lease(GameLockManager owner, Guid gameId, LockEntry entry)
        {
            _owner = owner;
            _gameId = gameId;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.Release(_gameId, _entry);
            }
        }
    }
}
