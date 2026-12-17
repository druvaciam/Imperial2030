using Imperial2030.Server.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Imperial2030.Server.Services;

/// <summary>
/// Multi-instance per-game distributed lock backed by Redis / Valkey.
///
/// Acquires an in-process <see cref="GameLockManager"/> lease first so threads on the same instance
/// serialize locally without polling Redis, then takes a TTL-bounded Redis lock with a unique lease
/// token, background renewal, and atomic compare-and-delete release. A crashed instance releases its
/// lock automatically once <see cref="LockTtl"/> expires.
/// </summary>
public sealed class RedisGameLockManager : IGameLockManager
{
    public static readonly TimeSpan DefaultLockTtl = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromSeconds(30);

    private const int InitialRetryDelayMs = 15;
    private const int MaxRetryDelayMs = 150;

    // Atomic compare-and-extend so a renewal can never extend another owner's lease.
    private const string ExtendLeaseLuaScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('pexpire', KEYS[1], ARGV[2]) else return 0 end";

    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisGameLockManager> _logger;
    private readonly GameLockManager _localLocks = new();
    private readonly string _keyPrefix;
    private readonly TimeSpan _lockTtl;
    private readonly TimeSpan _acquireTimeout;

    public RedisGameLockManager(
        IConnectionMultiplexer redis,
        RedisOptions options,
        ILogger<RedisGameLockManager> logger,
        TimeSpan? lockTtl = null,
        TimeSpan? acquireTimeout = null)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        string prefix = options?.ChannelPrefix ?? RedisOptions.DefaultChannelPrefix;
        _keyPrefix = $"{prefix}:lock:game:";
        _lockTtl = lockTtl ?? DefaultLockTtl;
        _acquireTimeout = acquireTimeout ?? DefaultAcquireTimeout;
    }

    public async Task<IDisposable> AcquireAsync(Guid gameId, CancellationToken cancellationToken = default)
    {
        var localLease = await _localLocks.AcquireAsync(gameId, cancellationToken).ConfigureAwait(false);
        string redisKey = $"{_keyPrefix}{gameId:N}";
        string token = Guid.NewGuid().ToString("N");
        var db = _redis.GetDatabase();
        var deadline = DateTime.UtcNow + _acquireTimeout;
        int delayMs = InitialRetryDelayMs;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (await db.LockTakeAsync(redisKey, token, _lockTtl).ConfigureAwait(false))
                {
                    return new DistributedLease(db, redisKey, token, _lockTtl, localLease, _logger);
                }

                if (DateTime.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out after {_acquireTimeout.TotalSeconds:F1}s acquiring distributed lock for game {gameId}.");
                }

                int jitter = Random.Shared.Next(0, Math.Max(1, delayMs / 2));
                await Task.Delay(delayMs + jitter, cancellationToken).ConfigureAwait(false);
                delayMs = Math.Min(MaxRetryDelayMs, delayMs * 2);
            }
        }
        catch
        {
            localLease.Dispose();
            throw;
        }
    }

    private sealed class DistributedLease : IDisposable
    {
        private readonly IDatabase _db;
        private readonly RedisKey _key;
        private readonly RedisValue _token;
        private readonly TimeSpan _ttl;
        private readonly IDisposable _localLease;
        private readonly ILogger _logger;
        private readonly Timer _renewTimer;
        private int _disposed;

        public DistributedLease(
            IDatabase db,
            string key,
            string token,
            TimeSpan ttl,
            IDisposable localLease,
            ILogger logger)
        {
            _db = db;
            _key = key;
            _token = token;
            _ttl = ttl;
            _localLease = localLease;
            _logger = logger;

            TimeSpan renewInterval = TimeSpan.FromMilliseconds(Math.Max(250, ttl.TotalMilliseconds / 3.0));
            _renewTimer = new Timer(RenewLease, null, renewInterval, renewInterval);
        }

        private void RenewLease(object? state)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _db.ScriptEvaluate(
                    ExtendLeaseLuaScript,
                    new[] { _key },
                    new RedisValue[] { _token, (long)_ttl.TotalMilliseconds },
                    CommandFlags.FireAndForget);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to renew distributed game lock {LockKey}", _key);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _renewTimer.Dispose();
            try
            {
                _db.LockRelease(_key, _token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to release distributed game lock {LockKey}; it will expire after TTL.", _key);
            }
            finally
            {
                _localLease.Dispose();
            }
        }
    }
}
