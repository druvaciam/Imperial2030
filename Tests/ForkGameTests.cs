using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Imperial2030.Server.Controllers;
using Imperial2030.Server.Data;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Imperial2030.Tests
{
    public class ForkGameTests : IDisposable
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"imperial2030_fork_{Guid.NewGuid():N}.db");

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (File.Exists(_dbPath)) File.Delete(_dbPath);
                if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal");
                if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm");
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }

        private SqliteApplicationDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
                .UseSqlite($"Data Source={_dbPath}")
                .Options;
            return new SqliteApplicationDbContext(options);
        }

        private static Mock<IHubContext<GameHub>> CreateMockHub()
        {
            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var mockProxy = new Mock<IClientProxy>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.All).Returns(mockProxy.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(mockProxy.Object);
            return mockHub;
        }

        private (GamesController Controller, BotService BotService, GameSnapshotCache Cache) CreateController(
            ApplicationDbContext context,
            string? userId,
            string? userName = null,
            GameSnapshotCache? cache = null,
            bool isGuest = false)
        {
            var mockHub = CreateMockHub();
            var presence = new PresenceTracker();
            var store = new Mock<IUserStore<ApplicationUser>>();
            var mockUserManager = new Mock<UserManager<ApplicationUser>>(store.Object, null!, null!, null!, null!, null!, null!, null!, null!);
            var mockNotification = new Mock<INotificationService>();
            var snapshotCache = cache ?? new GameSnapshotCache(new MemoryCache(new MemoryCacheOptions()));

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(
                mockScopeFactory.Object,
                mockHub.Object,
                new IBotStrategy[] { new DefaultBotStrategy(), new GreedyBotStrategy(), new FriendlyBotStrategy() },
                NullLogger<BotService>.Instance,
                snapshotCache: snapshotCache);
            botService.SkipDelays = true;

            mockScopeFactory.Setup(s => s.CreateScope()).Returns(() =>
            {
                var scope = new Mock<IServiceScope>();
                var sp = new Mock<IServiceProvider>();
                var scopeCtx = CreateContext();
                sp.Setup(p => p.GetService(typeof(ApplicationDbContext))).Returns(scopeCtx);
                sp.Setup(p => p.GetService(typeof(INotificationService))).Returns(mockNotification.Object);
                sp.Setup(p => p.GetService(typeof(IHubContext<GameHub>))).Returns(mockHub.Object);
                sp.Setup(p => p.GetService(typeof(PresenceTracker))).Returns(presence);
                sp.Setup(p => p.GetService(typeof(BotService))).Returns(botService);
                scope.Setup(s => s.ServiceProvider).Returns(sp.Object);
                scope.Setup(s => s.Dispose()).Callback(() => scopeCtx.Dispose());
                return scope.Object;
            });

            var catalog = new BotTypeCatalog(modelDirectory: Path.Combine(Path.GetTempPath(), $"empty_models_{Guid.NewGuid():N}"));
            var controller = new GamesController(
                context,
                mockUserManager.Object,
                mockHub.Object,
                presence,
                botService,
                mockNotification.Object,
                NullLogger<GamesController>.Instance,
                catalog,
                snapshotCache: snapshotCache);

            var httpContext = new DefaultHttpContext();
            if (userId != null)
            {
                var claims = new List<Claim>
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Name, userName ?? userId)
                };
                if (isGuest)
                {
                    claims.Add(new Claim(ClaimTypes.Role, "Guest"));
                }
                httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
            }
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

            return (controller, botService, snapshotCache);
        }

        /// <summary>
        /// Seeds real users in SQLite and plays a 3-bot game to completion so the source game has a real
        /// StartGame snapshot and genuine engine-logged action history.
        /// </summary>
        private async Task<(Guid SourceGameId, int TotalActions)> SeedFinishedGameAsync(bool isPrivate = false)
        {
            using var setupCtx = CreateContext();
            await setupCtx.Database.MigrateAsync();

            setupCtx.Users.AddRange(
                new ApplicationUser { Id = "user-host", UserName = "HostPlayer", NormalizedUserName = "HOSTPLAYER" },
                new ApplicationUser { Id = "user-friend", UserName = "FriendPlayer", NormalizedUserName = "FRIENDPLAYER" },
                new ApplicationUser { Id = "user-outsider", UserName = "OutsiderPlayer", NormalizedUserName = "OUTSIDERPLAYER" }
            );
            await setupCtx.SaveChangesAsync();

            var (controller, botService, _) = CreateController(setupCtx, "user-host", "HostPlayer");
            var created = ((await controller.CreateGame(new CreateGameRequest
            {
                Name = "Original Match",
                MaxPlayers = 3,
                IsPrivate = isPrivate
            })).Result as CreatedAtActionResult)?.Value as GameDto;
            Assert.NotNull(created);
            var gameId = created!.Id;

            await controller.AddBot(gameId, "Default");
            await controller.AddBot(gameId, "Greedy");

            // Flip creator to a bot so the game auto-plays cleanly to Finished via BotService.
            var hostPlayer = await setupCtx.Players.FirstAsync(p => p.GameId == gameId && p.UserId == "user-host");
            await GameSetupHelper.InitializeGameAsync(setupCtx, gameId, startedBy: "HostPlayer");
            hostPlayer.IsBot = true;
            hostPlayer.BotName = "HostPlayer (Default)";
            hostPlayer.BotType = "Default";
            await setupCtx.SaveChangesAsync();

            // Play to completion synchronously in the test.
            int guard = 0;
            while (guard++ < 300)
            {
                await botService.TryPlayBotTurnAsync(gameId, singleTurnOnly: true);
                using var checkCtx = CreateContext();
                var g = await checkCtx.Games.AsNoTracking().FirstAsync(x => x.Id == gameId);
                if (g.Status == GameStatus.Finished) break;
            }

            using var verifyCtx = CreateContext();
            var finished = await verifyCtx.Games
                .Include(g => g.Players)
                .Include(g => g.Actions)
                .AsSplitQuery()
                .FirstAsync(g => g.Id == gameId);
            Assert.Equal(GameStatus.Finished, finished.Status);
            Assert.True(finished.Actions.Count >= 10, $"Expected at least 10 logged actions, got {finished.Actions.Count}");

            // Restore the creator's Player row to a real human participant so finished-game access
            // checks (e.g. private source game forking) match a real human-hosted finished game.
            var finishedHost = finished.Players.First(p => p.UserId == "user-host");
            finishedHost.IsBot = false;
            finishedHost.BotName = null;
            finishedHost.BotType = null;
            await verifyCtx.SaveChangesAsync();

            return (gameId, finished.Actions.Count);
        }

        [Fact]
        public async Task ForkGame_MidReplay_MatchesReplaySeekBoardAndCreatesNoThrowawayUsers()
        {
            var (sourceGameId, totalActions) = await SeedFinishedGameAsync();
            int forkIndex = totalActions / 2;

            // Measure the exact reference board state produced by ReplaySessionManager.SeekAsync at forkIndex.
            using var replayCtx = CreateContext();
            var (replayController, _, _) = CreateController(replayCtx, "user-host", "HostPlayer");
            using var replayManager = new ReplaySessionManager(NullLogger<ReplaySessionManager>.Instance) { PacingMs = 0 };
            var startReplayResult = await replayController.StartReplay(sourceGameId, replayManager) as OkObjectResult;
            Assert.NotNull(startReplayResult);
            var sessionId = (Guid)startReplayResult!.Value!;
            await replayManager.SeekAsync(sessionId, forkIndex);
            var seekState = (replayController.GetReplayState(sessionId, replayManager).Result as OkObjectResult)?.Value as ReplayStateDto;
            Assert.NotNull(seekState?.Game);
            var expectedBoard = seekState!.Game!;
            await replayManager.StopAsync(sessionId);

            int userCountBeforeFork;
            using (var countCtx = CreateContext())
            {
                userCountBeforeFork = await countCtx.Users.CountAsync();
            }

            // Fork at forkIndex (paused via AllowSeatTakeover=true so BotService with SkipDelays=true
            // does not advance turns before we assert exact board parity at forkIndex), taking seat 1
            // and overriding seat 2 to Friendly.
            using var forkCtx = CreateContext();
            var (forkController, _, _) = CreateController(forkCtx, "user-friend", "FriendPlayer");
            var forkActionResult = await forkController.ForkGame(sourceGameId, new ForkGameRequest
            {
                ActionIndex = forkIndex,
                Name = "Midgame Fork",
                HumanSeatIndex = 1,
                SeatBotTypes = new Dictionary<int, string> { [2] = "Friendly" },
                IsPrivate = false,
                AllowSeatTakeover = true
            });

            var okResult = Assert.IsType<OkObjectResult>(forkActionResult.Result);
            var forkedDto = Assert.IsType<GameDto>(okResult.Value);
            Assert.Equal("Midgame Fork", forkedDto.Name);
            Assert.Equal(GameStatus.InProgress, forkedDto.Status);
            Assert.True(forkedDto.IsPaused);
            Assert.True(forkedDto.AllowSeatTakeover);
            Assert.Equal(2, forkedDto.OpenSeatCount);
            Assert.True(forkedDto.IsCurrentUserInGame);
            Assert.True(forkedDto.IsCurrentUserHost);

            using var verifyCtx = CreateContext();
            // No throwaway ApplicationUser rows created.
            Assert.Equal(userCountBeforeFork, await verifyCtx.Users.CountAsync());

            var forkedGame = await verifyCtx.LoadGameDetailAsync(forkedDto.Id);
            Assert.NotNull(forkedGame);
            Assert.True(forkedGame!.IsForked);
            var forkedBoard = GameDetailDtoBuilder.Build(forkedGame!, "user-friend", verifyCtx, presence: null);

            // Board parity with ReplaySessionManager.SeekAsync at the exact same ActionIndex.
            Assert.Equal(expectedBoard.CurrentTurnNation, forkedBoard.CurrentTurnNation);
            Assert.Equal(expectedBoard.TurnCount, forkedBoard.TurnCount);
            Assert.Equal(expectedBoard.IsInvestorTurn, forkedBoard.IsInvestorTurn);
            Assert.Equal(expectedBoard.ManeuverState?.Phase, forkedBoard.ManeuverState?.Phase);

            foreach (var expectedNs in expectedBoard.NationStates)
            {
                var actualNs = forkedBoard.NationStates.Single(n => n.Nation == expectedNs.Nation);
                Assert.Equal(expectedNs.Treasury, actualNs.Treasury);
                Assert.Equal(expectedNs.Power, actualNs.Power);
                Assert.Equal(expectedNs.RondelPosition, actualNs.RondelPosition);
            }

            Assert.Equal(
                expectedBoard.Players.Select(p => p.Cash).ToArray(),
                forkedBoard.Players.Select(p => p.Cash).ToArray());
            Assert.Equal(expectedBoard.Units.Count, forkedBoard.Units.Count);

            // Seat assignments: seat 1 = FriendPlayer (human host), seat 0 & 2 = bots with null UserId.
            var persistedPlayers = forkedGame!.Players.GetOrderedPlayers().ToList();
            Assert.False(persistedPlayers[1].IsBot);
            Assert.True(persistedPlayers[1].IsHost);
            Assert.Equal("user-friend", persistedPlayers[1].UserId);
            Assert.Null(persistedPlayers[1].BotType);

            Assert.True(persistedPlayers[0].IsBot);
            Assert.Null(persistedPlayers[0].UserId);
            Assert.True(persistedPlayers[2].IsBot);
            Assert.Null(persistedPlayers[2].UserId);
            Assert.Equal("Friendly", persistedPlayers[2].BotType);

            // Prefix actions were backdated so old moves do not replay animations on open.
            var prefixTimestamps = await verifyCtx.GameActions
                .Where(a => a.GameId == forkedDto.Id)
                .Select(a => a.Timestamp)
                .ToListAsync();
            Assert.NotEmpty(prefixTimestamps);
            Assert.All(prefixTimestamps, ts => Assert.True(ts < DateTime.UtcNow.AddMinutes(-30)));

            // Source game remains completely untouched and Finished.
            var sourceAfter = await verifyCtx.Games.AsNoTracking().FirstAsync(g => g.Id == sourceGameId);
            Assert.Equal(GameStatus.Finished, sourceAfter.Status);
            Assert.Equal("Original Match", sourceAfter.Name);
        }

        [Fact]
        public async Task ForkGame_OpenSeatsPrivate_StartsPausedAllowsClaimSeatAndHostResume()
        {
            var (sourceGameId, totalActions) = await SeedFinishedGameAsync();
            int forkIndex = Math.Max(1, totalActions / 3);
            var sharedCache = new GameSnapshotCache(new MemoryCache(new MemoryCacheOptions()));

            using var hostCtx = CreateContext();
            var (hostController, _, _) = CreateController(hostCtx, "user-host", "HostPlayer", sharedCache);

            var forkResult = await hostController.ForkGame(sourceGameId, new ForkGameRequest
            {
                ActionIndex = forkIndex,
                HumanSeatIndex = 0,
                IsPrivate = true,
                AllowSeatTakeover = true
            });
            var forked = Assert.IsType<GameDto>(Assert.IsType<OkObjectResult>(forkResult.Result).Value);

            Assert.True(forked.IsPaused);
            Assert.True(forked.AllowSeatTakeover);
            Assert.Equal(2, forked.OpenSeatCount);
            Assert.True(forked.IsPrivate);
            Assert.False(string.IsNullOrWhiteSpace(forked.JoinCode));

            // Identify bot seats (seat 1 & seat 2) and their original cash/bonds.
            List<Player> seatsBefore;
            using (var inspectCtx = CreateContext())
            {
                seatsBefore = (await inspectCtx.Players
                    .Include(p => p.Bonds)
                    .Where(p => p.GameId == forked.Id)
                    .ToListAsync())
                    .GetOrderedPlayers()
                    .ToList();
            }
            var seat1 = seatsBefore[1];
            var seat2 = seatsBefore[2];
            int seat1Cash = seat1.Cash;
            int seat1BondCount = seat1.Bonds.Count;

            // Friend tries ClaimSeat with wrong join code -> BadRequest.
            using (var badCodeCtx = CreateContext())
            {
                var (friendCtrl, _, _) = CreateController(badCodeCtx, "user-friend", "FriendPlayer", sharedCache);
                var badCodeResp = await friendCtrl.ClaimSeat(forked.Id, new ClaimSeatRequest { PlayerId = seat1.Id, JoinCode = "WRONG1" });
                Assert.IsType<BadRequestObjectResult>(badCodeResp);
            }

            // Friend claims seat 1 with valid join code -> succeeds and inherits cash & bonds.
            using (var claimCtx = CreateContext())
            {
                var (friendCtrl, _, _) = CreateController(claimCtx, "user-friend", "FriendPlayer", sharedCache);
                var okClaim = await friendCtrl.ClaimSeat(forked.Id, new ClaimSeatRequest { PlayerId = seat1.Id, JoinCode = forked.JoinCode });
                Assert.IsType<OkResult>(okClaim);

                // Duplicate claim by same user -> BadRequest.
                var dupClaim = await friendCtrl.ClaimSeat(forked.Id, new ClaimSeatRequest { PlayerId = seat2.Id, JoinCode = forked.JoinCode });
                Assert.IsType<BadRequestObjectResult>(dupClaim);
            }

            // Verify seat 1 ownership, cash/bonds preserved, OpenSeatCount decremented to 1.
            using (var afterClaimCtx = CreateContext())
            {
                var updatedSeat1 = await afterClaimCtx.Players.Include(p => p.Bonds).FirstAsync(p => p.Id == seat1.Id);
                Assert.False(updatedSeat1.IsBot);
                Assert.False(updatedSeat1.IsHost);
                Assert.Equal("user-friend", updatedSeat1.UserId);
                Assert.Equal(seat1Cash, updatedSeat1.Cash);
                Assert.Equal(seat1BondCount, updatedSeat1.Bonds.Count);

                var (hostCtrl2, _, _) = CreateController(afterClaimCtx, "user-host", "HostPlayer", sharedCache);
                var paged = (await hostCtrl2.GetPagedGames(page: 1, pageSize: 24, search: forked.Name)).Value;
                Assert.NotNull(paged);
                Assert.Single(paged!.Items);
                Assert.Equal(1, paged.Items[0].OpenSeatCount);
                Assert.True(paged.Items[0].AllowSeatTakeover);
            }

            // Non-host (friend) cannot toggle pause or open seats -> Forbid.
            using (var friendGuardCtx = CreateContext())
            {
                var (friendCtrl, _, _) = CreateController(friendGuardCtx, "user-friend", "FriendPlayer", sharedCache);
                Assert.IsType<ForbidResult>(await friendCtrl.TogglePause(forked.Id));
                Assert.IsType<ForbidResult>(await friendCtrl.ToggleOpenSeats(forked.Id));
            }

            // Host CAN unpause the multi-human open game, then close seats.
            using (var resumeCtx = CreateContext())
            {
                var (hostCtrl, _, _) = CreateController(resumeCtx, "user-host", "HostPlayer", sharedCache);
                var resumeResp = Assert.IsType<OkObjectResult>(await hostCtrl.TogglePause(forked.Id));
                Assert.NotNull(resumeResp.Value);

                var closeResp = Assert.IsType<OkObjectResult>(await hostCtrl.ToggleOpenSeats(forked.Id));
                Assert.NotNull(closeResp.Value);
            }

            // After host closes seats, outsider cannot claim seat 2 -> BadRequest.
            using (var outsiderCtx = CreateContext())
            {
                var (outsiderCtrl, _, _) = CreateController(outsiderCtx, "user-outsider", "OutsiderPlayer", sharedCache);
                var closedResp = await outsiderCtrl.ClaimSeat(forked.Id, new ClaimSeatRequest { PlayerId = seat2.Id, JoinCode = forked.JoinCode });
                Assert.IsType<BadRequestObjectResult>(closedResp);

                var persisted = await outsiderCtx.Games.AsNoTracking().FirstAsync(g => g.Id == forked.Id);
                Assert.False(persisted.IsPaused);
                Assert.False(persisted.AllowSeatTakeover);
            }
        }

        [Fact]
        public async Task ForkGame_AllBotsOpen_PromotesFirstClaimerToHost_AndAllBotsCanPlayForward()
        {
            var (sourceGameId, totalActions) = await SeedFinishedGameAsync();
            int forkIndex = Math.Max(1, totalActions / 3);

            // 1) All-bots open fork: first human to claim a seat becomes host.
            using (var forkCtx = CreateContext())
            {
                var (ctrl, _, _) = CreateController(forkCtx, "user-host", "HostPlayer");
                var resp = await ctrl.ForkGame(sourceGameId, new ForkGameRequest
                {
                    ActionIndex = forkIndex,
                    HumanSeatIndex = null,
                    AllowSeatTakeover = true
                });
                var dto = Assert.IsType<GameDto>(Assert.IsType<OkObjectResult>(resp.Result).Value);
                Assert.True(dto.IsAllBots);
                Assert.True(dto.IsPaused);
                Assert.Equal(3, dto.OpenSeatCount);

                var firstSeat = (await forkCtx.Players.Where(p => p.GameId == dto.Id).ToListAsync()).GetOrderedPlayers().First();

                using var friendCtx = CreateContext();
                var (friendCtrl, _, _) = CreateController(friendCtx, "user-friend", "FriendPlayer");
                Assert.IsType<OkResult>(await friendCtrl.ClaimSeat(dto.Id, new ClaimSeatRequest { PlayerId = firstSeat.Id }));

                var claimed = await friendCtx.Players.AsNoTracking().FirstAsync(p => p.Id == firstSeat.Id);
                Assert.False(claimed.IsBot);
                Assert.True(claimed.IsHost);
                Assert.Equal("user-friend", claimed.UserId);
            }

            // 2) All-bots fork: unpausing / running BotService cleanly advances turns forward from the fork point.
            using (var playCtx = CreateContext())
            {
                var (ctrl, botService, _) = CreateController(playCtx, "user-host", "HostPlayer");
                var resp = await ctrl.ForkGame(sourceGameId, new ForkGameRequest
                {
                    ActionIndex = forkIndex,
                    HumanSeatIndex = null,
                    AllowSeatTakeover = true
                });
                var dto = Assert.IsType<GameDto>(Assert.IsType<OkObjectResult>(resp.Result).Value);
                int actionsBefore = await playCtx.GameActions.CountAsync(a => a.GameId == dto.Id);

                // Unpause directly on the DB and run one synchronous bot turn so SkipDelays doesn't race.
                var forkedRow = await playCtx.Games.FirstAsync(g => g.Id == dto.Id);
                forkedRow.IsPaused = false;
                await playCtx.SaveChangesAsync();

                await botService.TryPlayBotTurnAsync(dto.Id, singleTurnOnly: true);

                using var checkCtx = CreateContext();
                int actionsAfter = await checkCtx.GameActions.CountAsync(a => a.GameId == dto.Id);
                Assert.True(actionsAfter > actionsBefore, $"Expected bot turn to advance forked game (before={actionsBefore}, after={actionsAfter}).");
            }
        }

        [Fact]
        public async Task ForkGame_ValidatesFinishedPointBoundsBotTypeAndPrivateAccess()
        {
            var (sourceGameId, totalActions) = await SeedFinishedGameAsync(isPrivate: true);

            // Non-participant outsider cannot fork a private source game -> Forbid.
            using (var outsiderCtx = CreateContext())
            {
                var (outsiderCtrl, _, _) = CreateController(outsiderCtx, "user-outsider", "OutsiderPlayer");
                var forbid = await outsiderCtrl.ForkGame(sourceGameId, new ForkGameRequest { ActionIndex = 1 });
                Assert.IsType<ForbidResult>(forbid.Result);
            }

            using var hostCtx = CreateContext();
            var (hostCtrl, _, _) = CreateController(hostCtx, "user-host", "HostPlayer");

            // Cannot fork on the final finished action -> BadRequest.
            var atEnd = await hostCtrl.ForkGame(sourceGameId, new ForkGameRequest { ActionIndex = totalActions - 1 });
            Assert.IsType<BadRequestObjectResult>(atEnd.Result);

            // Out-of-range ActionIndex -> BadRequest.
            var badAction = await hostCtrl.ForkGame(sourceGameId, new ForkGameRequest { ActionIndex = totalActions + 5 });
            Assert.IsType<BadRequestObjectResult>(badAction.Result);

            // Out-of-range HumanSeatIndex -> BadRequest.
            var badSeat = await hostCtrl.ForkGame(sourceGameId, new ForkGameRequest { ActionIndex = 1, HumanSeatIndex = 9 });
            Assert.IsType<BadRequestObjectResult>(badSeat.Result);

            // Invalid bot type -> BadRequest.
            var badBot = await hostCtrl.ForkGame(sourceGameId, new ForkGameRequest
            {
                ActionIndex = 1,
                SeatBotTypes = new Dictionary<int, string> { [0] = "NonExistentBot" }
            });
            Assert.IsType<BadRequestObjectResult>(badBot.Result);
        }
    }
}
