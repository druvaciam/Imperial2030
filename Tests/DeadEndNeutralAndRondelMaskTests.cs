using System;
using System.Collections.Generic;
using System.Linq;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Xunit;

namespace Imperial2030.Tests;

public sealed class DeadEndNeutralAndRondelMaskTests
{
    private static Game NewGame(Nation nation, Guid? controllerId = null)
    {
        var ctrlId = controllerId ?? Guid.NewGuid();
        return new Game
        {
            Id = Guid.NewGuid(),
            Name = "Dead-end and rondel mask test",
            Status = GameStatus.InProgress,
            CurrentTurnNation = nation,
            CurrentManeuverPhase = ManeuverPhase.Armies,
            Players = new List<Player>
            {
                new() { Id = ctrlId, IsBot = true, BotType = "RL-6", BotName = "Bot RL-6", Cash = 20 }
            },
            NationStates = Enum.GetValues<Nation>().Select(n => new NationState
            {
                Nation = n,
                ControllerId = n == nation ? ctrlId : Guid.NewGuid(),
                Power = 6,
                Treasury = 10,
                RondelPosition = RondelData.InvestorSlot
            }).ToList(),
            TerritoryStates = new List<TerritoryState>(),
            Units = new List<Unit>(),
            Actions = new List<GameAction>()
        };
    }

    private static Unit Army(Nation nation, string territoryId) => new()
    {
        Id = Guid.NewGuid(),
        Nation = nation,
        UnitType = UnitType.Army,
        TerritoryId = territoryId
    };

    private static void SetControl(Game game, Nation nation, params string[] territoryIds)
    {
        foreach (var id in territoryIds)
        {
            game.TerritoryStates.Add(new TerritoryState { TerritoryId = id, Controller = nation });
        }
    }

    // --- 1. RL strategic potential: evacuating safe dead-end Argentina ---

    [Fact]
    public void MovingFromSafeDeadEndArgentinaBackHomeRaisesPotential()
    {
        var game = NewGame(Nation.Brazil);
        SetControl(game, Nation.Brazil, "Argentina", "Peru", "Colombia");
        var mover = Army(Nation.Brazil, "Argentina");
        game.Units.Add(mover);
        // Existing army in Colombia already covers Mexico so usefulObjectives count does not change
        // when stepping home — the delta isolates dead-end Argentina vs home rail staging.
        game.Units.Add(Army(Nation.Brazil, "Colombia"));
        var controllerId = game.NationStates.Single(n => n.Nation == Nation.Brazil).ControllerId!.Value;

        float inArgentina = TcpTrainingServer.CalculateManeuverStrategicPotential(game, Nation.Brazil, controllerId);
        mover.TerritoryId = "Brasilia";
        float inBrasilia = TcpTrainingServer.CalculateManeuverStrategicPotential(game, Nation.Brazil, controllerId);

        Assert.True(inBrasilia > inArgentina,
            $"Moving from safe dead-end Argentina ({inArgentina}) back to Brasilia ({inBrasilia}) should raise potential.");
    }

    [Fact]
    public void MovingFromSafeDeadEndArgentinaToObjectiveReachingPeruRaisesPotentialEvenMore()
    {
        var game = NewGame(Nation.Brazil);
        SetControl(game, Nation.Brazil, "Argentina", "Peru"); // Colombia is uncontrolled -> objective reachable from Peru
        var mover = Army(Nation.Brazil, "Argentina");
        game.Units.Add(mover);
        var controllerId = game.NationStates.Single(n => n.Nation == Nation.Brazil).ControllerId!.Value;

        float inArgentina = TcpTrainingServer.CalculateManeuverStrategicPotential(game, Nation.Brazil, controllerId);
        mover.TerritoryId = "Brasilia";
        float inBrasilia = TcpTrainingServer.CalculateManeuverStrategicPotential(game, Nation.Brazil, controllerId);
        mover.TerritoryId = "Peru";
        float inPeru = TcpTrainingServer.CalculateManeuverStrategicPotential(game, Nation.Brazil, controllerId);

        Assert.True(inBrasilia > inArgentina, $"Expected Brasilia ({inBrasilia}) > Argentina ({inArgentina}).");
        Assert.True(inPeru > inBrasilia, $"Expected Peru ({inPeru}) > Brasilia ({inBrasilia}) when Colombia is open.");
    }

    [Fact]
    public void ThreatenedArgentinaDefenderIsNotPenalizedAsStrandedButSafeArgentinaArmiesAre()
    {
        // Board 1: Argentina is threatened by a USA army in Peru -> placing a Brazilian army in Argentina
        // is NOT penalized as stranded (it raises potential vs having no defender in Argentina).
        var threatenedGame = NewGame(Nation.Brazil);
        SetControl(threatenedGame, Nation.Brazil, "Argentina");
        threatenedGame.Units.Add(Army(Nation.USA, "Peru"));
        var threatenedCtrl = threatenedGame.NationStates.Single(n => n.Nation == Nation.Brazil).ControllerId!.Value;
        float withoutArgentinaDefender = TcpTrainingServer.CalculateManeuverStrategicPotential(threatenedGame, Nation.Brazil, threatenedCtrl);
        threatenedGame.Units.Add(Army(Nation.Brazil, "Argentina"));
        float withArgentinaDefender = TcpTrainingServer.CalculateManeuverStrategicPotential(threatenedGame, Nation.Brazil, threatenedCtrl);

        Assert.True(withArgentinaDefender > withoutArgentinaDefender,
            $"An army in Argentina facing an enemy in Peru should raise potential ({withoutArgentinaDefender} -> {withArgentinaDefender}).");

        // Board 2: Argentina has no threat and reaches no useful objectives -> each parked army lowers potential.
        var safeGame = NewGame(Nation.Brazil);
        SetControl(safeGame, Nation.Brazil, "Argentina", "Peru", "Colombia");
        var safeCtrl = safeGame.NationStates.Single(n => n.Nation == Nation.Brazil).ControllerId!.Value;
        float safeZero = TcpTrainingServer.CalculateManeuverStrategicPotential(safeGame, Nation.Brazil, safeCtrl);
        safeGame.Units.Add(Army(Nation.Brazil, "Argentina"));
        float safeSingle = TcpTrainingServer.CalculateManeuverStrategicPotential(safeGame, Nation.Brazil, safeCtrl);
        safeGame.Units.Add(Army(Nation.Brazil, "Argentina"));
        float safeDouble = TcpTrainingServer.CalculateManeuverStrategicPotential(safeGame, Nation.Brazil, safeCtrl);

        Assert.True(safeSingle < safeZero,
            $"A stranded army in safe dead-end Argentina should lower potential ({safeZero} -> {safeSingle}).");
        Assert.True(safeDouble < safeSingle,
            $"A second stranded army in safe dead-end Argentina should lower potential further ({safeSingle} -> {safeDouble}).");
    }

    // --- 2. Heuristic bots: evacuating safe dead-end Argentina ---

    [Fact]
    public void DefaultBotPrefersMovingToPeruOrHomeOverStayingInSafeDeadEndArgentina()
    {
        var controller = new Player();
        var game = NewGame(Nation.Brazil, controller.Id);
        game.Players.Clear();
        game.Players.Add(controller);
        SetControl(game, Nation.Brazil, "Argentina", "Peru"); // Colombia open -> Peru reaches objective
        var mover = Army(Nation.Brazil, "Argentina");
        game.Units.Add(mover);

        var strategy = new DefaultBotStrategy();

        double stayArgentina = strategy.ScoreManeuverDestination(game, mover, "Argentina", controller);
        double movePeru = strategy.ScoreManeuverDestination(game, mover, "Peru", controller);
        double moveBrasilia = strategy.ScoreManeuverDestination(game, mover, "Brasilia", controller);

        Assert.True(movePeru > stayArgentina, $"Expected Peru ({movePeru}) > stay Argentina ({stayArgentina}).");
        Assert.True(moveBrasilia > stayArgentina, $"Expected Brasilia ({moveBrasilia}) > stay Argentina ({stayArgentina}).");
    }

    [Fact]
    public void DefaultBotPrefersMovingHomeOverStayingWhenArgentinaHasNoThreatAndPeruIsAlsoSafe()
    {
        var controller = new Player();
        var game = NewGame(Nation.Brazil, controller.Id);
        game.Players.Clear();
        game.Players.Add(controller);
        SetControl(game, Nation.Brazil, "Argentina", "Peru", "Colombia");
        var mover = Army(Nation.Brazil, "Argentina");
        game.Units.Add(mover);
        // Existing army in Peru so Peru is already defended
        game.Units.Add(Army(Nation.Brazil, "Peru"));

        var strategy = new DefaultBotStrategy();

        double stayArgentina = strategy.ScoreManeuverDestination(game, mover, "Argentina", controller);
        double moveBrasilia = strategy.ScoreManeuverDestination(game, mover, "Brasilia", controller);

        Assert.True(moveBrasilia > stayArgentina,
            $"Expected evacuating safe dead-end Argentina to Brasilia ({moveBrasilia}) to beat staying ({stayArgentina}).");
    }

    // --- 3. Rondel mask: dead slots & paid farther twin ---

    [Fact]
    public void RondelMaskBlocksPayingForFactoryWhenAllFourFactoriesAreBuilt()
    {
        var game = NewGame(Nation.Russia);
        var russia = game.NationStates.Single(n => n.Nation == Nation.Russia);
        russia.RondelPosition = RondelData.InvestorSlot; // slot 4 -> Factory (slot 1) is dist 5, cost 4M at power 6
        russia.Treasury = 15;
        foreach (var city in TerritoryData.AllTerritories.Where(t => t.Nation == Nation.Russia))
        {
            game.TerritoryStates.Add(new TerritoryState { TerritoryId = city.Id, HasFactory = true });
        }

        Assert.True(RLBotStrategy.ShouldMaskRondelSlot(game, russia, RondelData.FactorySlot, moveCost: 4));
    }

    [Fact]
    public void RondelMaskBlocksPayingForFartherTwinProductionSlot()
    {
        var game = NewGame(Nation.Russia);
        var russia = game.NationStates.Single(n => n.Nation == Nation.Russia);
        russia.RondelPosition = RondelData.FactorySlot; // slot 1 -> Prod1 (2) is free; Prod2 (6) is dist 5, cost 4M
        russia.Power = 6;

        Assert.True(RLBotStrategy.ShouldMaskRondelSlot(game, russia, RondelData.ProductionSlot2, moveCost: 4));
        Assert.False(RLBotStrategy.ShouldMaskRondelSlot(game, russia, RondelData.ProductionSlot1, moveCost: 0));
    }

    [Fact]
    public void RondelMaskAllowsDeadImportSlotWhenPassingOverInvestorButBlocksWhenNot()
    {
        var game = NewGame(Nation.Russia);
        var russia = game.NationStates.Single(n => n.Nation == Nation.Russia);
        russia.Treasury = 0;

        // Man1 (3) -> Import (5) crosses Investor (4) for free: allowed so player can trigger Investor pass-over.
        russia.RondelPosition = RondelData.ManeuverSlot1;
        Assert.False(RLBotStrategy.ShouldMaskRondelSlot(game, russia, RondelData.ImportSlot, moveCost: 0));

        // Investor (4) -> Import (5) does NOT cross Investor and treasury is 0: dead slot, masked.
        russia.RondelPosition = RondelData.InvestorSlot;
        Assert.True(RLBotStrategy.ShouldMaskRondelSlot(game, russia, RondelData.ImportSlot, moveCost: 0));
    }
}
