using System.Collections.Concurrent;
using System.Reflection;
using Imperial2030.Server.Engine;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

/// <summary>
/// The decisions the rules give a player that the RL agent could not make before RL-6: placing a nation
/// on any space (p.6), choosing hostile or friendly (p.10), a Swiss Bank forcing a stop (p.12) and
/// trading in a bond (p.11). Training asks each as its own question; models trained before keep playing
/// exactly as they were trained.
/// </summary>
public sealed class RL6DecisionTests
{
    private static readonly int BrazilBondBase = RLBotStrategy.BondActionBase + Array.IndexOf(RLStateEncoder.Nations, Nation.Brazil) * RLStateEncoder.BondCosts.Length;

    // ---------------------------------------------------------------- first placement (p.6)

    [Theory]
    [InlineData(RLBotStrategy.PlaceOnTaxationAction, RondelData.TaxationSlot)]
    [InlineData(RLBotStrategy.PlaceOnManeuver2Action, RondelData.ManeuverSlot2)]
    public async Task AFirstPlacementCanBeOnTheSpacesAMoveFromSpaceZeroCannotReach(int action, int slot)
    {
        var (game, rlPlayerId) = NewGame();
        game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition = null;
        var server = NewServer();

        Assert.True(Mask(server, game, rlPlayerId)[action]);
        await Step(server, game, rlPlayerId, action);

        Assert.Equal(slot, game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition);
    }

    [Fact]
    public void ThePlacementActionsAreNotOfferedOncePlaced()
    {
        var (game, rlPlayerId) = NewGame();
        var mask = Mask(NewServer(), game, rlPlayerId);
        Assert.False(mask[RLBotStrategy.PlaceOnTaxationAction]);
        Assert.False(mask[RLBotStrategy.PlaceOnManeuver2Action]);
    }

    // ---------------------------------------------------------------- hostile or friendly (p.10)

    [Theory]
    [InlineData(RLBotStrategy.FriendlyAction, true)]
    [InlineData(RLBotStrategy.HostileAction, false)]
    public async Task MovingWhereForeignUnitsStandAsksHostileOrFriendly(int answer, bool bothStillThere)
    {
        var server = NewServer();

        var (asking, _, _, askingPlayer) = BrazilArmyNextToAUsArmy();
        var asked = await Step(server, asking, askingPlayer, 0, MoveTo("Colombia")); // Production -> Maneuver, Manaus -> Colombia
        Assert.Equal([RLBotStrategy.HostileAction, RLBotStrategy.FriendlyAction], Legal(asked!.ActionMask));

        var (game, mover, enemy, rlPlayerId) = BrazilArmyNextToAUsArmy();
        await Step(server, game, rlPlayerId, 0, MoveTo("Colombia"), answer);
        Assert.Equal(bothStillThere, game.Units.Contains(mover) && game.Units.Contains(enemy));
        if (bothStillThere)
        {
            Assert.Equal("Colombia", mover.TerritoryId);
            Assert.False(mover.IsHostile);
        }
    }

    [Fact]
    public async Task MovingIntoAnEmptyNeutralRegionAsksNothing()
    {
        var (game, mover, enemy, rlPlayerId) = BrazilArmyNextToAUsArmy();
        game.Units.Remove(enemy);

        var response = await Step(NewServer(), game, rlPlayerId, 0, MoveTo("Colombia"));

        Assert.Equal("Colombia", mover.TerritoryId);
        Assert.False(response!.ActionMask[RLBotStrategy.HostileAction]);
    }

    // ---------------------------------------------------------------- Swiss Bank (p.12)

    [Theory]
    [InlineData(RLBotStrategy.SwissBankForceAction, RondelData.InvestorSlot)]
    [InlineData(RLBotStrategy.SwissBankPassAction, RondelData.ImportSlot)]
    public async Task ASwissBankAgentIsAskedWhetherToForceTheStop(int answer, int brazilEndsOn)
    {
        var server = NewServer();

        var (asking, askingPlayer) = BrazilPassingInvestorWithTheAgentAsSwissBank();
        Assert.False(await AdvanceUntilRLTurn(server, asking, askingPlayer)); // the loop stops for the agent's answer
        Assert.Equal([RLBotStrategy.SwissBankForceAction, RLBotStrategy.SwissBankPassAction], Legal(Mask(server, asking, askingPlayer)));

        var (game, rlPlayerId) = BrazilPassingInvestorWithTheAgentAsSwissBank();
        await Step(server, game, rlPlayerId, answer);
        Assert.Equal(brazilEndsOn, game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition);
    }

    // ---------------------------------------------------------------- trade-in (p.11)

    [Fact]
    public async Task ABondReachableOnlyByATradeInIsOfferedAndBoughtThatWay()
    {
        var (game, rlPlayerId, four, six) = InvestorTurnHoldingBrazilFour(cash: 3);
        var server = NewServer();
        int buySix = BrazilBondBase + Array.IndexOf(RLStateEncoder.BondCosts, 6);
        int returnFour = RLBotStrategy.TradeInActionBase + Array.IndexOf(RLStateEncoder.BondCosts, 4);

        Assert.True(Mask(server, game, rlPlayerId)[buySix]); // 3M cannot buy the 6M bond outright

        var asked = await Step(server, game, rlPlayerId, buySix, returnFour);

        Assert.Equal(rlPlayerId, six.HolderId);
        Assert.Null(four.HolderId);
        Assert.Equal(1, game.Players.Single(p => p.Id == rlPlayerId).Cash); // paid only the 2M difference
    }

    [Fact]
    public async Task TheTradeInQuestionOffersPayingInFullOnlyWhenAffordable()
    {
        var server = NewServer();
        int buySix = BrazilBondBase + Array.IndexOf(RLStateEncoder.BondCosts, 6);
        int returnFour = RLBotStrategy.TradeInActionBase + Array.IndexOf(RLStateEncoder.BondCosts, 4);

        var (poor, poorPlayer, _, _) = InvestorTurnHoldingBrazilFour(cash: 3);
        var poorAsk = await Step(server, poor, poorPlayer, buySix);
        Assert.Equal([returnFour], Legal(poorAsk!.ActionMask));

        var (rich, richPlayer, four, six) = InvestorTurnHoldingBrazilFour(cash: 10);
        var richAsk = await Step(server, rich, richPlayer, buySix);
        Assert.Equal([RLBotStrategy.NoTradeInAction, returnFour], Legal(richAsk!.ActionMask));

        var (game, rlPlayerId, keptFour, boughtSix) = InvestorTurnHoldingBrazilFour(cash: 10);
        await Step(server, game, rlPlayerId, buySix, RLBotStrategy.NoTradeInAction);
        Assert.Equal(rlPlayerId, keptFour.HolderId);
        Assert.Equal(rlPlayerId, boughtSix.HolderId);
        Assert.Equal(4, game.Players.Single(p => p.Id == rlPlayerId).Cash);
    }

    /// <summary>Every bot buys through the same path: a strategy's trade-in choice is carried out (rule #34).</summary>
    [Fact]
    public async Task TheSharedBotPathCarriesOutAStrategysTradeIn()
    {
        var (game, actorId, four, six) = InvestorTurnHoldingBrazilFour(cash: 3);
        var actor = game.Players.Single(p => p.Id == actorId);
        actor.BotType = BuysBrazilSixStrategy.BotType;

        await NewBotService(new BuysBrazilSixStrategy()).BotInvestorAction(null, game, actor);

        Assert.Equal(actorId, six.HolderId);
        Assert.Null(four.HolderId);
        Assert.Equal(1, actor.Cash);
    }

    // ---------------------------------------------------------------- older models (rule #17)

    /// <summary>
    /// RL-5 was trained without the new questions. It keeps the behavior it learned with - always
    /// hostile, the bond rule for the Swiss Bank, paying in full - instead of being asked through outputs
    /// it does not have.
    /// </summary>
    [Fact]
    public void AnOlderModelKeepsTheBehaviorItWasTrainedWith()
    {
        var (game, playerId, four, six) = InvestorTurnHoldingBrazilFour(cash: 10);
        var player = game.Players.Single(p => p.Id == playerId);
        var rl5 = new RecordingRl();
        var army = new Unit { Id = Guid.NewGuid(), Nation = Nation.Brazil, UnitType = UnitType.Army, TerritoryId = "Manaus" };

        Assert.True(rl5.DecideHostility(game, army, "Colombia", player, hasEnemy: true, isForeignHome: false));
        Assert.True(rl5.ShouldForceSwissBankStop(game, player, Nation.Brazil)); // holds a Brazil bond
        Assert.False(rl5.ShouldForceSwissBankStop(game, player, Nation.China));
        Assert.Null(rl5.ChooseTradeIn(game, player, six, [four]));
        Assert.Equal(0, rl5.Asked);
    }

    /// <summary>
    /// The factory, import and destroy questions arrived with the 205-wide action space RL-5 has. They are
    /// guarded on that width, not on today's wider total - or RL-5 would quietly fall back to the heuristic.
    /// </summary>
    [Fact]
    public void AnOlderModelStillAnswersTheFactoryQuestionItself()
    {
        var (game, playerId) = NewGame();
        var brazil = game.NationStates.Single(ns => ns.Nation == Nation.Brazil);
        brazil.Treasury = 10;
        var rl5 = new RecordingRl();
        var validCities = TerritoryData.AllTerritories.Where(t => t.Nation == Nation.Brazil && t.CityType != CityType.None).ToList();

        rl5.ChooseCityForFactory(game, Nation.Brazil, validCities);

        Assert.Equal(1, rl5.Asked);
    }

    [Fact]
    public void TheTraineesAnswerIsNotReadByAnotherRlPlayer()
    {
        var trainee = new Player { Id = Guid.NewGuid() };
        var opponent = new Player { Id = Guid.NewGuid() };
        RLBotStrategy.TrainingActionOverride.Value = RLBotStrategy.RetreatAction;
        RLBotStrategy.TrainingOverridePlayer.Value = trainee.Id;
        try
        {
            Assert.Equal(RLBotStrategy.RetreatAction, RLBotStrategy.TrainingOverrideFor(trainee));
            Assert.Null(RLBotStrategy.TrainingOverrideFor(opponent));
        }
        finally
        {
            RLBotStrategy.TrainingActionOverride.Value = null;
            RLBotStrategy.TrainingOverridePlayer.Value = null;
        }
    }

    // ---------------------------------------------------------------- player count

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public async Task AnEpisodeIsPlayedWithTheRequestedNumberOfPlayers(int players)
    {
        var server = NewServer();
        var reset = typeof(TcpTrainingServer).GetMethod("HandleResetAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var request = new TcpTrainingServer.TcpRequest { Command = "reset", BotType = "RL-Count", Opponents = ["Default"], PlayerCount = players };
        var start = await (Task<TcpTrainingServer.ResetResponse>)reset.Invoke(server, [request])!;
        try
        {
            Assert.Equal(players, Sessions()[start.SessionId].Game.Players.Count);
            Assert.Contains(true, start.ActionMask);
        }
        finally
        {
            Sessions().TryRemove(start.SessionId, out _);
        }
    }

    /// <summary>BotService scores every rondel space in turn; the state is encoded once for the decision, not once per space.</summary>
    [Fact]
    public void ARondelDecisionEncodesTheStateOnce()
    {
        var (game, rlPlayerId) = NewGame();
        var opponent = game.Players.Single(p => p.Id != rlPlayerId);
        var brazil = game.NationStates.Single(ns => ns.Nation == Nation.Brazil);
        brazil.ControllerId = opponent.Id;
        var rl = new RecordingRl();

        for (int slot = 0; slot < RondelData.SlotCount; slot++) rl.ScoreRondelSlot(slot, game, brazil, opponent, 0, 0);
        Assert.Equal(1, rl.Asked);

        brazil.RondelPosition = RondelData.ManeuverSlot1; // the next decision
        rl.ScoreRondelSlot(0, game, brazil, opponent, 0, 0);
        Assert.Equal(2, rl.Asked);
    }

    // ---------------------------------------------------------------- answering in queue order

    /// <summary>
    /// Two of the agent's nations defend in one battle. Each is its own question (p.10: each defender
    /// "can call for a battle"); the second used to copy the first one's answer without being asked.
    /// </summary>
    [Fact]
    public async Task EachOfTheAgentsDefendingNationsIsAskedSeparately()
    {
        var (game, rlPlayerId) = UsArmyAttackingInColombia(Nation.Brazil, Nation.India);

        var response = await Step(NewServer(), game, rlPlayerId, RLBotStrategy.RetreatAction);

        Assert.Equal([Nation.India], game.PendingBattleDefenders);
        Assert.Equal([RLBotStrategy.FightAction, RLBotStrategy.RetreatAction], Legal(response!.ActionMask));
    }

    /// <summary>An opponent defending ahead of the agent answers first; the agent is asked only if the battle is still open.</summary>
    [Fact]
    public async Task AnOpponentAheadInTheBattleQueueAnswersBeforeTheAgentIsAsked()
    {
        var (game, rlPlayerId) = UsArmyAttackingInColombia(Nation.China, Nation.Brazil);
        var other = game.Players.Single(p => p.Id != rlPlayerId);
        game.NationStates.Single(ns => ns.Nation == Nation.China).ControllerId = other.Id;

        Assert.False(await AdvanceUntilRLTurn(NewServer(), game, rlPlayerId));

        Assert.DoesNotContain(Nation.China, game.PendingBattleDefenders);
    }

    /// <summary>A Swiss Bank ahead of the agent that forces the stop settles the question: the agent's answer would change nothing.</summary>
    [Fact]
    public async Task AnOpponentSwissBankAheadThatForcesTheStopIsNotFollowedByAQuestionToTheAgent()
    {
        var (game, rlPlayerId) = BrazilPassingInvestorWithTheAgentAsSwissBank();
        var other = game.Players.Single(p => p.Id != rlPlayerId);
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.Brazil, Cost = 2, Interest = 1, HolderId = other.Id }); // base rule: force
        game.PendingSwissBankResponders = [other.Id, rlPlayerId];
        game.NationStates.Single(ns => ns.Nation == Nation.USA).ControllerId = rlPlayerId; // the agent's turn comes after Brazil's

        Assert.False(await AdvanceUntilRLTurn(NewServer(), game, rlPlayerId));

        Assert.Equal(RondelData.InvestorSlot, game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition);
        Assert.Null(game.PendingSwissBankForceNation);
    }

    [Fact]
    public async Task AnOpponentSwissBankAheadThatLetsItPassLeavesTheQuestionToTheAgent()
    {
        var (game, rlPlayerId) = BrazilPassingInvestorWithTheAgentAsSwissBank();
        var other = game.Players.Single(p => p.Id != rlPlayerId);
        game.PendingSwissBankResponders = [other.Id, rlPlayerId]; // holds no Brazil bond: base rule lets it pass
        RLBotStrategy.IsTraining = true;
        game.Players.Single(p => p.Id == rlPlayerId).BotName = "RL-6Agent"; // the trainee: pauses for Python

        Assert.False(await AdvanceUntilRLTurn(NewServer(), game, rlPlayerId));

        Assert.Equal([rlPlayerId], game.PendingSwissBankResponders);
    }

    // ---------------------------------------------------------------- own home, factory after a stand-up

    /// <summary>Foreign units in a nation's own home province are always fought (ManeuverEngine.MoveArmy): nothing to ask.</summary>
    [Fact]
    public async Task EnteringTheNationsOwnHomeProvinceWithForeignUnitsInItAsksNothing()
    {
        var (game, mover, enemy, rlPlayerId) = BrazilArmyNextToAUsArmy();
        mover.TerritoryId = "Colombia";
        enemy.TerritoryId = "Manaus";

        var response = await Step(NewServer(), game, rlPlayerId, 0, MoveTo("Manaus"));

        Assert.False(response!.ActionMask[RLBotStrategy.HostileAction]);
        Assert.DoesNotContain(mover, game.Units);
        Assert.DoesNotContain(enemy, game.Units);
    }

    /// <summary>
    /// Standing up in a foreign factory province beats its last defender, leaving three armies on the
    /// factory: the agent is offered to destroy it, as after a move that clears it.
    /// </summary>
    [Fact]
    public async Task ClearingAFactoryByStandingUpOffersToDestroyIt()
    {
        var (game, rlPlayerId) = NewGame();
        game.NationStates.Single(ns => ns.Nation == Nation.USA).ControllerId = null; // nobody to call for a battle
        for (int i = 0; i < 4; i++)
            game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.Brazil, UnitType = UnitType.Army, TerritoryId = "NewYork", IsHostile = false }); // lying down
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Army, TerritoryId = "NewYork" });
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "NewYork", HasFactory = true });
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Chicago", HasFactory = true });

        var response = await Step(NewServer(), game, rlPlayerId, 0, 126, RLBotStrategy.HostileAction); // Maneuver, stay, stand up

        Assert.DoesNotContain(game.Units, u => u.Nation == Nation.USA);
        Assert.True(response!.ActionMask[RLBotStrategy.FactoryDestroyAction]);
    }

    /// <summary>
    /// The agent's last army attacks a foreign factory; the defender - another player's - settles the
    /// battle during the opponents' answers. The maneuver is not over yet: the agent is offered to destroy
    /// the factory before it could end the phase.
    /// </summary>
    [Fact]
    public async Task AFactoryClearedByTheLastArmysBattleIsOfferedForDestruction()
    {
        var (game, rlPlayerId) = NewGame();
        RLBotStrategy.IsTraining = true;
        game.Players.Single(p => p.Id == rlPlayerId).BotName = "RL-6Agent"; // the trainee: pauses for Python
        game.NationStates.Single(ns => ns.Nation == Nation.USA).ControllerId = game.Players.Single(p => p.Id != rlPlayerId).Id;
        var brazil = game.NationStates.Single(ns => ns.Nation == Nation.Brazil);
        brazil.RondelPosition = RondelData.ManeuverSlot1;
        game.CurrentManeuverPhase = ManeuverPhase.Armies; // mid-maneuver: three armies already moved in
        for (int i = 0; i < 3; i++)
            game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.Brazil, UnitType = UnitType.Army, TerritoryId = "NewYork", IsHostile = false, HasMoved = true });
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.Brazil, UnitType = UnitType.Army, TerritoryId = "Quebec", IsHostile = false }); // the last to move
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Army, TerritoryId = "NewYork" });
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "NewYork", HasFactory = true });
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Chicago", HasFactory = true });

        var session = new TcpTrainingServer.TrainingSession { Game = game, RLPlayerId = rlPlayerId, ManeuverSelectedTerritoryId = "Quebec" };
        var response = await Step(NewServer(), session, MoveTo("NewYork"), RLBotStrategy.HostileAction);

        Assert.DoesNotContain(game.Units, u => u.Nation == Nation.USA && u.TerritoryId == "NewYork");
        Assert.True(response!.ActionMask[RLBotStrategy.FactoryDestroyAction]);
    }

    // ---------------------------------------------------------------- set-ups

    /// <summary>
    /// The USA - another player's - has attacked in Colombia, where armies of <paramref name="first"/> and
    /// <paramref name="second"/> (both the agent's) stand; they answer in that order.
    /// </summary>
    private static (Game Game, Guid RlPlayerId) UsArmyAttackingInColombia(Nation first, Nation second)
    {
        var (game, rlPlayerId) = NewGame();
        RLBotStrategy.IsTraining = true;
        game.Players.Single(p => p.Id == rlPlayerId).BotName = "RL-6Agent"; // the trainee: pauses for Python
        var other = game.Players.Single(p => p.Id != rlPlayerId);
        var usa = game.NationStates.Single(ns => ns.Nation == Nation.USA);
        usa.ControllerId = other.Id;
        usa.RondelPosition = RondelData.ManeuverSlot1;
        game.CurrentTurnNation = Nation.USA;
        game.CurrentManeuverPhase = ManeuverPhase.Armies;
        var attacker = new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Army, TerritoryId = "Colombia", IsHostile = true, HasMoved = true };
        game.Units.Add(attacker);
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = first, UnitType = UnitType.Army, TerritoryId = "Colombia" });
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = second, UnitType = UnitType.Army, TerritoryId = "Colombia" });
        game.PendingBattleTerritoryId = "Colombia";
        game.PendingBattleAggressorNation = Nation.USA;
        game.PendingBattleAggressorUnitId = attacker.Id;
        game.PendingBattleDefenders = [first, second];
        return (game, rlPlayerId);
    }

    private sealed class RecordingRl : RLBotStrategy
    {
        public int Asked;
        public RecordingRl() : base("RL-5") { }
        public override string Name => "RecordingRl5";
        internal override float[] GetStateVector(Game game, Player rlPlayer, RLDecisionContext context)
        {
            Asked++;
            return base.GetStateVector(game, rlPlayer, context);
        }
    }

    private sealed class BuysBrazilSixStrategy : DefaultBotStrategy
    {
        public const string BotType = "BuysBrazilSix";
        public override string Name => BotType;
        public override Bond? ChooseBondToBuy(Game game, Player actor, List<Nation> controlledNations, List<Bond> availableBonds)
            => availableBonds.Single(b => b.Nation == Nation.Brazil && b.Cost == 6);
    }

    /// <summary>The agent governs every nation; Brazil's turn, on Production.</summary>
    private static (Game Game, Guid RlPlayerId) NewGame()
    {
        var rlPlayerId = Guid.NewGuid();
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "RL_Training_RL6Decisions",
            Status = GameStatus.InProgress,
            CurrentTurnNation = Nation.Brazil,
            TurnCount = 5,
            Players = new List<Player>
            {
                new() { Id = rlPlayerId, IsBot = true, BotType = "RL-6", BotName = "Trainee", Cash = 10 },
                new() { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", BotName = "Other", Cash = 0 }
            },
            NationStates = Enum.GetValues<Nation>().Select(n => new NationState
            {
                Nation = n,
                ControllerId = rlPlayerId,
                RondelPosition = RondelData.ProductionSlot1
            }).ToList(),
            TerritoryStates = new List<TerritoryState>(),
            Units = new List<Unit>(),
            Bonds = new List<Bond>(),
            Actions = new List<GameAction>()
        };
        return (game, rlPlayerId);
    }

    /// <summary>
    /// A Brazilian army in Manaus; a US army in neighboring Colombia. The USA has no government: a
    /// peaceful arrival lets the defender call for a battle (p.10), and an ungoverned one has nobody to
    /// call it (BotService.HandleBotBattleResponse), so the outcome is the mover's choice alone.
    /// </summary>
    private static (Game Game, Unit Mover, Unit Enemy, Guid RlPlayerId) BrazilArmyNextToAUsArmy()
    {
        var (game, rlPlayerId) = NewGame();
        game.NationStates.Single(ns => ns.Nation == Nation.USA).ControllerId = null;
        var mover = new Unit { Id = Guid.NewGuid(), Nation = Nation.Brazil, UnitType = UnitType.Army, TerritoryId = "Manaus" };
        var enemy = new Unit { Id = Guid.NewGuid(), Nation = Nation.USA, UnitType = UnitType.Army, TerritoryId = "Colombia" };
        game.Units.Add(mover);
        game.Units.Add(enemy);
        // A second army still to move keeps the maneuver - and the turn - with the agent, so nobody else
        // has played when the test looks.
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.Brazil, UnitType = UnitType.Army, TerritoryId = "Brasilia" });
        return (game, mover, enemy, rlPlayerId);
    }

    /// <summary>
    /// Brazil - another player's - is moving from Maneuver past Investor to Import, with the money to pay
    /// its interest; the agent governs nothing, so it holds a Swiss Bank and is asked (RondelEngine).
    /// </summary>
    private static (Game Game, Guid RlPlayerId) BrazilPassingInvestorWithTheAgentAsSwissBank()
    {
        var (game, rlPlayerId) = NewGame();
        var other = game.Players.Single(p => p.Id != rlPlayerId);
        foreach (var ns in game.NationStates) ns.ControllerId = other.Id;
        var brazil = game.NationStates.Single(ns => ns.Nation == Nation.Brazil);
        brazil.RondelPosition = RondelData.ManeuverSlot1;
        brazil.Treasury = 10;
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.Brazil, Cost = 4, Interest = 2, HolderId = rlPlayerId });
        game.PendingSwissBankForceNation = Nation.Brazil;
        game.PendingSwissBankForceTargetSlot = RondelData.ImportSlot;
        game.PendingSwissBankResponders = [rlPlayerId];
        return (game, rlPlayerId);
    }

    /// <summary>An Investor turn for the agent, which holds Brazil's 4M bond; Brazil's 6M bond is in the bank.</summary>
    private static (Game Game, Guid RlPlayerId, Bond Four, Bond Six) InvestorTurnHoldingBrazilFour(int cash)
    {
        var (game, rlPlayerId) = NewGame();
        game.Players.Single(p => p.Id == rlPlayerId).Cash = cash;
        var four = new Bond { Id = Guid.NewGuid(), Nation = Nation.Brazil, Cost = 4, Interest = 2, HolderId = rlPlayerId };
        var six = new Bond { Id = Guid.NewGuid(), Nation = Nation.Brazil, Cost = 6, Interest = 3 };
        game.Bonds.Add(four);
        game.Bonds.Add(six);
        game.IsInvestorTurn = true;
        game.ActingPlayerId = rlPlayerId;
        game.InvestorCardHolderId = rlPlayerId;
        return (game, rlPlayerId, four, six);
    }

    private static int MoveTo(string territoryId) => 127 + Array.IndexOf(RLBotStrategy.AllManeuverTerritories, territoryId);

    private static int[] Legal(bool[] mask) => mask.Select((ok, a) => (ok, a)).Where(x => x.ok).Select(x => x.a).ToArray();

    private static ConcurrentDictionary<string, TcpTrainingServer.TrainingSession> Sessions()
        => (ConcurrentDictionary<string, TcpTrainingServer.TrainingSession>)typeof(TcpTrainingServer)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static bool[] Mask(TcpTrainingServer server, Game game, Guid rlPlayerId)
    {
        var method = typeof(TcpTrainingServer).GetMethod("GetActionMask", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (bool[])method.Invoke(server, [game, new TcpTrainingServer.TrainingSession { Game = game, RLPlayerId = rlPlayerId }])!;
    }

    private static Task<bool> AdvanceUntilRLTurn(TcpTrainingServer server, Game game, Guid rlPlayerId)
    {
        var method = typeof(TcpTrainingServer).GetMethod("AdvanceUntilRLTurn", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task<bool>)method.Invoke(server, [game, rlPlayerId])!;
    }

    private static Task<TcpTrainingServer.StepResponse?> Step(TcpTrainingServer server, Game game, Guid rlPlayerId, params int[] actions)
        => Step(server, new TcpTrainingServer.TrainingSession { Game = game, RLPlayerId = rlPlayerId }, actions);

    private static async Task<TcpTrainingServer.StepResponse?> Step(TcpTrainingServer server, TcpTrainingServer.TrainingSession session, params int[] actions)
    {
        var sessionId = Guid.NewGuid().ToString();
        Sessions()[sessionId] = session;
        var method = typeof(TcpTrainingServer).GetMethod("HandleStepAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            TcpTrainingServer.StepResponse? last = null;
            foreach (int action in actions)
            {
                last = await (Task<TcpTrainingServer.StepResponse?>)method.Invoke(server, [new TcpTrainingServer.TcpRequest { Command = "step", SessionId = sessionId, Action = action }])!;
            }
            return last;
        }
        finally
        {
            RLBotStrategy.TrainingActionOverride.Value = null;
            RLBotStrategy.TrainingOverridePlayer.Value = null;
            Sessions().TryRemove(sessionId, out _);
        }
    }

    private static BotService NewBotService(params IBotStrategy[] extra)
    {
        var hub = new Mock<IHubContext<Imperial2030.Server.Hubs.GameHub>>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
        hub.Setup(h => h.Clients).Returns(clients.Object);
        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(f => f.CreateScope()).Returns(() =>
        {
            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(INotificationService))).Returns(new Mock<INotificationService>().Object);
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
            return scope.Object;
        });
        var strategies = new List<IBotStrategy> { new DefaultBotStrategy(), new RandomBotStrategy() };
        strategies.AddRange(extra);
        return new BotService(scopeFactory.Object, hub.Object, strategies, NullLogger<BotService>.Instance) { SkipDelays = true };
    }

    private static TcpTrainingServer NewServer() => new(NewBotService(), NullLogger<TcpTrainingServer>.Instance);
}
