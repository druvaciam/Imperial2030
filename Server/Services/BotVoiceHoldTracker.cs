using System.Collections.Concurrent;

namespace Imperial2030.Server.Services;

/// <summary>
/// Tracks per-game, auto-expiring "voice narration is falling behind" leases reported by active
/// seated human players so <see cref="BotService"/> can briefly pause before starting the next
/// bot's Rondel move until spoken commentary catches up.
///
/// Safety guarantees:
/// - Only active seated human players (verified by <c>GameHub</c> via <see cref="PresenceTracker"/>)
///   can set a hold — observers and unauthenticated callers cannot slow down a game.
/// - Every hold carries a short lease TTL (<see cref="DefaultLeaseDuration"/>) and is cleared
///   immediately on SignalR disconnect or leaving the game group.
/// - <see cref="WaitUntilClearAsync"/> enforces an absolute upper bound
///   (<see cref="DefaultMaxWaitDuration"/>) so a stalled client can never freeze a game.
/// </summary>
public sealed class BotVoiceHoldTracker
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultMaxWaitDuration = TimeSpan.FromSeconds(12);

    private readonly ConcurrentDictionary<Guid, GameHoldState> _games = new();

    public void SetHold(Guid gameId, string connectionId, bool isBehind, TimeSpan? leaseDuration = null)
    {
        if (string.IsNullOrEmpty(connectionId)) return;

        if (!isBehind)
        {
            if (_games.TryGetValue(gameId, out var existing))
            {
                existing.Remove(connectionId);
            }
            return;
        }

        var state = _games.GetOrAdd(gameId, _ => new GameHoldState());
        var expiry = DateTime.UtcNow + (leaseDuration ?? DefaultLeaseDuration);
        state.Set(connectionId, expiry);
    }

    public void ClearConnection(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return;
        foreach (var kvp in _games)
        {
            kvp.Value.Remove(connectionId);
        }
    }

    public bool HasActiveHold(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var state)) return false;
        return state.GetSoonestExpiryUtc(DateTime.UtcNow).HasValue;
    }

    public async Task WaitUntilClearAsync(
        Guid gameId,
        TimeSpan? maxWait = null,
        CancellationToken cancellationToken = default)
    {
        if (!_games.TryGetValue(gameId, out var state)) return;

        var now = DateTime.UtcNow;
        var soonestExpiry = state.GetSoonestExpiryUtc(now);
        if (!soonestExpiry.HasValue) return;

        var hardDeadline = now + (maxWait ?? DefaultMaxWaitDuration);

        while (!cancellationToken.IsCancellationRequested)
        {
            now = DateTime.UtcNow;
            if (now >= hardDeadline) return;

            var (expiry, signalTask) = state.GetExpiryAndSignal(now);
            if (!expiry.HasValue) return;

            var nextWakeup = expiry.Value < hardDeadline ? expiry.Value : hardDeadline;
            var waitSpan = nextWakeup - now;
            if (waitSpan <= TimeSpan.Zero) continue;

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(waitSpan, delayCts.Token);
            var completed = await Task.WhenAny(signalTask, delayTask);
            if (completed == signalTask)
            {
                delayCts.Cancel();
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private sealed class GameHoldState
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, DateTime> _leases = new(StringComparer.Ordinal);
        private TaskCompletionSource<bool> _changed = NewSignal();

        private static TaskCompletionSource<bool> NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Set(string connectionId, DateTime expiryUtc)
        {
            lock (_sync)
            {
                _leases[connectionId] = expiryUtc;
            }
        }

        public void Remove(string connectionId)
        {
            TaskCompletionSource<bool>? toSignal = null;
            lock (_sync)
            {
                if (_leases.Remove(connectionId))
                {
                    toSignal = _changed;
                    _changed = NewSignal();
                }
            }
            toSignal?.TrySetResult(true);
        }

        public DateTime? GetSoonestExpiryUtc(DateTime nowUtc)
        {
            lock (_sync)
            {
                return PruneAndGetSoonestLocked(nowUtc);
            }
        }

        public (DateTime? SoonestExpiryUtc, Task SignalTask) GetExpiryAndSignal(DateTime nowUtc)
        {
            lock (_sync)
            {
                var expiry = PruneAndGetSoonestLocked(nowUtc);
                return (expiry, _changed.Task);
            }
        }

        private DateTime? PruneAndGetSoonestLocked(DateTime nowUtc)
        {
            if (_leases.Count == 0) return null;

            List<string>? expired = null;
            DateTime? soonest = null;

            foreach (var kvp in _leases)
            {
                if (kvp.Value <= nowUtc)
                {
                    expired ??= new List<string>();
                    expired.Add(kvp.Key);
                }
                else if (!soonest.HasValue || kvp.Value < soonest.Value)
                {
                    soonest = kvp.Value;
                }
            }

            if (expired != null)
            {
                foreach (var key in expired) _leases.Remove(key);
            }

            return soonest;
        }
    }
}
