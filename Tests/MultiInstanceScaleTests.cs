using System.Collections.Concurrent;
using System.Net;
using Imperial2030.Server.Configuration;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace Imperial2030.Tests;

public class MultiInstanceScaleTests : IClassFixture<CustomWebApplicationFactory<Program>>
{
    private readonly CustomWebApplicationFactory<Program> _factory;

    public MultiInstanceScaleTests(CustomWebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task HealthEndpoint_ReturnsOkWithoutAuthentication()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void SingleNodeMode_WithoutRedis_ResolvesInProcessLockAndNoBus()
    {
        var opts = RedisOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.False(opts.IsEnabled);
        Assert.Equal(RedisOptions.DefaultChannelPrefix, opts.ChannelPrefix);

        var lockMgr = _factory.Services.GetRequiredService<IGameLockManager>();
        Assert.IsType<GameLockManager>(lockMgr);
        Assert.Null(_factory.Services.GetService<ISnapshotInvalidationBus>());
    }

    [Fact]
    public void RedisSnapshotInvalidationBus_IgnoresSelfEchoAndParsesPeerMessages()
    {
        var gameId = Guid.NewGuid();
        string localId = "nodeA";
        string peerId = "nodeB";

        Assert.False(RedisSnapshotInvalidationBus.TryParseRemoteMessage($"{localId}:{gameId:N}", localId, out _));
        Assert.True(RedisSnapshotInvalidationBus.TryParseRemoteMessage($"{peerId}:{gameId:N}", localId, out var parsed));
        Assert.Equal(gameId, parsed);
        Assert.False(RedisSnapshotInvalidationBus.TryParseRemoteMessage("malformed", localId, out _));
        Assert.False(RedisSnapshotInvalidationBus.TryParseRemoteMessage($"{peerId}:not-a-guid", localId, out _));
    }

    [Fact]
    public void GameSnapshotCache_RemoteInvalidationBus_EvictsPeerAndFencesInFlightRead()
    {
        var bus = new InMemoryTestInvalidationBus();
        using var memA = new MemoryCache(new MemoryCacheOptions());
        using var memB = new MemoryCache(new MemoryCacheOptions());
        using var cacheA = new GameSnapshotCache(memA, bus.CreatePeerBus("nodeA"));
        using var cacheB = new GameSnapshotCache(memB, bus.CreatePeerBus("nodeB"));

        var gameId = Guid.NewGuid();
        var snapV0 = new CachedGameSnapshot(new GameDetailDto { Id = gameId, TurnCount = 0 }, null, Array.Empty<GameActionDto>(), true);
        var snapV1 = new CachedGameSnapshot(new GameDetailDto { Id = gameId, TurnCount = 1 }, null, Array.Empty<GameActionDto>(), true);

        // Node B caches v0.
        long vB0 = cacheB.CaptureVersion(gameId);
        Assert.True(cacheB.TrySet(gameId, vB0, snapV0));
        Assert.True(cacheB.TryGet(gameId, out _));

        // Node A writes & invalidates -> Node B's L1 cache is evicted immediately via bus.
        cacheA.Invalidate(gameId);
        Assert.False(cacheB.TryGet(gameId, out _));

        // Simulate Node B having an in-flight read started BEFORE Node A invalidated -> TrySet must be rejected.
        long vBStale = cacheB.CaptureVersion(gameId);
        cacheA.Invalidate(gameId);
        Assert.False(cacheB.TrySet(gameId, vBStale, snapV0));
        Assert.False(cacheB.TryGet(gameId, out _));

        // Fresh read on Node B succeeds and stores v1.
        long vBFresh = cacheB.CaptureVersion(gameId);
        Assert.True(cacheB.TrySet(gameId, vBFresh, snapV1));
        Assert.True(cacheB.TryGet(gameId, out var cached));
        Assert.Equal(1, cached!.BaseDto.TurnCount);
    }

    [Fact]
    public async Task RedisGameLockManager_SerializesConcurrentAcquisitionsAcrossTwoInstances()
    {
        var store = new ConcurrentDictionary<string, string>();
        var dbMock = new Mock<IDatabase>();
        dbMock.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan _, CommandFlags _) =>
                store.TryAdd(key.ToString(), val.ToString()));
        dbMock.Setup(d => d.LockRelease(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .Returns((RedisKey key, RedisValue val, CommandFlags _) =>
                store.TryRemove(new KeyValuePair<string, string>(key.ToString(), val.ToString())));

        var muxMock = new Mock<IConnectionMultiplexer>();
        muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);

        var opts = new RedisOptions("localhost:6379", "test");
        var nodeA = new RedisGameLockManager(muxMock.Object, opts, NullLogger<RedisGameLockManager>.Instance);
        var nodeB = new RedisGameLockManager(muxMock.Object, opts, NullLogger<RedisGameLockManager>.Instance);

        var gameId = Guid.NewGuid();
        int activeHolders = 0;
        int maxConcurrentHolders = 0;
        int completed = 0;

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            var mgr = i % 2 == 0 ? nodeA : nodeB;
            using var lease = await mgr.AcquireAsync(gameId);
            int now = Interlocked.Increment(ref activeHolders);
            lock (store)
            {
                if (now > maxConcurrentHolders) maxConcurrentHolders = now;
            }
            await Task.Delay(10);
            Interlocked.Decrement(ref activeHolders);
            Interlocked.Increment(ref completed);
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(12, completed);
        Assert.Equal(1, maxConcurrentHolders);
        Assert.Empty(store);
    }

    [Fact]
    public void BotService_BeginDrain_PreventsFurtherTriggersAndDrainsImmediatelyWhenIdle()
    {
        var botService = new BotService(
            new Mock<IServiceScopeFactory>().Object,
            new Mock<IHubContext<GameHub>>().Object,
            new List<IBotStrategy>(),
            new Mock<ILogger<BotService>>().Object);

        Assert.True(botService.BeginDrain(TimeSpan.FromSeconds(1)));
        // TriggerBotTurn after drain must be a safe no-op.
        botService.TriggerBotTurn(Guid.NewGuid(), delayMs: 0);
    }

    private sealed class InMemoryTestInvalidationBus
    {
        private readonly List<(string NodeId, Action<Guid> Handler)> _subscribers = new();

        public ISnapshotInvalidationBus CreatePeerBus(string nodeId) => new PeerBus(this, nodeId);

        private void Publish(string senderNodeId, Guid gameId)
        {
            List<(string NodeId, Action<Guid> Handler)> snapshot;
            lock (_subscribers) snapshot = _subscribers.ToList();
            foreach (var (nodeId, handler) in snapshot)
            {
                if (nodeId != senderNodeId) handler(gameId);
            }
        }

        private sealed class PeerBus : ISnapshotInvalidationBus
        {
            private readonly InMemoryTestInvalidationBus _parent;
            private readonly string _nodeId;

            public PeerBus(InMemoryTestInvalidationBus parent, string nodeId)
            {
                _parent = parent;
                _nodeId = nodeId;
            }

            public void PublishInvalidation(Guid gameId) => _parent.Publish(_nodeId, gameId);

            public IDisposable Subscribe(Action<Guid> onRemoteInvalidation)
            {
                var entry = (_nodeId, onRemoteInvalidation);
                lock (_parent._subscribers) _parent._subscribers.Add(entry);
                return new Unsub(_parent, entry);
            }

            private sealed class Unsub : IDisposable
            {
                private readonly InMemoryTestInvalidationBus _parent;
                private readonly (string, Action<Guid>) _entry;
                public Unsub(InMemoryTestInvalidationBus parent, (string, Action<Guid>) entry) { _parent = parent; _entry = entry; }
                public void Dispose() { lock (_parent._subscribers) _parent._subscribers.Remove(_entry); }
            }
        }
    }
}
