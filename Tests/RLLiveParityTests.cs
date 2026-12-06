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
/// What the deployed model is shown in a live game has to be what it was shown in training, asked from
/// the right player's seat and asked fresh each time. These tests record every observation the live
/// strategy builds for the model.
/// </summary>
public class RLLiveParityTests
{
    /// <summary>RL-5 as deployed, with every observation it builds for the model written down.</summary>
    private sealed class RecordingRl : RLBotStrategy
    {
        public const string BotType = "RecordingRl";
        public readonly List<(Guid Player, string? SelectedTerritory)> Observations = new();

        public RecordingRl() : base("RL-5") { }

        public override string Name => BotType;

        internal override float[] GetStateVector(Game game, Player rlPlayer, RLDecisionContext context)
        {
            Observations.Add((rlPlayer.Id, context.SelectedTerritory));
            return base.GetStateVector(game, rlPlayer, context);
        }
    }

    private static Game NewGame(params Player[] players) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Live parity",
        Status = GameStatus.InProgress,
        CurrentTurnNation = Nation.Brazil,
        TurnCount = 10,
        Players = players.ToList(),
        NationStates = Enum.GetValues<Nation>().Select(n => new NationState
        {
            Nation = n,
            ControllerId = players[0].Id,
            RondelPosition = RondelData.ManeuverSlot1
        }).ToList(),
        TerritoryStates = new List<TerritoryState>(),
        Units = new List<Unit>(),
        Bonds = new List<Bond>(),
        Actions = new List<GameAction>()
    };

    private static Player Bot(string type) => new() { Id = Guid.NewGuid(), IsBot = true, BotType = type, BotName = type };

    private static Unit Army(Nation nation, string territoryId, bool hostile = false)
        => new() { Id = Guid.NewGuid(), Nation = nation, UnitType = UnitType.Army, TerritoryId = territoryId, IsHostile = hostile };

    /// <summary>
    /// Training asks the destroy-or-keep question with no unit selected (TcpTrainingServer clears the
    /// selection after the move that set it up). The live bot used to put the factory's territory in that
    /// slot - a feature the model had only ever seen as "the unit being moved".
    /// </summary>
    [Fact]
    public void TheFactoryDestructionQuestionIsAskedAsTrainingAsksIt()
    {
        var bot = Bot(RecordingRl.BotType);
        var game = NewGame(bot);
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Beijing", HasFactory = true });
        var model = new RecordingRl();

        model.ShouldDestroyFactory(game, Nation.Brazil, "Beijing", bot);

        var observation = Assert.Single(model.Observations);
        Assert.Null(observation.SelectedTerritory);
    }

    /// <summary>
    /// A unit is asked where to go once per maneuver. The answer was cached by unit alone and never
    /// cleared, so a nation with one army replayed last turn's answer without asking the model again.
    /// </summary>
    [Fact]
    public void AUnitIsAskedAgainInItsNextManeuver()
    {
        var bot = Bot(RecordingRl.BotType);
        var game = NewGame(bot);
        var army = Army(Nation.Brazil, "Brasilia");
        game.Units.Add(army);
        var model = new RecordingRl();

        model.EndsManeuverPhaseEarly(game, army, bot);
        model.ScoreManeuverDestination(game, army, "Peru", bot); // same unit, same maneuver: no new question
        Assert.Single(model.Observations);

        // The next time Brazil maneuvers: a later turn, the army somewhere else.
        game.TurnCount += 6;
        army.TerritoryId = "Peru";
        model.EndsManeuverPhaseEarly(game, army, bot);

        Assert.Equal(2, model.Observations.Count);
        Assert.Equal("Peru", model.Observations[1].SelectedTerritory);
    }

    /// <summary>
    /// When a battle is offered to several defenders and a human answers first, the bot defender must
    /// still be asked from its own seat. It used to read the first defender in the queue - the human's
    /// nation - and decide as if it were that player.
    /// </summary>
    [Fact]
    public async Task ABotDefenderAnswersABattleFromItsOwnSeat()
    {
        var bot = Bot(RecordingRl.BotType);
        var human = new Player { Id = Guid.NewGuid(), IsBot = false, UserId = "human", BotName = null };
        var game = NewGame(bot, human);
        game.NationStates.Single(ns => ns.Nation == Nation.India).ControllerId = human.Id;
        game.CurrentTurnNation = Nation.China;

        var aggressor = Army(Nation.China, "Afghanistan", hostile: true);
        game.Units.Add(aggressor);
        game.Units.Add(Army(Nation.India, "Afghanistan"));
        game.Units.Add(Army(Nation.Brazil, "Afghanistan"));
        game.PendingBattleTerritoryId = "Afghanistan";
        game.PendingBattleAggressorNation = Nation.China;
        game.PendingBattleAggressorUnitId = aggressor.Id;
        game.PendingBattleDefenders = new List<Nation> { Nation.India, Nation.Brazil }; // the human is first in the queue

        var model = new RecordingRl();
        var hub = new Mock<IHubContext<Imperial2030.Server.Hubs.GameHub>>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
        hub.Setup(h => h.Clients).Returns(clients.Object);
        var service = new BotService(new Mock<IServiceScopeFactory>().Object, hub.Object,
            new List<IBotStrategy> { new DefaultBotStrategy(), model }, NullLogger<BotService>.Instance) { SkipDelays = true };

        await service.HandleBotBattleResponse(null, game);

        Assert.NotEmpty(model.Observations);
        Assert.All(model.Observations, observation => Assert.Equal(bot.Id, observation.Player));
    }
}
