using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Moq;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Imperial2030.Server.Data;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.Tests
{
    public class BotBattleResponsePhaseTests
    {
        private sealed class RetreatBotStrategy : BotStrategyBase
        {
            public override string Name => "StubRetreat";
            public override double ScoreRondelSlot(int slot, Game game, NationState ns, Player controller, int factories, int units) => 0;
            public override bool RetreatFromBattle(Game game, PendingBattle battle) => true;
        }

        private static ApplicationDbContext CreateDbContext(string dbName)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: dbName)
                .Options;
            return new ApplicationDbContext(options);
        }

        private static BotService CreateBotService()
        {
            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);

            return new BotService(
                new Mock<IServiceScopeFactory>().Object,
                mockHub.Object,
                [new RetreatBotStrategy()],
                new Mock<ILogger<BotService>>().Object)
            {
                SkipDelays = true
            };
        }

        private static Game BuildPendingBattleGame(
            Guid gameId,
            bool aggressorIsBot,
            ManeuverPhase phase,
            List<Unit> units)
        {
            var aggressorPlayerId = Guid.NewGuid();
            var defenderPlayerId = Guid.NewGuid();

            return new Game
            {
                Id = gameId,
                CurrentTurnNation = Nation.Russia,
                CurrentManeuverPhase = phase,
                Status = GameStatus.InProgress,
                PendingBattleTerritoryId = "NorthPacific",
                PendingBattleAggressorNation = Nation.Russia,
                PendingBattleDefenders = new List<Nation> { Nation.USA },
                Players = new List<Player>
                {
                    new Player { Id = aggressorPlayerId, IsBot = aggressorIsBot, BotName = aggressorIsBot ? "Bot Russia" : null, BotType = aggressorIsBot ? "StubRetreat" : null },
                    new Player { Id = defenderPlayerId, IsBot = true, BotName = "Bot USA", BotType = "StubRetreat" }
                },
                NationStates = new List<NationState>
                {
                    new NationState { Nation = Nation.Russia, ControllerId = aggressorPlayerId, RondelPosition = RondelData.ManeuverSlot1, HasMovedThisTurn = true },
                    new NationState { Nation = Nation.USA, ControllerId = defenderPlayerId }
                },
                TerritoryStates = new List<TerritoryState>
                {
                    new TerritoryState { TerritoryId = "NorthAtlantic" },
                    new TerritoryState { TerritoryId = "NorthPacific" }
                },
                Units = units
            };
        }

        [Fact]
        public async Task BotBattleResponse_ClosingBattleOnHumanLastFleet_AutoEndsFleetsPhaseToArmies()
        {
            string dbName = Guid.NewGuid().ToString();
            var gameId = Guid.NewGuid();
            await using var ctx = CreateDbContext(dbName);

            var movingFleet = new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = true };
            var game = BuildPendingBattleGame(
                gameId,
                aggressorIsBot: false,
                ManeuverPhase.Fleets,
                new List<Unit>
                {
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Fleet, TerritoryId = "NorthAtlantic", HasMoved = true },
                    movingFleet,
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Moscow", HasMoved = false },
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = false }
                });
            game.PendingBattleAggressorUnitId = movingFleet.Id;
            ctx.Games.Add(game);
            await ctx.SaveChangesAsync();

            var botService = CreateBotService();
            await botService.HandleBotBattleResponse(ctx, game);

            Assert.Empty(game.PendingBattleDefenders);
            Assert.Equal(ManeuverPhase.Armies, game.CurrentManeuverPhase);
            Assert.Equal(Nation.Russia, game.TerritoryStates.First(ts => ts.TerritoryId == "NorthAtlantic").Controller);
            Assert.Contains(game.Actions, a => a.ActionType == "AutoEndPhase" && a.Nation == Nation.Russia);
        }

        [Fact]
        public async Task BotBattleResponse_ClosingBattleOnHumanLastFleetWithNoArmies_AutoEndsManeuverToNone()
        {
            string dbName = Guid.NewGuid().ToString();
            var gameId = Guid.NewGuid();
            await using var ctx = CreateDbContext(dbName);

            var movingFleet = new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = true };
            var game = BuildPendingBattleGame(
                gameId,
                aggressorIsBot: false,
                ManeuverPhase.Fleets,
                new List<Unit>
                {
                    movingFleet,
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = false }
                });
            game.PendingBattleAggressorUnitId = movingFleet.Id;
            ctx.Games.Add(game);
            await ctx.SaveChangesAsync();

            var botService = CreateBotService();
            await botService.HandleBotBattleResponse(ctx, game);

            Assert.Empty(game.PendingBattleDefenders);
            Assert.Equal(ManeuverPhase.None, game.CurrentManeuverPhase);
        }

        [Fact]
        public async Task BotBattleResponse_ClosingBattleWhileHumanHasUnmovedFleet_StaysInFleetsPhase()
        {
            string dbName = Guid.NewGuid().ToString();
            var gameId = Guid.NewGuid();
            await using var ctx = CreateDbContext(dbName);

            var movingFleet = new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = true };
            var game = BuildPendingBattleGame(
                gameId,
                aggressorIsBot: false,
                ManeuverPhase.Fleets,
                new List<Unit>
                {
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Fleet, TerritoryId = "NorthAtlantic", HasMoved = false },
                    movingFleet,
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = false }
                });
            game.PendingBattleAggressorUnitId = movingFleet.Id;
            ctx.Games.Add(game);
            await ctx.SaveChangesAsync();

            var botService = CreateBotService();
            await botService.HandleBotBattleResponse(ctx, game);

            Assert.Empty(game.PendingBattleDefenders);
            Assert.Equal(ManeuverPhase.Fleets, game.CurrentManeuverPhase);
            Assert.Null(game.TerritoryStates.First(ts => ts.TerritoryId == "NorthAtlantic").Controller);
        }

        [Fact]
        public async Task BotBattleResponse_ClosingBattleForBotAggressor_LeavesPhaseForBotToResume()
        {
            string dbName = Guid.NewGuid().ToString();
            var gameId = Guid.NewGuid();
            await using var ctx = CreateDbContext(dbName);

            var movingFleet = new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = true };
            var game = BuildPendingBattleGame(
                gameId,
                aggressorIsBot: true,
                ManeuverPhase.Fleets,
                new List<Unit>
                {
                    movingFleet,
                    new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Fleet, TerritoryId = "NorthPacific", HasMoved = false }
                });
            game.PendingBattleAggressorUnitId = movingFleet.Id;
            ctx.Games.Add(game);
            await ctx.SaveChangesAsync();

            var botService = CreateBotService();
            await botService.HandleBotBattleResponse(ctx, game);

            Assert.Empty(game.PendingBattleDefenders);
            Assert.Equal(ManeuverPhase.Fleets, game.CurrentManeuverPhase);
        }
    }
}
