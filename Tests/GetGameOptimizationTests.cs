using System.Net.Http.Json;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Imperial2030.Tests;

public class GetGameOptimizationTests : IClassFixture<CustomWebApplicationFactory<Program>>
{
    private readonly CustomWebApplicationFactory<Program> _factory;

    public GetGameOptimizationTests(CustomWebApplicationFactory<Program> factory) => _factory = factory;

    private HttpClient CreateClientAs(string? userId)
    {
        var client = _factory.CreateClient();
        if (userId != null)
        {
            client.DefaultRequestHeaders.Add("X-Test-User", userId);
        }
        return client;
    }

    private async Task EnsureUserAsync(string userId)
    {
        using var scope = _factory.Services.CreateScope();
        var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (!await ctx.Users.AnyAsync(u => u.Id == userId))
        {
            ctx.Users.Add(new ApplicationUser { Id = userId, UserName = userId, NormalizedUserName = userId.ToUpperInvariant() });
            await ctx.SaveChangesAsync();
        }
    }

    [Fact]
    public void GameSnapshotCache_MaterializeForCaller_IsolatesHostJoinCodeMembershipAndPresence()
    {
        var gameId = Guid.NewGuid();
        var hostPlayerId = Guid.NewGuid();
        var guestPlayerId = Guid.NewGuid();

        var baseDto = new GameDetailDto
        {
            Id = gameId,
            Name = "PrivateCacheTest",
            IsPrivate = true,
            JoinCode = null,
            Players = new List<PlayerDto>
            {
                new() { Id = hostPlayerId, UserId = "host-u", UserName = "Host", IsHost = true, IsBot = false },
                new() { Id = guestPlayerId, UserId = "player-u", UserName = "Player2", IsHost = false, IsBot = false }
            }
        };
        var tail = Enumerable.Range(51, 50)
            .Select(i => new GameActionDto { Id = Guid.NewGuid(), OrderIndex = i, ActionType = "Move", PlayerName = "Host" })
            .ToList();
        var snapshot = new CachedGameSnapshot(baseDto, "SECRET123", tail, HasAllActions: false);

        var presence = new PresenceTracker();
        presence.UserConnected("host-u", "conn-1");
        presence.AddActivePlayer(gameId.ToString(), "host-u", "conn-1");

        // Tail slicing: within cached suffix -> true, strictly newer entries only.
        Assert.True(GameSnapshotCache.TrySliceRecentActions(snapshot, 98, out var delta));
        Assert.Equal(new long[] { 99, 100 }, delta.Select(a => a.OrderIndex).ToArray());

        // Tail slicing: older than suffix when HasAllActions == false -> false (DB fallback).
        Assert.False(GameSnapshotCache.TrySliceRecentActions(snapshot, 10, out _));
        Assert.False(GameSnapshotCache.TrySliceRecentActions(snapshot, null, out _));

        // Caller materialization: host sees JoinCode; non-host and anonymous never do.
        var hostDto = GameSnapshotCache.MaterializeForCaller(snapshot, "host-u", presence, delta);
        Assert.True(hostDto.IsCurrentUserHost);
        Assert.True(hostDto.IsCurrentUserInGame);
        Assert.Equal("SECRET123", hostDto.JoinCode);
        Assert.True(hostDto.Players.Single(p => p.Id == hostPlayerId).IsOnline);
        Assert.True(hostDto.Players.Single(p => p.Id == hostPlayerId).IsActiveInGame);
        Assert.False(hostDto.Players.Single(p => p.Id == guestPlayerId).IsOnline);

        var playerDto = GameSnapshotCache.MaterializeForCaller(snapshot, "player-u", presence, delta);
        Assert.False(playerDto.IsCurrentUserHost);
        Assert.True(playerDto.IsCurrentUserInGame);
        Assert.Null(playerDto.JoinCode);

        var anonDto = GameSnapshotCache.MaterializeForCaller(snapshot, null, presence, delta);
        Assert.False(anonDto.IsCurrentUserHost);
        Assert.False(anonDto.IsCurrentUserInGame);
        Assert.Null(anonDto.JoinCode);

        // Cached base DTO must remain caller-neutral and unmodified.
        Assert.Null(snapshot.BaseDto.JoinCode);
        Assert.False(snapshot.BaseDto.IsCurrentUserHost);
    }

    [Fact]
    public void GameSnapshotCache_TrySet_RejectsStaleSnapshotAfterConcurrentInvalidate()
    {
        using var mem = new MemoryCache(new MemoryCacheOptions());
        var cache = new GameSnapshotCache(mem);
        var gameId = Guid.NewGuid();

        // Reader captures version before DB read.
        long vBefore = cache.CaptureVersion(gameId);

        // Concurrent writer commits and invalidates while cache is still empty.
        cache.Invalidate(gameId);

        // Stale reader tries to populate cache with pre-write snapshot -> must be rejected.
        var stale = new CachedGameSnapshot(
            new GameDetailDto { Id = gameId, TurnCount = 0 },
            PrivateJoinCode: null,
            Array.Empty<GameActionDto>(),
            HasAllActions: true);
        Assert.False(cache.TrySet(gameId, vBefore, stale));
        Assert.False(cache.TryGet(gameId, out _));

        // Fresh reader captures new version and populates cache -> succeeds.
        long vAfter = cache.CaptureVersion(gameId);
        var fresh = new CachedGameSnapshot(
            new GameDetailDto { Id = gameId, TurnCount = 1 },
            PrivateJoinCode: null,
            Array.Empty<GameActionDto>(),
            HasAllActions: true);
        Assert.True(cache.TrySet(gameId, vAfter, fresh));
        Assert.True(cache.TryGet(gameId, out var cached));
        Assert.Equal(1, cached!.BaseDto.TurnCount);
    }

    [Fact]
    public void GameSnapshotCache_VersionsDictionary_StaysBoundedUnderHighChurnWhileFencingStaleReads()
    {
        using var mem = new MemoryCache(new MemoryCacheOptions());
        var cache = new GameSnapshotCache(mem);

        var targetGameId = Guid.NewGuid();
        long vBefore = cache.CaptureVersion(targetGameId);
        cache.Invalidate(targetGameId);

        // Invalidate 6,000 other distinct games (exceeding the 4,096 version cap).
        for (int i = 0; i < 6000; i++)
        {
            cache.Invalidate(Guid.NewGuid());
        }

        var versionsField = typeof(GameSnapshotCache).GetField("_versions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(versionsField);
        var versionsDict = Assert.IsAssignableFrom<System.Collections.IDictionary>(versionsField!.GetValue(cache));
        Assert.True(versionsDict.Count <= 4096, $"Expected bounded _versions (<= 4096), actual={versionsDict.Count}");

        // Even after pruning thousands of older entries, the pre-invalidation version must still be rejected.
        var stale = new CachedGameSnapshot(
            new GameDetailDto { Id = targetGameId, TurnCount = 0 },
            PrivateJoinCode: null,
            Array.Empty<GameActionDto>(),
            HasAllActions: true);
        Assert.False(cache.TrySet(targetGameId, vBefore, stale));
        Assert.False(cache.TryGet(targetGameId, out _));
    }

    [Fact]
    public async Task GetGame_SinceActionIndex_ReturnsOnlyNewerActionsAndFullWhenOmitted()
    {
        string hostId = $"opt-host-{Guid.NewGuid():N}";
        await EnsureUserAsync(hostId);

        Guid gameId;
        using (var scope = _factory.Services.CreateScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var game = new Game { Name = "IncrementalActionsGame", MaxPlayers = 6, Status = GameStatus.InProgress, TurnCount = 42 };
            ctx.Games.Add(game);
            var host = new Player { GameId = game.Id, UserId = hostId, IsHost = true };
            ctx.Players.Add(host);
            ctx.NationStates.Add(new NationState { GameId = game.Id, Nation = Nation.Russia, ControllerId = host.Id, Treasury = 10 });

            // Seed 75 actions (> RecentActionsTailSize = 50) to exercise both cached tail slice and DB fallback.
            for (long i = 1; i <= 75; i++)
            {
                ctx.GameActions.Add(new GameAction
                {
                    GameId = game.Id,
                    OrderIndex = i,
                    Timestamp = DateTime.UtcNow.AddSeconds(i),
                    ActionType = "EndTurn",
                    PlayerName = hostId
                });
            }
            await ctx.SaveChangesAsync();
            gameId = game.Id;
        }

        using var client = CreateClientAs(hostId);

        // 1. Omitted sinceActionIndex -> full 75 actions + populated TurnCount & ControllerName.
        var full = await client.GetFromJsonAsync<GameDetailDto>($"/api/games/{gameId}");
        Assert.NotNull(full);
        Assert.Equal(75, full!.Actions.Count);
        Assert.Equal(42, full.TurnCount);
        Assert.Equal(hostId, full.NationStates.Single(ns => ns.Nation == Nation.Russia).ControllerName);

        // 2. Within recent 50-action cached tail (since=72) -> only 73, 74, 75.
        var recentDelta = await client.GetFromJsonAsync<GameDetailDto>($"/api/games/{gameId}?sinceActionIndex=72");
        Assert.NotNull(recentDelta);
        Assert.Equal(new long[] { 73, 74, 75 }, recentDelta!.Actions.Select(a => a.OrderIndex).ToArray());

        // 3. Up-to-date caller (since=75) -> empty Actions list.
        var emptyDelta = await client.GetFromJsonAsync<GameDetailDto>($"/api/games/{gameId}?sinceActionIndex=75");
        Assert.NotNull(emptyDelta);
        Assert.Empty(emptyDelta!.Actions);

        // 4. Older than cached 50-action tail (since=10) -> DB indexed fallback returns 65 actions (11..75).
        var olderDelta = await client.GetFromJsonAsync<GameDetailDto>($"/api/games/{gameId}?sinceActionIndex=10");
        Assert.NotNull(olderDelta);
        Assert.Equal(65, olderDelta!.Actions.Count);
        Assert.Equal(11, olderDelta.Actions.First().OrderIndex);
        Assert.Equal(75, olderDelta.Actions.Last().OrderIndex);
    }

    [Fact]
    public async Task GetGame_CacheInvalidatesImmediatelyOnWrites()
    {
        string hostId = $"cache-host-{Guid.NewGuid():N}";
        string joinerId = $"cache-join-{Guid.NewGuid():N}";
        await EnsureUserAsync(hostId);
        await EnsureUserAsync(joinerId);

        using var hostClient = CreateClientAs(hostId);
        using var joinerClient = CreateClientAs(joinerId);

        var createResp = await hostClient.PostAsJsonAsync("/api/games", new CreateGameRequest
        {
            Name = "CacheInvalidationGame",
            MaxPlayers = 4,
            IsPrivate = true
        });
        createResp.EnsureSuccessStatusCode();
        var created = await createResp.Content.ReadFromJsonAsync<GameDto>();
        Assert.NotNull(created);

        // Populate snapshot cache with 1 player and verify host vs non-host JoinCode isolation.
        var beforeJoinHost = await hostClient.GetFromJsonAsync<GameDetailDto>($"/api/games/{created!.Id}");
        Assert.NotNull(beforeJoinHost);
        Assert.Single(beforeJoinHost!.Players);
        Assert.False(string.IsNullOrEmpty(beforeJoinHost.JoinCode));

        var beforeJoinOther = await joinerClient.GetFromJsonAsync<GameDetailDto>($"/api/games/{created.Id}");
        Assert.NotNull(beforeJoinOther);
        Assert.Null(beforeJoinOther!.JoinCode);

        // Join must invalidate cache so immediate GET sees 2 players.
        var joinResp = await joinerClient.PostAsJsonAsync($"/api/games/{created.Id}/join", new JoinGameRequest { JoinCode = beforeJoinHost.JoinCode });
        joinResp.EnsureSuccessStatusCode();

        var afterJoin = await hostClient.GetFromJsonAsync<GameDetailDto>($"/api/games/{created.Id}");
        Assert.Equal(2, afterJoin!.Players.Count);

        // AddBot must invalidate cache so immediate GET sees 3 players.
        var botResp = await hostClient.PostAsync($"/api/games/{created.Id}/add-bot?botType=Default", null);
        botResp.EnsureSuccessStatusCode();

        var afterBot = await hostClient.GetFromJsonAsync<GameDetailDto>($"/api/games/{created.Id}");
        Assert.Equal(3, afterBot!.Players.Count);

        // StartGame must invalidate cache so immediate GET sees InProgress + 6 NationStates.
        var startResp = await hostClient.PostAsync($"/api/games/{created.Id}/start", null);
        startResp.EnsureSuccessStatusCode();

        var afterStart = await hostClient.GetFromJsonAsync<GameDetailDto>($"/api/games/{created.Id}");
        Assert.Equal(GameStatus.InProgress, afterStart!.Status);
        Assert.Equal(6, afterStart.NationStates.Count);
        Assert.NotEmpty(afterStart.Actions);
    }

    [Fact]
    public async Task GetGame_ConcurrentReadsDuringWrites_NeverCacheStaleState()
    {
        string hostId = $"race-host-{Guid.NewGuid():N}";
        await EnsureUserAsync(hostId);
        using var hostClient = CreateClientAs(hostId);

        // Run multiple lobby -> add-bot -> start write bursts under heavy concurrent GET polling.
        // Without generation fencing in GameSnapshotCache, an in-flight GET that misses cache before
        // a write invalidates it will subsequently call Set() with the pre-write snapshot and poison
        // the cache so post-write GETs stay stuck on the stale player count / Lobby status.
        for (int round = 0; round < 10; round++)
        {
            var createResp = await hostClient.PostAsJsonAsync("/api/games", new CreateGameRequest
            {
                Name = $"CacheRace-{round}",
                MaxPlayers = 6
            });
            createResp.EnsureSuccessStatusCode();
            var created = (await createResp.Content.ReadFromJsonAsync<GameDto>())!;

            using var cts = new CancellationTokenSource();
            var pollers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                using var c = CreateClientAs(hostId);
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await c.GetAsync($"/api/games/{created.Id}", cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            })).ToArray();

            for (int b = 0; b < 5; b++)
            {
                var botResp = await hostClient.PostAsync($"/api/games/{created.Id}/add-bot?botType=Default", null);
                botResp.EnsureSuccessStatusCode();
            }

            cts.Cancel();
            await Task.WhenAll(pollers);

            // Once writes have stopped, GET must immediately reflect all 6 players (never a poisoned 1..5 snapshot).
            var finalDto = await hostClient.GetFromJsonAsync<GameDetailDto>($"/api/games/{created.Id}");
            Assert.NotNull(finalDto);
            Assert.Equal(6, finalDto!.Players.Count);
        }
    }
}
