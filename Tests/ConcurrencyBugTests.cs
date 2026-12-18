using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Imperial2030.Server.Controllers;
using Imperial2030.Server.Data;
using Imperial2030.Server.Engine;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Imperial2030.Tests;

public class ConcurrencyBugTests : IClassFixture<CustomWebApplicationFactory<Program>>
{
    private readonly CustomWebApplicationFactory<Program> _factory;

    public ConcurrencyBugTests(CustomWebApplicationFactory<Program> factory) => _factory = factory;

    private static HttpClient CreateClientAs(CustomWebApplicationFactory<Program> factory, string userId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", userId);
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
    public async Task JoinGame_ConcurrentJoins_NeverExceedMaxPlayers()
    {
        // Reproduces a load-test race: concurrent POST /api/games/{id}/join requests bypassing
        // `game.Players.Count >= game.MaxPlayers` and seating > 6 players in a 6-player lobby.
        string hostId = $"host-{Guid.NewGuid():N}";
        await EnsureUserAsync(hostId);

        var joiners = Enumerable.Range(1, 14)
            .Select(i => $"joiner-{i}-{Guid.NewGuid():N}")
            .ToList();
        foreach (var j in joiners)
        {
            await EnsureUserAsync(j);
        }

        for (int round = 0; round < 5; round++)
        {
            using var hostClient = CreateClientAs(_factory, hostId);
            var createResp = await hostClient.PostAsJsonAsync("/api/games", new CreateGameRequest
            {
                Name = $"RaceLobby-{round}",
                MaxPlayers = 6,
                IsPrivate = false
            });
            createResp.EnsureSuccessStatusCode();
            var created = await createResp.Content.ReadFromJsonAsync<GameDto>();
            Assert.NotNull(created);

            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = joiners.Select(async j =>
            {
                using var c = CreateClientAs(_factory, j);
                await barrier.Task;
                return await c.PostAsJsonAsync($"/api/games/{created!.Id}/join", new JoinGameRequest());
            }).ToArray();

            barrier.SetResult();
            var responses = await Task.WhenAll(tasks);

            int okCount = responses.Count(r => r.IsSuccessStatusCode);
            Assert.Equal(5, okCount); // 1 host + 5 joiners = exactly 6

            using var scope = _factory.Services.CreateScope();
            var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            int persistedPlayers = await ctx.Players.CountAsync(p => p.GameId == created!.Id);
            Assert.Equal(6, persistedPlayers);
        }
    }

    [Fact]
    public async Task JoinGame_And_AddBot_Concurrent_NeverExceedMaxPlayers()
    {
        string hostId = $"host-mix-{Guid.NewGuid():N}";
        await EnsureUserAsync(hostId);

        var joiners = Enumerable.Range(1, 8)
            .Select(i => $"mixjoiner-{i}-{Guid.NewGuid():N}")
            .ToList();
        foreach (var j in joiners)
        {
            await EnsureUserAsync(j);
        }

        for (int round = 0; round < 5; round++)
        {
            using var hostClient = CreateClientAs(_factory, hostId);
            var createResp = await hostClient.PostAsJsonAsync("/api/games", new CreateGameRequest
            {
                Name = $"RaceMix-{round}",
                MaxPlayers = 6,
                IsPrivate = false
            });
            createResp.EnsureSuccessStatusCode();
            var created = await createResp.Content.ReadFromJsonAsync<GameDto>();
            Assert.NotNull(created);

            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var joinTasks = joiners.Select(async j =>
            {
                using var c = CreateClientAs(_factory, j);
                await barrier.Task;
                return await c.PostAsJsonAsync($"/api/games/{created!.Id}/join", new JoinGameRequest());
            });
            var botTasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                using var c = CreateClientAs(_factory, hostId);
                await barrier.Task;
                return await c.PostAsync($"/api/games/{created!.Id}/add-bot?botType=Default", null);
            });

            var allTasks = joinTasks.Concat(botTasks).ToArray();
            barrier.SetResult();
            var responses = await Task.WhenAll(allTasks);

            int okCount = responses.Count(r => r.IsSuccessStatusCode);
            Assert.Equal(5, okCount);

            using var scope = _factory.Services.CreateScope();
            var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            int persistedPlayers = await ctx.Players.CountAsync(p => p.GameId == created!.Id);
            Assert.Equal(6, persistedPlayers);
        }
    }

    [Fact]
    public void GameLifecycle_Start_RejectsMoreThanSixPlayers()
    {
        var game = new Game { Name = "OversizedGame", MaxPlayers = 6, Status = GameStatus.Lobby };
        for (int i = 0; i < 7; i++)
        {
            game.Players.Add(new Player { Id = Guid.NewGuid(), GameId = game.Id, UserId = $"u-{i}", IsHost = i == 0 });
        }

        var outcome = GameLifecycle.Start(null, game, forcedDistribution: null, "Host");

        Assert.False(outcome.Ok);
        Assert.Contains("6", outcome.Error);
    }

    [Fact]
    public async Task StartGame_WhenSetupFails_DoesNotLeaveGameStuckInProgress()
    {
        string hostId = $"host-start-{Guid.NewGuid():N}";
        await EnsureUserAsync(hostId);

        Guid gameId;
        using (var scope = _factory.Services.CreateScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var game = new Game { Name = "Broken7Player", MaxPlayers = 6, Status = GameStatus.Lobby };
            ctx.Games.Add(game);
            for (int i = 0; i < 7; i++)
            {
                string uid = i == 0 ? hostId : $"extra-{i}-{Guid.NewGuid():N}";
                if (i > 0)
                {
                    ctx.Users.Add(new ApplicationUser { Id = uid, UserName = uid, NormalizedUserName = uid.ToUpperInvariant() });
                }
                ctx.Players.Add(new Player { GameId = game.Id, UserId = uid, IsHost = i == 0 });
            }
            await ctx.SaveChangesAsync();
            gameId = game.Id;
        }

        using var hostClient = CreateClientAs(_factory, hostId);
        var resp = await hostClient.PostAsync($"/api/games/{gameId}/start", null);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var reloaded = await ctx.Games.AsNoTracking().FirstAsync(g => g.Id == gameId);
            Assert.Equal(GameStatus.Lobby, reloaded.Status);
        }
    }

    [Fact]
    public async Task BattleResponse_ConcurrentDefendersOnSqlite_NeverThrowsConcurrencyException()
    {
        // Reproduces the production PostgreSQL DbUpdateConcurrencyException in ManeuverController.BattleResponse
        // when two defending players respond simultaneously on separate DB connections.
        string dbPath = Path.Combine(Path.GetTempPath(), $"imperial2030_battle_race_{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbPath};Cache=Shared";
        try
        {
            var dbOptions = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
                .UseSqlite(connStr)
                .Options;

            Guid gameId;
            string user1 = "def-user-1";
            string user2 = "def-user-2";
            string aggUser = "agg-user";

            await using (var seedCtx = new SqliteApplicationDbContext(dbOptions))
            {
                await seedCtx.Database.EnsureCreatedAsync();

                seedCtx.Users.AddRange(
                    new ApplicationUser { Id = aggUser, UserName = "Aggressor", NormalizedUserName = "AGGRESSOR" },
                    new ApplicationUser { Id = user1, UserName = "Defender1", NormalizedUserName = "DEFENDER1" },
                    new ApplicationUser { Id = user2, UserName = "Defender2", NormalizedUserName = "DEFENDER2" });

                var game = new Game
                {
                    Name = "BattleRace",
                    Status = GameStatus.InProgress,
                    CurrentTurnNation = Nation.Russia,
                    CurrentManeuverPhase = ManeuverPhase.Armies,
                    PendingBattleTerritoryId = "Ukraine",
                    PendingBattleAggressorNation = Nation.Russia,
                    PendingBattleDefenders = new List<Nation> { Nation.China, Nation.India }
                };
                seedCtx.Games.Add(game);

                var pAgg = new Player { GameId = game.Id, UserId = aggUser, IsHost = true };
                var p1 = new Player { GameId = game.Id, UserId = user1 };
                var p2 = new Player { GameId = game.Id, UserId = user2 };
                seedCtx.Players.AddRange(pAgg, p1, p2);

                foreach (var n in Enum.GetValues<Nation>())
                {
                    Guid? cid = n switch
                    {
                        Nation.Russia => pAgg.Id,
                        Nation.China => p1.Id,
                        Nation.India => p2.Id,
                        _ => pAgg.Id
                    };
                    seedCtx.NationStates.Add(new NationState { GameId = game.Id, Nation = n, ControllerId = cid, RondelPosition = 3, HasMovedThisTurn = true });
                }

                var aggUnit = new Unit { GameId = game.Id, Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Ukraine", HasMoved = true, IsHostile = true };
                var def1Unit = new Unit { GameId = game.Id, Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Ukraine" };
                var def2Unit = new Unit { GameId = game.Id, Nation = Nation.India, UnitType = UnitType.Army, TerritoryId = "Ukraine" };
                seedCtx.Units.AddRange(aggUnit, def1Unit, def2Unit);
                game.PendingBattleAggressorUnitId = aggUnit.Id;

                await seedCtx.SaveChangesAsync();
                gameId = game.Id;
            }

            var hubClients = new Mock<IHubClients>();
            var clientProxy = new Mock<IClientProxy>();
            hubClients.Setup(c => c.Group(It.IsAny<string>())).Returns(clientProxy.Object);
            var hub = new Mock<IHubContext<GameHub>>();
            hub.SetupGet(h => h.Clients).Returns(hubClients.Object);

            var scopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(scopeFactory.Object, hub.Object, Array.Empty<IBotStrategy>(), NullLogger<BotService>.Instance);

            async Task<IActionResult> InvokeDefenderAsync(string uid, Nation nation, Task gate)
            {
                await using var ctx = new SqliteApplicationDbContext(dbOptions);
                var controller = new ManeuverController(ctx, hub.Object, botService, NullLogger<ManeuverController>.Instance);
                controller.ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, uid),
                            new Claim(ClaimTypes.Name, uid)
                        }, "Test"))
                    }
                };
                await gate;
                return await controller.BattleResponse(gameId, new BattleResponseRequest { IsFight = true, Nation = nation });
            }

            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var t1 = InvokeDefenderAsync(user1, Nation.China, startGate.Task);
            var t2 = InvokeDefenderAsync(user2, Nation.India, startGate.Task);
            startGate.SetResult();

            var results = await Task.WhenAll(t1, t2);

            Assert.Equal(1, results.Count(r => r is OkResult));
            Assert.Equal(1, results.Count(r => r is BadRequestObjectResult or ConflictObjectResult));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task GameLockManager_SerializesSameGameAndEvictsOnRelease()
    {
        var manager = new GameLockManager();
        var gameId = Guid.NewGuid();
        int inside = 0;
        int maxConcurrent = 0;

        var tasks = Enumerable.Range(0, 12).Select(async _ =>
        {
            using (await manager.AcquireAsync(gameId))
            {
                int current = Interlocked.Increment(ref inside);
                Interlocked.Exchange(ref maxConcurrent, Math.Max(maxConcurrent, current));
                await Task.Delay(5);
                Interlocked.Decrement(ref inside);
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(1, maxConcurrent);
        Assert.Equal(0, manager.ActiveLockCount);
    }
}
