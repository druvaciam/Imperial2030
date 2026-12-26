using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Imperial2030.Server.Data;
using Imperial2030.Server.Engine;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Imperial2030.Tests;

/// <summary>
/// Imperial-2030-Rules.pdf p.7 ("Separate Funds"): "they are allowed to give personal cash to the
/// treasury at any time in order to support it financially." Covered via personal-cash shortfall
/// funding on Factory and Import, replay reconstruction, and bot/RL heuristics.
/// </summary>
public class PersonalCashShortfallTests
{
    private static (Game Game, NationState Ns, Player Gov) BuildGame(
        Nation nation,
        int rondelSlot,
        int treasury,
        int cash,
        int power = 0,
        string botType = "Default")
    {
        var gov = new Player
        {
            Id = Guid.NewGuid(),
            IsBot = true,
            BotType = botType,
            BotName = $"Bot ({botType})",
            Cash = cash
        };
        var ns = new NationState
        {
            Nation = nation,
            ControllerId = gov.Id,
            RondelPosition = rondelSlot,
            Treasury = treasury,
            Power = power
        };
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Shortfall test",
            Status = GameStatus.InProgress,
            CurrentTurnNation = nation,
            Players = new List<Player> { gov },
            NationStates = Enum.GetValues<Nation>()
                .Select(n => n == nation ? ns : new NationState { Nation = n, ControllerId = gov.Id, RondelPosition = 0, Power = 0 })
                .ToList(),
            Units = new List<Unit>(),
            TerritoryStates = TerritoryData.AllTerritories.Select(t => new TerritoryState { TerritoryId = t.Id }).ToList(),
            Bonds = new List<Bond>(),
            Actions = new List<GameAction>()
        };
        return (game, ns, gov);
    }

    private static Territory HomeCity(Nation nation, CityType type) =>
        TerritoryData.AllTerritories.First(t => t.IsHomeCity(nation) && t.CityType == type);

    // ---- FactoryEngine personal-cash shortfall -------------------------------------------------

    [Fact]
    public void FactoryBuild_CoversPartialShortfallFromPersonalCashAndLogsContribution()
    {
        var (game, ns, gov) = BuildGame(Nation.USA, RondelData.FactorySlot, treasury: 4, cash: 9);
        var city = HomeCity(Nation.USA, CityType.LightBlue);

        var result = FactoryEngine.BuildFactory(null, game, city.Id);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(8, gov.Cash);
        Assert.True(game.TerritoryStates.First(t => t.TerritoryId == city.Id).HasFactory);
        var action = Assert.Single(game.Actions, a => a.ActionType == "Factory");
        var meta = JsonSerializer.Deserialize<ActionMetadata>(action.Metadata)!;
        Assert.Equal(1, meta.PersonalContribution);
    }

    [Fact]
    public void FactoryBuild_CoversFullCostFromPersonalCashWhenTreasuryIsZero()
    {
        var (game, ns, gov) = BuildGame(Nation.USA, RondelData.FactorySlot, treasury: 0, cash: 5);
        var city = HomeCity(Nation.USA, CityType.Brown);

        var result = FactoryEngine.BuildFactory(null, game, city.Id);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(0, gov.Cash);
        var action = Assert.Single(game.Actions, a => a.ActionType == "Factory");
        var meta = JsonSerializer.Deserialize<ActionMetadata>(action.Metadata)!;
        Assert.Equal(5, meta.PersonalContribution);
    }

    [Fact]
    public void FactoryBuild_LeavesPersonalContributionNullWhenTreasuryCoversFullCost()
    {
        var (game, ns, gov) = BuildGame(Nation.USA, RondelData.FactorySlot, treasury: 5, cash: 9);
        var city = HomeCity(Nation.USA, CityType.Brown);

        var result = FactoryEngine.BuildFactory(null, game, city.Id);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(9, gov.Cash);
        var action = Assert.Single(game.Actions, a => a.ActionType == "Factory");
        var meta = JsonSerializer.Deserialize<ActionMetadata>(action.Metadata)!;
        Assert.Null(meta.PersonalContribution);
    }

    [Fact]
    public void FactoryBuild_FailsWhenCombinedTreasuryAndCashAreInsufficient()
    {
        var (game, ns, gov) = BuildGame(Nation.USA, RondelData.FactorySlot, treasury: 2, cash: 2);
        var city = HomeCity(Nation.USA, CityType.Brown);

        var result = FactoryEngine.BuildFactory(null, game, city.Id);

        Assert.False(result.Ok);
        Assert.Equal(2, ns.Treasury);
        Assert.Equal(2, gov.Cash);
        Assert.False(ns.HasBuiltThisTurn);
        Assert.False(game.TerritoryStates.First(t => t.TerritoryId == city.Id).HasFactory);
    }

    // ---- ImportEngine personal-cash shortfall --------------------------------------------------

    [Fact]
    public void ImportBatch_CoversShortfallFromPersonalCashAndLogsContribution()
    {
        var (game, ns, gov) = BuildGame(Nation.Europe, RondelData.ImportSlot, treasury: 1, cash: 5);
        var brown = HomeCity(Nation.Europe, CityType.Brown);
        var port = HomeCity(Nation.Europe, CityType.LightBlue);

        var result = ImportEngine.Import(null, game, new[] { (UnitType.Army, brown.Id), (UnitType.Fleet, port.Id), (UnitType.Army, port.Id) });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(3, gov.Cash);
        Assert.Equal(3, game.Units.Count(u => u.Nation == Nation.Europe));
        var action = Assert.Single(game.Actions, a => a.ActionType == "Import");
        var meta = JsonSerializer.Deserialize<ImportMetadata>(action.Metadata)!;
        Assert.Equal(2, meta.PersonalContribution);
    }

    [Fact]
    public void ImportBatch_RejectsWhenCombinedFundsAreInsufficientWithoutMutatingState()
    {
        var (game, ns, gov) = BuildGame(Nation.Europe, RondelData.ImportSlot, treasury: 1, cash: 1);
        var brown = HomeCity(Nation.Europe, CityType.Brown);

        var result = ImportEngine.Import(null, game, new[] { (UnitType.Army, brown.Id), (UnitType.Army, brown.Id), (UnitType.Army, brown.Id) });

        Assert.False(result.Ok);
        Assert.Equal(1, ns.Treasury);
        Assert.Equal(1, gov.Cash);
        Assert.Empty(game.Units);
        Assert.False(ns.HasImportedThisTurn);
    }

    [Fact]
    public void ImportStepwise_PlaceOneUsesTreasuryFirstThenPersonalCash()
    {
        var (game, ns, gov) = BuildGame(Nation.China, RondelData.ImportSlot, treasury: 1, cash: 2);
        var brown = HomeCity(Nation.China, CityType.Brown);

        Assert.True(ImportEngine.PlaceOne(null, game, brown.Id, UnitType.Army).Ok);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(2, gov.Cash);

        Assert.True(ImportEngine.PlaceOne(null, game, brown.Id, UnitType.Army).Ok);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(1, gov.Cash);

        Assert.True(ImportEngine.PlaceOne(null, game, brown.Id, UnitType.Army).Ok);
        Assert.Equal(0, ns.Treasury);
        Assert.Equal(0, gov.Cash);

        Assert.False(ImportEngine.PlaceOne(null, game, brown.Id, UnitType.Army).Ok);
        ImportEngine.CompleteImport(null, game, new[]
        {
            (UnitType.Army, brown.Id),
            (UnitType.Army, brown.Id),
            (UnitType.Army, brown.Id)
        }, personalContribution: 2);

        var action = Assert.Single(game.Actions, a => a.ActionType == "Import");
        var meta = JsonSerializer.Deserialize<ImportMetadata>(action.Metadata)!;
        Assert.Equal(2, meta.PersonalContribution);
    }

    // ---- BotStrategyBase & RLBotStrategy shortfall heuristics ----------------------------------

    [Fact]
    public void LegacyBotFactoryShortfallHeuristic_AllowsSmallShortfallsEarlyAndBlocksLargeOrEndgame()
    {
        var (game, ns, gov) = BuildGame(Nation.USA, RondelData.TaxationSlot, treasury: 4, cash: 9, power: 5, botType: "RL-10");

        // 1M shortfall with maxPower < 20 -> allowed
        Assert.True(BotStrategyBase.CanFundFactoryWithPersonalShortfall(game, ns, gov));

        // 2M shortfall with maxPower < 15 and ns.Power < 15 -> allowed
        ns.Treasury = 3;
        Assert.True(BotStrategyBase.CanFundFactoryWithPersonalShortfall(game, ns, gov));

        // 2M shortfall when another nation is at 15+ power -> disallowed
        game.NationStates.First(n => n.Nation == Nation.India).Power = 15;
        Assert.False(BotStrategyBase.CanFundFactoryWithPersonalShortfall(game, ns, gov));

        // 1M shortfall still allowed at maxPower = 15 (< 20)
        ns.Treasury = 4;
        Assert.True(BotStrategyBase.CanFundFactoryWithPersonalShortfall(game, ns, gov));

        // 1M shortfall blocked in endgame (maxPower >= 20)
        game.NationStates.First(n => n.Nation == Nation.India).Power = 20;
        Assert.False(BotStrategyBase.CanFundFactoryWithPersonalShortfall(game, ns, gov));

        // 3M+ shortfall always blocked for heuristic/legacy RL even at power 0
        game.NationStates.First(n => n.Nation == Nation.India).Power = 0;
        ns.Treasury = 2;
        Assert.False(BotStrategyBase.CanFundFactoryWithPersonalShortfall(game, ns, gov));
    }

    [Fact]
    public void LegacyBotImportShortfallHeuristic_OnlyAllowsPersonalCashWhenHomeProvinceIsThreatened()
    {
        var (game, ns, gov) = BuildGame(Nation.Russia, RondelData.InvestorSlot, treasury: 0, cash: 10, power: 6, botType: "RL-10");

        // No hostile enemy in home provinces -> do not burn personal cash on Import
        Assert.False(BotStrategyBase.CanFundNextImportWithPersonalShortfall(game, ns, gov, personalSpentSoFar: 0));
        Assert.True(RLBotStrategy.ShouldMaskRondelSlot(game, ns, RondelData.ImportSlot, moveCost: 0, allowFullShortfall: false));

        // Hostile foreign army in Moscow -> allow up to 2M personal cash for urgent defense when maxPower < 20
        game.Units.Add(new Unit { Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Moscow", IsHostile = true });
        Assert.True(BotStrategyBase.CanFundNextImportWithPersonalShortfall(game, ns, gov, personalSpentSoFar: 0));
        Assert.True(BotStrategyBase.CanFundNextImportWithPersonalShortfall(game, ns, gov, personalSpentSoFar: 1));
        Assert.False(BotStrategyBase.CanFundNextImportWithPersonalShortfall(game, ns, gov, personalSpentSoFar: 2));
        Assert.False(RLBotStrategy.ShouldMaskRondelSlot(game, ns, RondelData.ImportSlot, moveCost: 0, allowFullShortfall: false));

        // Full shortfall mode (RL-11+ / training) unmasks Import even without hostile threat when cash >= 1
        game.Units.Clear();
        Assert.False(RLBotStrategy.ShouldMaskRondelSlot(game, ns, RondelData.ImportSlot, moveCost: 0, allowFullShortfall: true));
    }

    [Fact]
    public async Task Replay_ReconstructsPersonalCashDeductionForFactoryAndImport()
    {
        string dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;

        await using var ctx = new ApplicationDbContext(options);
        var govId = Guid.NewGuid();
        var gameId = Guid.NewGuid();
        var game = new Game
        {
            Id = gameId,
            Name = "Replay shortfall",
            Status = GameStatus.InProgress,
            CurrentTurnNation = Nation.USA,
            Players = new List<Player>
            {
                new() { Id = govId, GameId = gameId, IsBot = true, BotName = "Hero", Cash = 9 }
            },
            NationStates = Enum.GetValues<Nation>().Select(n => new NationState
            {
                GameId = gameId,
                Nation = n,
                ControllerId = govId,
                RondelPosition = n == Nation.USA ? RondelData.FactorySlot : 0,
                Treasury = n == Nation.USA ? 4 : 0
            }).ToList(),
            TerritoryStates = TerritoryData.AllTerritories.Select(t => new TerritoryState
            {
                GameId = gameId,
                TerritoryId = t.Id
            }).ToList(),
            Units = new List<Unit>(),
            Bonds = new List<Bond>(),
            Actions = new List<GameAction>()
        };
        ctx.Games.Add(game);
        await ctx.SaveChangesAsync();

        var city = HomeCity(Nation.USA, CityType.LightBlue);
        var factoryAction = new GameActionDto
        {
            Id = Guid.NewGuid(),
            OrderIndex = 1,
            PlayerName = "Hero",
            Nation = Nation.USA,
            ActionType = "Factory",
            Metadata = JsonSerializer.Serialize(new ActionMetadata { TerritoryId = city.Id, PersonalContribution = 1 })
        };

        var replay = new GameReplayService();
        var factRes = await replay.ReplayActionsAsync(ctx, gameId, new[] { factoryAction });
        Assert.True(factRes.Success, factRes.ErrorMessage);

        var usaAfterFactory = await ctx.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == Nation.USA);
        var heroAfterFactory = await ctx.Players.FirstAsync(p => p.Id == govId);
        Assert.Equal(0, usaAfterFactory.Treasury);
        Assert.Equal(8, heroAfterFactory.Cash);

        // Now replay an Import of 2 units with 0M treasury and 8M cash -> should deduct 2M from personal cash.
        usaAfterFactory.RondelPosition = RondelData.ImportSlot;
        await ctx.SaveChangesAsync();

        var importAction = new GameActionDto
        {
            Id = Guid.NewGuid(),
            OrderIndex = 2,
            PlayerName = "Hero",
            Nation = Nation.USA,
            ActionType = "Import",
            Metadata = JsonSerializer.Serialize(new ImportMetadata
            {
                ImportedCount = 2,
                PersonalContribution = 2,
                Units = new List<ImportUnitInfo>
                {
                    new() { UnitType = UnitType.Army, TerritoryId = city.Id, TerritoryName = city.Name },
                    new() { UnitType = UnitType.Fleet, TerritoryId = city.Id, TerritoryName = city.Name }
                }
            })
        };

        var impRes = await replay.ReplayActionsAsync(ctx, gameId, new[] { importAction });
        Assert.True(impRes.Success, impRes.ErrorMessage);

        var usaAfterImport = await ctx.NationStates.FirstAsync(n => n.GameId == gameId && n.Nation == Nation.USA);
        var heroAfterImport = await ctx.Players.FirstAsync(p => p.Id == govId);
        Assert.Equal(0, usaAfterImport.Treasury);
        Assert.Equal(6, heroAfterImport.Cash);
    }
}
