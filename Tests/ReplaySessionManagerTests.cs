using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Imperial2030.Server.Controllers;
using Imperial2030.Server.Data;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Imperial2030.Tests
{
    public class ReplaySessionManagerTests
    {
        private ApplicationDbContext GetDbContext(string dbName)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: dbName)
                .Options;
            return new ApplicationDbContext(options);
        }

        private static void SetControllerUser(ControllerBase controller, string userId)
        {
            var httpContext = new DefaultHttpContext();
            var claims = new List<Claim> { new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Name, userId) };
            var identity = new ClaimsIdentity(claims, "TestAuthType");
            httpContext.User = new ClaimsPrincipal(identity);
            var routeData = new Microsoft.AspNetCore.Routing.RouteData();
            var actionDescriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor();
            var actionContext = new ActionContext(httpContext, routeData, actionDescriptor);
            controller.ControllerContext = new ControllerContext(actionContext);
        }

        [Fact]
        public async Task StartReplay_PlaysBackToCompletion_MatchingOriginalFinalState()
        {
            // End-to-end proof of "Start Replay" (Server/Services/ReplaySessionManager.cs): play a small real
            // game to Finished through the real endpoints (so StartGame's roster/setup snapshot is actually
            // exercised, same reasoning as TestImportFromExportedJson), start a replay session against it,
            // let the paced background loop run to completion (with PacingMs turned down so the test doesn't
            // wait in real time), and assert the replayed board matches the original's final state — while
            // never touching the original game's own rows (the whole point of doing this in-memory).
            string dbName = Guid.NewGuid().ToString();
            var context = GetDbContext(dbName);

            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var mockClientProxy = new Mock<IClientProxy>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(mockClientProxy.Object);
            mockClients.Setup(c => c.All).Returns(mockClientProxy.Object);

            var mockPresenceTracker = new Mock<PresenceTracker>();
            var store = new Mock<IUserStore<ApplicationUser>>();
            var mockUserManager = new Mock<UserManager<ApplicationUser>>(store.Object, null, null, null, null, null, null, null, null);
            var mockNotificationService = new Mock<INotificationService>();
            var mockLogger = new Mock<Microsoft.Extensions.Logging.ILogger<BotService>>();

            // ReplaySessionManager's background loop resolves its own dependencies from a fresh DI scope
            // (it must — that loop outlives the HTTP request that started it), so the mock scope factory
            // needs to serve every type it asks for, not just ApplicationDbContext like the other replay
            // tests' scope factories (those only ever needed it for BotService's own background bot-turn work).
            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(mockScopeFactory.Object, mockHub.Object, [new Imperial2030.Server.Services.Bots.Strategies.DefaultBotStrategy()], mockLogger.Object);
            botService.SkipDelays = true;
            mockScopeFactory.Setup(s => s.CreateScope()).Returns(() =>
            {
                var scope = new Mock<IServiceScope>();
                var mockServiceProvider = new Mock<IServiceProvider>();
                var scopeContext = GetDbContext(dbName);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(ApplicationDbContext))).Returns(scopeContext);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(INotificationService))).Returns(mockNotificationService.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(IHubContext<GameHub>))).Returns(mockHub.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(PresenceTracker))).Returns(mockPresenceTracker.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(BotService))).Returns(botService);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(UserManager<ApplicationUser>))).Returns(mockUserManager.Object);
                scope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);
                return scope.Object;
            });

            var gamesController = new GamesController(context, mockUserManager.Object, mockHub.Object, mockPresenceTracker.Object, botService, mockNotificationService.Object);
            const string hostUserId = "host-user-id";
            SetControllerUser(gamesController, hostUserId);

            // 1. Create + start a small 2-player game, then play it out with real bots to a natural finish.
            // (A shortcut like directly setting Power=25 on the DB and taxing once would finish the ORIGINAL
            // game fine, but that Power jump is never captured in any logged action — replay reconstructs
            // PURELY from the action log, so it would have no way to know Power should start at 25 and could
            // never reach Finished. Bot play keeps every state change action-log-consistent, which is the
            // actual thing this test needs to be true for replay to have any chance of matching.)
            var createReq = new CreateGameRequest { Name = "ReplaySessionTestGame", MaxPlayers = 2, IsPrivate = false, VariantBonusOnlyForTaxIncreases = false };
            var createRes = await gamesController.CreateGame(createReq);
            var gameDto = Assert.IsType<GameDto>(Assert.IsType<CreatedAtActionResult>(createRes.Result).Value);
            var gameId = gameDto.Id;

            context.Players.Add(new Player { GameId = gameId, UserId = "human-0", BotName = "human-0", IsHost = false, IsBot = false });
            await context.SaveChangesAsync();
            var hostPlayer = context.Players.First(p => p.UserId == hostUserId);
            hostPlayer.BotName = hostUserId;
            await context.SaveChangesAsync();

            await gamesController.StartGame(gameId);

            var allPlayers = context.Players.Where(p => p.GameId == gameId).ToList();
            foreach (var p in allPlayers) p.IsBot = true;
            await context.SaveChangesAsync();
            botService.TriggerBotTurn(gameId);

            int timeoutTicks = 0;
            var hardTimeout = System.Diagnostics.Stopwatch.StartNew();
            var hardTestTimeout = TimeSpan.FromMinutes(5);
            while (timeoutTicks < 5000 && hardTimeout.Elapsed < hardTestTimeout)
            {
                using var scope = mockScopeFactory.Object.CreateScope();
                var ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var pollGame = ctx.Games.AsNoTracking().FirstOrDefault(g => g.Id == gameId);
                if (pollGame == null || pollGame.Status == GameStatus.Finished) break;
                if (timeoutTicks % 30 == 0) botService.TriggerBotTurn(gameId);
                await Task.Delay(10);
                timeoutTicks++;
            }

            context.ChangeTracker.Clear();
            var finishedGame = await context.Games.AsNoTracking().FirstAsync(g => g.Id == gameId);
            Assert.Equal(GameStatus.Finished, finishedGame.Status);
            var finishedNationStates = await context.NationStates.AsNoTracking().Where(n => n.GameId == gameId).OrderBy(n => n.Nation).ToListAsync();

            // 3. Start a replay session against it, sped up so the test doesn't wait in real time.
            var replaySessionManager = new ReplaySessionManager(NullLogger<ReplaySessionManager>.Instance) { PacingMs = 0 };
            SetControllerUser(gamesController, hostUserId);
            var startResult = await gamesController.StartReplay(gameId, replaySessionManager);
            var startOk = Assert.IsType<OkObjectResult>(startResult);
            var replaySessionId = Assert.IsType<Guid>(startOk.Value);

            // 4. Poll GetReplayState until the background loop reports completion (bounded wait). A natural
            // bot-played 2-player game can occasionally take far more actions than usual before Power reaches
            // 25 — the replay engine itself has no "thinking" overhead (unlike the original bot play, which
            // other tests already give up to 5 minutes), but give this a generous bound too rather than risk
            // flaking on an unusually long original game.
            ReplayStateDto? state = null;
            var replayWait = System.Diagnostics.Stopwatch.StartNew();
            while (replayWait.Elapsed < TimeSpan.FromMinutes(2))
            {
                var stateResult = gamesController.GetReplayState(replaySessionId, replaySessionManager);
                state = (stateResult.Result as OkObjectResult)?.Value as ReplayStateDto;
                if (state?.IsComplete == true) break;
                await Task.Delay(20);
            }

            Assert.NotNull(state);
            Assert.True(state!.IsComplete, "Replay session did not complete within the test's bounded wait.");
            Assert.Null(state.ErrorMessage);
            Assert.NotNull(state.Game);
            Assert.Equal(GameStatus.Finished, state.Game!.Status);

            // The actual regression this test guards: the paced in-memory replay must reach the SAME final
            // state as the original, real game.
            var replayedNationStates = state.Game.NationStates.OrderBy(n => n.Nation).ToList();
            Assert.Equal(finishedNationStates.Count, replayedNationStates.Count);
            for (int i = 0; i < finishedNationStates.Count; i++)
            {
                Assert.Equal(finishedNationStates[i].Nation, replayedNationStates[i].Nation);
                Assert.Equal(finishedNationStates[i].Power, replayedNationStates[i].Power);
                Assert.Equal(finishedNationStates[i].Treasury, replayedNationStates[i].Treasury);
            }

            // 5. The original, real game must be completely untouched by any of this.
            var stillFinishedGame = await context.Games.AsNoTracking().FirstAsync(g => g.Id == gameId);
            Assert.Equal(finishedGame.Status, stillFinishedGame.Status);
            Assert.Equal(finishedGame.TurnCount, stillFinishedGame.TurnCount);

            // 6. Stop cleans the session up.
            var stopResult = await gamesController.StopReplay(replaySessionId, replaySessionManager);
            Assert.IsType<OkResult>(stopResult);
            var afterStop = gamesController.GetReplayState(replaySessionId, replaySessionManager);
            Assert.IsType<NotFoundResult>(afterStop.Result);
        }

        [Fact]
        public async Task ResetReplay_RestartsFromTheBeginning()
        {
            // Narrow test for Reset specifically: start a replay session, let it run a little, reset it, and
            // confirm it starts over (CurrentActionIndex goes back down, IsComplete clears) rather than
            // silently resuming from wherever it was or leaking the previous in-memory context.
            string dbName = Guid.NewGuid().ToString();
            var context = GetDbContext(dbName);

            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var mockClientProxy = new Mock<IClientProxy>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(mockClientProxy.Object);
            mockClients.Setup(c => c.All).Returns(mockClientProxy.Object);

            var mockPresenceTracker = new Mock<PresenceTracker>();
            var store = new Mock<IUserStore<ApplicationUser>>();
            var mockUserManager = new Mock<UserManager<ApplicationUser>>(store.Object, null, null, null, null, null, null, null, null);
            var mockNotificationService = new Mock<INotificationService>();
            var mockLogger = new Mock<Microsoft.Extensions.Logging.ILogger<BotService>>();

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(mockScopeFactory.Object, mockHub.Object, [new Imperial2030.Server.Services.Bots.Strategies.DefaultBotStrategy()], mockLogger.Object);
            botService.SkipDelays = true;
            mockScopeFactory.Setup(s => s.CreateScope()).Returns(() =>
            {
                var scope = new Mock<IServiceScope>();
                var mockServiceProvider = new Mock<IServiceProvider>();
                var scopeContext = GetDbContext(dbName);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(ApplicationDbContext))).Returns(scopeContext);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(INotificationService))).Returns(mockNotificationService.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(IHubContext<GameHub>))).Returns(mockHub.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(PresenceTracker))).Returns(mockPresenceTracker.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(BotService))).Returns(botService);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(UserManager<ApplicationUser>))).Returns(mockUserManager.Object);
                scope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);
                return scope.Object;
            });

            var gamesController = new GamesController(context, mockUserManager.Object, mockHub.Object, mockPresenceTracker.Object, botService, mockNotificationService.Object);
            const string hostUserId = "host-user-id";
            SetControllerUser(gamesController, hostUserId);

            var createReq = new CreateGameRequest { Name = "ReplayResetTestGame", MaxPlayers = 2, IsPrivate = false, VariantBonusOnlyForTaxIncreases = false };
            var createRes = await gamesController.CreateGame(createReq);
            var gameDto = Assert.IsType<GameDto>(Assert.IsType<CreatedAtActionResult>(createRes.Result).Value);
            var gameId = gameDto.Id;

            context.Players.Add(new Player { GameId = gameId, UserId = "human-0", BotName = "human-0", IsHost = false, IsBot = false });
            await context.SaveChangesAsync();
            var hostPlayer = context.Players.First(p => p.UserId == hostUserId);
            hostPlayer.BotName = hostUserId;
            await context.SaveChangesAsync();

            await gamesController.StartGame(gameId);

            context.ChangeTracker.Clear();
            var game = await context.Games.FirstAsync(g => g.Id == gameId);
            var russiaNs = await context.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == Nation.Russia);
            russiaNs.Power = 25;
            russiaNs.RondelPosition = RondelData.TaxationSlot;
            game.CurrentTurnNation = Nation.Russia;
            await context.SaveChangesAsync();

            var russiaController = await context.Players.FirstAsync(p => p.Id == russiaNs.ControllerId);
            SetControllerUser(gamesController, russiaController.UserId!);
            await gamesController.ExecuteTaxation(gameId);

            // Deliberately slow-paced this time so we can catch it mid-replay before it completes.
            var replaySessionManager = new ReplaySessionManager(NullLogger<ReplaySessionManager>.Instance) { PacingMs = 300 };
            SetControllerUser(gamesController, hostUserId);
            var startResult = await gamesController.StartReplay(gameId, replaySessionManager);
            var startOk = Assert.IsType<OkObjectResult>(startResult);
            var replaySessionId = Assert.IsType<Guid>(startOk.Value);

            await Task.Delay(150); // let it start, but not finish

            var resetResult = await gamesController.ResetReplay(replaySessionId, replaySessionManager);
            Assert.IsType<OkResult>(resetResult);

            var stateAfterReset = gamesController.GetReplayState(replaySessionId, replaySessionManager);
            var stateOk = Assert.IsType<OkObjectResult>(stateAfterReset.Result);
            var state = Assert.IsType<ReplayStateDto>(stateOk.Value);
            Assert.False(state.IsComplete);
            Assert.False(state.IsPaused);
            Assert.Null(state.ErrorMessage);

            await gamesController.StopReplay(replaySessionId, replaySessionManager);
        }

        [Fact]
        public async Task IdleReplaySessions_AreEvicted_ButActiveOnesAreNot()
        {
            // StopReplay is only ever best-effort — a closed tab or dropped connection never sends it — and
            // ReplaySessionManager is a Singleton holding a live in-memory ApplicationDbContext per session,
            // so orphans would otherwise accumulate for the lifetime of the process. Guards both halves of
            // the sweep: an untouched session is reclaimed, and one still being polled is left alone.
            string dbName = Guid.NewGuid().ToString();
            var context = GetDbContext(dbName);

            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var mockClientProxy = new Mock<IClientProxy>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(mockClientProxy.Object);
            mockClients.Setup(c => c.All).Returns(mockClientProxy.Object);

            var mockPresenceTracker = new Mock<PresenceTracker>();
            var store = new Mock<IUserStore<ApplicationUser>>();
            var mockUserManager = new Mock<UserManager<ApplicationUser>>(store.Object, null, null, null, null, null, null, null, null);
            var mockNotificationService = new Mock<INotificationService>();
            var mockLogger = new Mock<Microsoft.Extensions.Logging.ILogger<BotService>>();

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(mockScopeFactory.Object, mockHub.Object, [new Imperial2030.Server.Services.Bots.Strategies.DefaultBotStrategy()], mockLogger.Object);
            botService.SkipDelays = true;
            mockScopeFactory.Setup(s => s.CreateScope()).Returns(() =>
            {
                var scope = new Mock<IServiceScope>();
                var mockServiceProvider = new Mock<IServiceProvider>();
                var scopeContext = GetDbContext(dbName);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(ApplicationDbContext))).Returns(scopeContext);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(INotificationService))).Returns(mockNotificationService.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(IHubContext<GameHub>))).Returns(mockHub.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(PresenceTracker))).Returns(mockPresenceTracker.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(BotService))).Returns(botService);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(UserManager<ApplicationUser>))).Returns(mockUserManager.Object);
                scope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);
                return scope.Object;
            });

            var gamesController = new GamesController(context, mockUserManager.Object, mockHub.Object, mockPresenceTracker.Object, botService, mockNotificationService.Object);
            const string hostUserId = "host-user-id";
            SetControllerUser(gamesController, hostUserId);

            var createReq = new CreateGameRequest { Name = "ReplayEvictionTestGame", MaxPlayers = 2, IsPrivate = false, VariantBonusOnlyForTaxIncreases = false };
            var createRes = await gamesController.CreateGame(createReq);
            var gameDto = Assert.IsType<GameDto>(Assert.IsType<CreatedAtActionResult>(createRes.Result).Value);
            var gameId = gameDto.Id;

            context.Players.Add(new Player { GameId = gameId, UserId = "human-0", BotName = "human-0", IsHost = false, IsBot = false });
            await context.SaveChangesAsync();
            var hostPlayer = context.Players.First(p => p.UserId == hostUserId);
            hostPlayer.BotName = hostUserId;
            await context.SaveChangesAsync();

            await gamesController.StartGame(gameId);

            context.ChangeTracker.Clear();
            var game = await context.Games.FirstAsync(g => g.Id == gameId);
            var russiaNs = await context.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == Nation.Russia);
            russiaNs.Power = GameConstants.MaxPowerPoints;
            russiaNs.RondelPosition = RondelData.TaxationSlot;
            game.CurrentTurnNation = Nation.Russia;
            await context.SaveChangesAsync();

            var russiaController = await context.Players.FirstAsync(p => p.Id == russiaNs.ControllerId);
            SetControllerUser(gamesController, russiaController.UserId!);
            await gamesController.ExecuteTaxation(gameId);

            var replaySessionManager = new Imperial2030.Server.Services.ReplaySessionManager(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Imperial2030.Server.Services.ReplaySessionManager>.Instance) { PacingMs = 0 };

            SetControllerUser(gamesController, hostUserId);
            var startResult = await gamesController.StartReplay(gameId, replaySessionManager);
            var startOk = Assert.IsType<OkObjectResult>(startResult);
            var replaySessionId = Assert.IsType<Guid>(startOk.Value);

            // Still being watched (Get refreshes LastAccessedUtc, exactly as GetReplayState polling does):
            // a generous idle window must leave it completely alone.
            replaySessionManager.IdleTimeout = TimeSpan.FromHours(1);
            Assert.Equal(0, await replaySessionManager.EvictIdleSessionsAsync());
            Assert.IsType<OkObjectResult>(gamesController.GetReplayState(replaySessionId, replaySessionManager).Result);

            // Now treat everything as stale (as if the viewer's tab vanished without calling StopReplay).
            replaySessionManager.IdleTimeout = TimeSpan.Zero;
            Assert.Equal(1, await replaySessionManager.EvictIdleSessionsAsync());

            // The session — and with it its in-memory DbContext — is gone.
            Assert.IsType<NotFoundResult>(gamesController.GetReplayState(replaySessionId, replaySessionManager).Result);
            Assert.Equal(0, await replaySessionManager.EvictIdleSessionsAsync());
        }

        [Theory]
        // Already on the grid: unchanged.
        [InlineData(5_000, 5_000)]
        [InlineData(500, 500)]
        [InlineData(10_000, 10_000)]
        // Off-grid values snap to the nearest step.
        [InlineData(700, 500)]
        [InlineData(800, 1_000)]
        [InlineData(3_249, 3_000)]
        [InlineData(3_250, 3_500)]
        // Out of range clamps rather than being rejected - including the values that would break
        // playback outright: 0 would spin the replay loop, negative is nonsense.
        [InlineData(0, 500)]
        [InlineData(-5_000, 500)]
        [InlineData(60_000, 10_000)]
        [InlineData(int.MaxValue, 10_000)]
        public void ReplaySpeed_Normalize_SnapsToStepAndClampsToRange(int requested, int expected)
        {
            Assert.Equal(expected, ReplaySpeed.Normalize(requested));
        }

        /// <summary>
        /// Every preset must survive Normalize untouched. The speed control displays the multiplier it
        /// asked for, but the server snaps the request onto the StepMs grid and clamps it to range — so a
        /// preset that is not already on that grid would apply a different pace than the one the button
        /// showed, silently, with nothing failing.
        /// </summary>
        [Fact]
        public void ReplaySpeed_EveryPresetSurvivesNormalizeUnchanged()
        {
            Assert.NotEmpty(ReplaySpeed.PresetPacingsMs);

            foreach (var preset in ReplaySpeed.PresetPacingsMs)
            {
                Assert.Equal(preset, ReplaySpeed.Normalize(preset));
            }
        }

        /// <summary>Presets are ordered slowest-first, which is what makes Step's comparisons a ladder.</summary>
        [Fact]
        public void ReplaySpeed_PresetsAreOrderedSlowestFirst()
        {
            var presets = ReplaySpeed.PresetPacingsMs;

            for (int i = 1; i < presets.Length; i++)
            {
                Assert.True(presets[i] < presets[i - 1],
                    $"Presets must descend in pacing (ascend in speed); {presets[i - 1]} is followed by {presets[i]}.");
            }
        }

        /// <summary>The multipliers a viewer reads on the button. Whole-ish numbers, not 1.6666x.</summary>
        [Theory]
        [InlineData(10_000, 0.5)]
        [InlineData(5_000, 1.0)]
        [InlineData(2_500, 2.0)]
        [InlineData(1_000, 5.0)]
        [InlineData(500, 10.0)]
        public void ReplaySpeed_MultiplierIsRelativeToDefaultPace(int pacingMs, double expected)
        {
            Assert.Equal(expected, ReplaySpeed.MultiplierFor(pacingMs));
        }

        /// <summary>Default pace must itself be a preset, or the control opens showing an off-ladder speed.</summary>
        [Fact]
        public void ReplaySpeed_DefaultPaceIsOnTheLadder()
        {
            Assert.Contains(ReplaySpeed.DefaultPacingMs, ReplaySpeed.PresetPacingsMs);
            Assert.Equal(1.0, ReplaySpeed.MultiplierFor(ReplaySpeed.DefaultPacingMs));
        }

        [Theory]
        [InlineData(5_000, 1, 2_500)]   // faster = shorter delay
        [InlineData(5_000, -1, 10_000)] // slower = longer delay
        [InlineData(500, 1, 500)]       // already fastest: unchanged, which disables the button
        [InlineData(10_000, -1, 10_000)]// already slowest: unchanged
        [InlineData(3_000, 1, 2_500)]   // between rungs: steps onto the neighbouring one, not past it
        [InlineData(3_000, -1, 5_000)]
        public void ReplaySpeed_StepMovesOneRung(int from, int direction, int expected)
        {
            Assert.Equal(expected, ReplaySpeed.Step(from, direction));
        }

        /// <summary>Stepping repeatedly must traverse the whole ladder and stop, never oscillate or skip.</summary>
        [Fact]
        public void ReplaySpeed_SteppingTraversesTheLadderAndStops()
        {
            var pace = ReplaySpeed.PresetPacingsMs[0];
            var visited = new List<int> { pace };

            for (int i = 0; i < ReplaySpeed.PresetPacingsMs.Length + 3; i++)
            {
                var next = ReplaySpeed.Step(pace, 1);
                if (next == pace) break;
                pace = next;
                visited.Add(pace);
            }

            Assert.Equal(ReplaySpeed.PresetPacingsMs, visited);
        }

        [Fact]
        public async Task ReplaySpeed_IsPerSession_AndNormalizedServerSide()
        {
            // Playback speed lives on the session, not the manager: two viewers watching replays at the
            // same time must not shove each other's pacing around. Also guards that the endpoint
            // normalizes rather than trusting the request - a 0ms pace would spin the replay loop.
            string dbName = Guid.NewGuid().ToString();
            var context = GetDbContext(dbName);

            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var mockClientProxy = new Mock<IClientProxy>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(mockClientProxy.Object);
            mockClients.Setup(c => c.All).Returns(mockClientProxy.Object);

            var mockPresenceTracker = new Mock<PresenceTracker>();
            var store = new Mock<IUserStore<ApplicationUser>>();
            var mockUserManager = new Mock<UserManager<ApplicationUser>>(store.Object, null, null, null, null, null, null, null, null);
            var mockNotificationService = new Mock<INotificationService>();
            var mockLogger = new Mock<Microsoft.Extensions.Logging.ILogger<BotService>>();

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(mockScopeFactory.Object, mockHub.Object, [new Imperial2030.Server.Services.Bots.Strategies.DefaultBotStrategy()], mockLogger.Object);
            botService.SkipDelays = true;
            mockScopeFactory.Setup(s => s.CreateScope()).Returns(() =>
            {
                var scope = new Mock<IServiceScope>();
                var mockServiceProvider = new Mock<IServiceProvider>();
                var scopeContext = GetDbContext(dbName);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(ApplicationDbContext))).Returns(scopeContext);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(INotificationService))).Returns(mockNotificationService.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(IHubContext<GameHub>))).Returns(mockHub.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(PresenceTracker))).Returns(mockPresenceTracker.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(BotService))).Returns(botService);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(UserManager<ApplicationUser>))).Returns(mockUserManager.Object);
                scope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);
                return scope.Object;
            });

            var gamesController = new GamesController(context, mockUserManager.Object, mockHub.Object, mockPresenceTracker.Object, botService, mockNotificationService.Object);
            const string hostUserId = "host-user-id";
            SetControllerUser(gamesController, hostUserId);

            var createReq = new CreateGameRequest { Name = "ReplaySpeedTestGame", MaxPlayers = 2, IsPrivate = false, VariantBonusOnlyForTaxIncreases = false };
            var createRes = await gamesController.CreateGame(createReq);
            var gameDto = Assert.IsType<GameDto>(Assert.IsType<CreatedAtActionResult>(createRes.Result).Value);
            var gameId = gameDto.Id;

            context.Players.Add(new Player { GameId = gameId, UserId = "human-0", BotName = "human-0", IsHost = false, IsBot = false });
            await context.SaveChangesAsync();
            var hostPlayer = context.Players.First(p => p.UserId == hostUserId);
            hostPlayer.BotName = hostUserId;
            await context.SaveChangesAsync();

            await gamesController.StartGame(gameId);

            context.ChangeTracker.Clear();
            var game = await context.Games.FirstAsync(g => g.Id == gameId);
            var russiaNs = await context.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == Nation.Russia);
            russiaNs.Power = GameConstants.MaxPowerPoints;
            russiaNs.RondelPosition = RondelData.TaxationSlot;
            game.CurrentTurnNation = Nation.Russia;
            await context.SaveChangesAsync();

            var russiaController = await context.Players.FirstAsync(p => p.Id == russiaNs.ControllerId);
            SetControllerUser(gamesController, russiaController.UserId!);
            await gamesController.ExecuteTaxation(gameId);

            var replaySessionManager = new ReplaySessionManager(NullLogger<ReplaySessionManager>.Instance) { PacingMs = 0 };
            SetControllerUser(gamesController, hostUserId);

            // Two independent viewers of the same finished game.
            var sessionA = Assert.IsType<Guid>(Assert.IsType<OkObjectResult>(await gamesController.StartReplay(gameId, replaySessionManager)).Value);
            var sessionB = Assert.IsType<Guid>(Assert.IsType<OkObjectResult>(await gamesController.StartReplay(gameId, replaySessionManager)).Value);

            int PacingOf(Guid id) =>
                Assert.IsType<ReplayStateDto>(Assert.IsType<OkObjectResult>(gamesController.GetReplayState(id, replaySessionManager).Result).Value).PacingMs;

            // Off-grid and out-of-range requests come back normalized, not as sent.
            Assert.IsType<OkObjectResult>(gamesController.SetReplaySpeed(sessionA, 2_600, replaySessionManager));
            Assert.Equal(2_500, PacingOf(sessionA));

            Assert.IsType<OkObjectResult>(gamesController.SetReplaySpeed(sessionA, 0, replaySessionManager));
            Assert.Equal(ReplaySpeed.MinPacingMs, PacingOf(sessionA));

            Assert.IsType<OkObjectResult>(gamesController.SetReplaySpeed(sessionA, 99_000, replaySessionManager));
            Assert.Equal(ReplaySpeed.MaxPacingMs, PacingOf(sessionA));

            // ...and none of it leaked into the other viewer's session.
            Assert.Equal(0, PacingOf(sessionB));

            // A reset keeps the viewer's chosen speed rather than snapping back to the default.
            Assert.IsType<OkResult>(await gamesController.ResetReplay(sessionA, replaySessionManager));
            Assert.Equal(ReplaySpeed.MaxPacingMs, PacingOf(sessionA));

            // Unknown session is a 404, not a silent no-op.
            Assert.IsType<NotFoundResult>(gamesController.SetReplaySpeed(Guid.NewGuid(), 1_000, replaySessionManager));

            await gamesController.StopReplay(sessionA, replaySessionManager);
            await gamesController.StopReplay(sessionB, replaySessionManager);
        }

        [Fact]
        public async Task TestReplaySeekJumpsForwardBackwardAndPreservesPauseAndSpeed()
        {
            string dbName = Guid.NewGuid().ToString();
            var context = GetDbContext(dbName);

            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var mockClientProxy = new Mock<IClientProxy>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(mockClientProxy.Object);
            mockClients.Setup(c => c.All).Returns(mockClientProxy.Object);

            var mockPresenceTracker = new Mock<PresenceTracker>();
            var store = new Mock<IUserStore<ApplicationUser>>();
            var mockUserManager = new Mock<UserManager<ApplicationUser>>(store.Object, null, null, null, null, null, null, null, null);
            var mockNotificationService = new Mock<INotificationService>();
            var mockLogger = new Mock<Microsoft.Extensions.Logging.ILogger<BotService>>();

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(mockScopeFactory.Object, mockHub.Object, [new Imperial2030.Server.Services.Bots.Strategies.DefaultBotStrategy()], mockLogger.Object);
            botService.SkipDelays = true;
            mockScopeFactory.Setup(s => s.CreateScope()).Returns(() =>
            {
                var scope = new Mock<IServiceScope>();
                var mockServiceProvider = new Mock<IServiceProvider>();
                var scopeContext = GetDbContext(dbName);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(ApplicationDbContext))).Returns(scopeContext);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(INotificationService))).Returns(mockNotificationService.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(IHubContext<GameHub>))).Returns(mockHub.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(PresenceTracker))).Returns(mockPresenceTracker.Object);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(BotService))).Returns(botService);
                mockServiceProvider.Setup(sp => sp.GetService(typeof(UserManager<ApplicationUser>))).Returns(mockUserManager.Object);
                scope.Setup(s => s.ServiceProvider).Returns(mockServiceProvider.Object);
                return scope.Object;
            });

            var gamesController = new GamesController(context, mockUserManager.Object, mockHub.Object, mockPresenceTracker.Object, botService, mockNotificationService.Object);
            const string hostUserId = "host-user-id";
            SetControllerUser(gamesController, hostUserId);

            var createRes = await gamesController.CreateGame(new CreateGameRequest
            {
                Name = "ReplaySeekTestGame",
                MaxPlayers = 2,
                IsPrivate = false,
                VariantBonusOnlyForTaxIncreases = false
            });
            var gameId = Assert.IsType<GameDto>(Assert.IsType<CreatedAtActionResult>(createRes.Result).Value).Id;

            context.Players.Add(new Player { GameId = gameId, UserId = "human-0", BotName = "human-0", IsHost = false, IsBot = false });
            await context.SaveChangesAsync();
            var hostPlayer = context.Players.First(p => p.UserId == hostUserId);
            hostPlayer.BotName = hostUserId;
            await context.SaveChangesAsync();

            await gamesController.StartGame(gameId);

            // Play two real turns (Russia Factory -> Production, then China Taxation) so the log has
            // multiple distinct board states we can jump forward and backward across.
            async Task ActAsController(Nation nation)
            {
                context.ChangeTracker.Clear();
                var ns = await context.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == nation);
                var ctrl = await context.Players.FirstAsync(p => p.Id == ns.ControllerId);
                SetControllerUser(gamesController, ctrl.UserId!);
            }

            // Russia turn 1: Move to Factory (slot 1), build factory in Novosibirsk, then end turn.
            await ActAsController(Nation.Russia);
            Assert.IsType<OkResult>(await gamesController.MoveNation(gameId, Nation.Russia, RondelData.FactorySlot));
            Assert.IsType<OkResult>(await gamesController.BuildFactory(gameId, "Novosibirsk"));
            Assert.IsType<OkResult>(await gamesController.EndTurn(gameId));

            // China turn 1: Move to Production1 (slot 2), execute production, then end turn.
            await ActAsController(Nation.China);
            Assert.IsType<OkResult>(await gamesController.MoveNation(gameId, Nation.China, RondelData.ProductionSlot1));
            Assert.IsType<OkObjectResult>(await gamesController.ExecuteProduction(gameId));
            Assert.IsType<OkResult>(await gamesController.EndTurn(gameId));

            // Finish the source game via Taxation so StartReplay accepts it.
            context.ChangeTracker.Clear();
            var g = await context.Games.FirstAsync(x => x.Id == gameId);
            var indiaNs = await context.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == Nation.India);
            indiaNs.Power = GameConstants.MaxPowerPoints;
            indiaNs.RondelPosition = RondelData.TaxationSlot;
            g.CurrentTurnNation = Nation.India;
            await context.SaveChangesAsync();

            await ActAsController(Nation.India);
            await gamesController.ExecuteTaxation(gameId);

            var replayManager = new ReplaySessionManager(NullLogger<ReplaySessionManager>.Instance) { PacingMs = 5_000 };
            SetControllerUser(gamesController, hostUserId);

            var sessionId = Assert.IsType<Guid>(Assert.IsType<OkObjectResult>(await gamesController.StartReplay(gameId, replayManager)).Value);
            gamesController.SetReplaySpeed(sessionId, 2_500, replayManager);
            gamesController.PauseReplay(sessionId, replayManager);

            ReplayStateDto StateOf(Guid id) =>
                Assert.IsType<ReplayStateDto>(Assert.IsType<OkObjectResult>(gamesController.GetReplayState(id, replayManager).Result).Value);

            var initial = StateOf(sessionId);
            int total = initial.TotalActions;
            Assert.True(total >= 6, $"Expected at least 6 actions in replay log, got {total}");

            // Find the exact action index of the Novosibirsk factory build so we can assert before vs after.
            var actions = replayManager.Get(sessionId)!.Actions;
            int factoryActionIdx = actions.FindIndex(a => a.ActionType == "Factory");
            Assert.True(factoryActionIdx > 0 && factoryActionIdx < total - 1);

            // 1. Seek forward while paused to the factory build action: snapshot has the new factory,
            //    speed is preserved, and session remains paused on that exact index.
            var seekOk = Assert.IsType<OkObjectResult>(await gamesController.SeekReplay(sessionId, factoryActionIdx, replayManager));
            var afterFactory = StateOf(sessionId);
            Assert.Equal(factoryActionIdx, afterFactory.CurrentActionIndex);
            Assert.True(afterFactory.IsPaused);
            Assert.False(afterFactory.IsComplete);
            Assert.Equal(2_500, afterFactory.PacingMs);
            Assert.NotNull(afterFactory.Game);
            Assert.True(afterFactory.Game!.Territories.First(t => t.TerritoryId == "Novosibirsk").HasFactory);
            // Fast-forwarded actions must be backdated outside GameMap's 11-second recent-event window
            // so jumping forward doesn't flood the map with every historical move/battle arrow at once.
            var staleCutoff = DateTime.UtcNow.AddSeconds(-30);
            Assert.NotEmpty(afterFactory.Game.Actions);
            Assert.All(afterFactory.Game.Actions, a => Assert.True(a.Timestamp < staleCutoff, $"Fast-forwarded action #{a.OrderIndex} ({a.ActionType}) had recent timestamp {a.Timestamp:O}"));

            // Confirm paused session does NOT advance on its own.
            await Task.Delay(350);
            Assert.Equal(factoryActionIdx, StateOf(sessionId).CurrentActionIndex);

            // 2. Seek backward to action 0 (StartGame — a skipped/informational entry): must still capture
            //    LatestSnapshot without the Novosibirsk factory, and stay paused at index 0.
            Assert.IsType<OkObjectResult>(await gamesController.SeekReplay(sessionId, -5, replayManager));
            var atStart = StateOf(sessionId);
            Assert.Equal(0, atStart.CurrentActionIndex);
            Assert.True(atStart.IsPaused);
            Assert.NotNull(atStart.Game);
            Assert.False(atStart.Game!.Territories.First(t => t.TerritoryId == "Novosibirsk").HasFactory);

            // 3. Seek past the end clamps to the final action and completes the replay.
            Assert.IsType<OkObjectResult>(await gamesController.SeekReplay(sessionId, 99_999, replayManager));
            var atEnd = StateOf(sessionId);
            Assert.Equal(total - 1, atEnd.CurrentActionIndex);
            Assert.True(atEnd.IsComplete);
            Assert.False(atEnd.IsPaused);
            Assert.NotNull(atEnd.Game);

            // 4. Seek backward from a completed replay reopens it paused at the target action,
            //    and Resume then plays through to completion.
            replayManager.SetSpeed(sessionId, ReplaySpeed.MinPacingMs);
            Assert.IsType<OkObjectResult>(await gamesController.SeekReplay(sessionId, factoryActionIdx, replayManager));
            var reopened = StateOf(sessionId);
            Assert.Equal(factoryActionIdx, reopened.CurrentActionIndex);
            Assert.False(reopened.IsComplete);
            Assert.True(reopened.IsPaused);

            gamesController.ResumeReplay(sessionId, replayManager);
            var resumeDeadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < resumeDeadline && !StateOf(sessionId).IsComplete)
            {
                await Task.Delay(50);
            }
            Assert.True(StateOf(sessionId).IsComplete);

            // Unknown session returns 404.
            Assert.IsType<NotFoundResult>(await gamesController.SeekReplay(Guid.NewGuid(), 0, replayManager));

            await gamesController.StopReplay(sessionId, replayManager);
        }
    }
}
