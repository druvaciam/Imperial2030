using Imperial2030.Server.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Imperial2030.Server.Services;

/// <summary>
/// Redis / Valkey Pub/Sub invalidation bus for <see cref="GameSnapshotCache"/>.
///
/// Each instance tags outgoing invalidations with its own <see cref="_instanceId"/> so subscribers
/// ignore self-echoes while peer instances immediately evict their L1 snapshot and advance their
/// generation fence.
/// </summary>
public sealed class RedisSnapshotInvalidationBus : ISnapshotInvalidationBus
{
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisSnapshotInvalidationBus> _logger;
    private readonly RedisChannel _channel;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    public RedisSnapshotInvalidationBus(
        IConnectionMultiplexer redis,
        RedisOptions options,
        ILogger<RedisSnapshotInvalidationBus> logger)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        string prefix = options?.ChannelPrefix ?? RedisOptions.DefaultChannelPrefix;
        _channel = RedisChannel.Literal($"{prefix}:snapshot-inv");
    }

    public void PublishInvalidation(Guid gameId)
    {
        try
        {
            var subscriber = _redis.GetSubscriber();
            subscriber.Publish(_channel, $"{_instanceId}:{gameId:N}", CommandFlags.FireAndForget);
        }
        catch (Exception ex)
        {
            // L1 cache still has a 30s absolute TTL ceiling, so a transient Redis publish failure
            // degrades to bounded staleness rather than failing a gameplay write.
            _logger.LogWarning(ex, "Failed to publish snapshot invalidation for game {GameId}", gameId);
        }
    }

    public IDisposable Subscribe(Action<Guid> onRemoteInvalidation)
    {
        var subscriber = _redis.GetSubscriber();
        Action<RedisChannel, RedisValue> handler = (_, value) =>
        {
            if (TryParseRemoteMessage(value.ToString(), _instanceId, out Guid gameId))
            {
                onRemoteInvalidation(gameId);
            }
        };

        subscriber.Subscribe(_channel, handler);
        return new SubscriptionHandle(subscriber, _channel, handler);
    }

    internal static bool TryParseRemoteMessage(string? payload, string localInstanceId, out Guid gameId)
    {
        gameId = Guid.Empty;
        if (string.IsNullOrEmpty(payload)) return false;

        int sep = payload.IndexOf(':');
        if (sep <= 0 || sep >= payload.Length - 1) return false;

        string senderId = payload[..sep];
        if (string.Equals(senderId, localInstanceId, StringComparison.Ordinal)) return false;

        return Guid.TryParseExact(payload[(sep + 1)..], "N", out gameId);
    }

    private sealed class SubscriptionHandle : IDisposable
    {
        private readonly ISubscriber _subscriber;
        private readonly RedisChannel _channel;
        private readonly Action<RedisChannel, RedisValue> _handler;
        private int _disposed;

        public SubscriptionHandle(ISubscriber subscriber, RedisChannel channel, Action<RedisChannel, RedisValue> handler)
        {
            _subscriber = subscriber;
            _channel = channel;
            _handler = handler;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _subscriber.Unsubscribe(_channel, _handler);
            }
        }
    }
}
